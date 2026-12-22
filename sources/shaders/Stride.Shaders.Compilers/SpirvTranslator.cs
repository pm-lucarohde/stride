using Silk.NET.Core.Native;
using Silk.NET.SPIRV;
using Silk.NET.SPIRV.Cross;
using Stride.Core;
using Stride.Core.Diagnostics;
using System.Linq.Expressions;
using System.Runtime.InteropServices;
using System.Text;

namespace Stride.Shaders.Compilers;

using Compiler = Silk.NET.SPIRV.Cross.Compiler;
using Result = Silk.NET.SPIRV.Cross.Result;

public unsafe partial record struct SpirvTranslator(ReadOnlyMemory<uint> Words)
{
    static readonly Cross cross;
    static readonly Logger Log = GlobalLogger.GetLogger("SpirvTranslator");

    static SpirvTranslator()
    {
        NativeLibraryHelper.PreloadLibrary("spirv-cross", typeof(SpirvTranslator));
        cross = Cross.GetApi();
    }

    public List<(string RealName, string TranslatedName, ExecutionModel ExecutionModel)> GetEntryPoints(Backend backend = Backend.Hlsl)
    {
        Context* context = null;
        ParsedIr* ir = null;
        Compiler* compiler = null;
        var res = cross.ContextCreate(&context);
        if (res != Result.Success)
            throw new Exception($"{res} : Could not create spirv context");
        try
        {
            fixed (uint* w = Words.Span)
            {
                res = cross.ContextParseSpirv(context, w, (nuint)Words.Length, &ir);
                if (res != Result.Success)
                    throw new Exception($"{res} : Could not parse spirv");
            }

            cross.ContextSetErrorCallback(context, new((void* userData, byte* errorData) =>
            {
                var error = Marshal.PtrToStringAnsi((IntPtr)errorData);
                if (error != null)
                    Log.Error(error);
            }), null);

            res = cross.ContextCreateCompiler(context, backend, ir, CaptureMode.Copy, &compiler);
            if (res != Result.Success)
                throw new Exception($"{res} : could not create compiler");

            var result = new List<(string RealName, string TranslatedName, ExecutionModel ExecutionModel)>();
            EntryPoint* entry_points = null;
            nuint num_entry_points = 0;
            res = cross.CompilerGetEntryPoints(compiler, &entry_points, &num_entry_points);
            if (res != Result.Success)
                throw new Exception($"{res} : could not get entry points");
            for (int i = 0; i < (int)num_entry_points; ++i)
            {
                var entryPointModel = entry_points[i].ExecutionModel;
                var entryPointName = Marshal.PtrToStringAnsi((IntPtr)entry_points[i].Name)!;
                result.Add((entryPointName, "main", entryPointModel));
            }

            return result;
        }
        finally
        {
            cross.ContextReleaseAllocations(context);
            cross.ContextDestroy(context);
        }
    }

    public readonly string Translate(Backend backend = Backend.Hlsl, (string RealName, string TranslatedName, ExecutionModel ExecutionModel)? entryPoint = null,
                                     uint hlslShaderModel = 50, bool preserveStructuredBuffers = true, bool remapVertexInputSemantics = true)
    {
        string? translatedCode = null;
        Context* context = null;
        ParsedIr* ir = null;
        Compiler* compiler = null;
        Resources* resources = null;
        byte* translated = null;
        var words = AddIterationCounters(Words);
        var res = cross.ContextCreate(&context);
        if (res != Result.Success)
            throw new Exception($"{res} : Could not create spirv context");
        try
        {
            fixed (uint* w = words.Span)
            {
                res = cross.ContextParseSpirv(context, w, (nuint)words.Length, &ir);
                if (res != Result.Success)
                    throw new Exception($"{res} : Could not parse spirv");
            }

            cross.ContextSetErrorCallback(context, new((void* userData, byte* errorData) =>
            {
                var error = Marshal.PtrToStringAnsi((IntPtr)errorData);
                if (error != null)
                    Log.Error(error);
            }), null);

            res = cross.ContextCreateCompiler(context, backend, ir, CaptureMode.Copy, &compiler);
            if (res != Result.Success)
                throw new Exception($"{res} : could not create compiler");

            if (entryPoint != null)
            {
                res = cross.CompilerSetEntryPoint(compiler, entryPoint.Value.RealName, entryPoint.Value.ExecutionModel);
                if (res != Result.Success)
                    throw new Exception($"{res} : could not set entry point");
            }

            res = cross.CompilerCreateShaderResources(compiler, &resources);
            if (res != Result.Success)
                throw new Exception($"{res} : could not create shader resources");

            {
                CompilerOptions* compilerOptions = null;
                cross.CompilerCreateCompilerOptions(compiler, ref compilerOptions);
                // Don't emit #line directives — they reference original .sdsl files which confuse
                // RenderDoc's shader viewer when displaying the cross-compiled HLSL/GLSL.
                // OpLine in the SPIR-V is preserved for Vulkan/RenderDoc callstacks.
                cross.CompilerOptionsSetBool(compilerOptions, CompilerOption.EmitLineDirectives, 0);
                if (backend == Backend.Hlsl)
                {
                    cross.CompilerOptionsSetUint(compilerOptions, CompilerOption.HlslShaderModel, hlslShaderModel);
                    cross.CompilerOptionsSetBool(compilerOptions, CompilerOption.HlslPreserveStructuredBuffers, (byte)(preserveStructuredBuffers ? 1 : 0));
                    // HLSL fixes the control points per input patch in the hull shader (InputPatch<T, N>), and it has
                    // to match the patch list of the draw. SPIR-V doesn't carry it, so SPIRV-Cross defaults to the
                    // output control points (OutputVertices).
                    if (cross.CompilerGetExecutionModel(compiler) == ExecutionModel.TessellationControl)
                        cross.CompilerOptionsSetUint(compilerOptions, HlslTessInputControlPoints, GetInputPatchSize(compiler, resources));
                }
                cross.CompilerInstallCompilerOptions(compiler, compilerOptions);
            }

            // HLSL: remove type_ prefix from cbuffer (they get names from struct instead of cbuffer variable itself)
            if (backend == Backend.Hlsl)
            {

                ReflectedResource* resourcesList;
                nuint resourcesCount;
                cross.ResourcesGetResourceListForType(resources, ResourceType.UniformBuffer, &resourcesList, &resourcesCount);
                for (uint i = 0; i < resourcesCount; ++i)
                {
                    var resource = resourcesList[i];
                    var cbufferName = Marshal.PtrToStringAnsi((IntPtr)resource.Name)!;
                    if (cbufferName.StartsWith("type."))
                    {
                        cbufferName = cbufferName.Substring("type.".Length);
                        cross.CompilerSetName(compiler, resource.BaseTypeId, cbufferName);
                    }
                }

                // Inputs: Apply UserSemantic (instead of TEXCOORD) unless the backend binds inputs by location (Direct3D 12)
                if (remapVertexInputSemantics)
                {
                    cross.ResourcesGetResourceListForType(resources, ResourceType.StageInput, &resourcesList, &resourcesCount);
                    var vertexInputRemap = stackalloc HlslVertexAttributeRemap[(int)resourcesCount];
                    var vertexInputRemapCount = 0;
                    for (uint i = 0; i < resourcesCount; ++i)
                    {
                        if (cross.CompilerHasDecoration(compiler, resourcesList[i].Id, Decoration.Location) != 0
                            && cross.CompilerHasDecoration(compiler, resourcesList[i].Id, Decoration.UserSemantic) != 0)
                        {
                            vertexInputRemap[vertexInputRemapCount].Location = cross.CompilerGetDecoration(compiler, resourcesList[i].Id, Decoration.Location);
                            vertexInputRemap[vertexInputRemapCount].Semantic = cross.CompilerGetDecorationString(compiler, resourcesList[i].Id, Decoration.UserSemantic);
                            vertexInputRemapCount++;
                        }
                    }
                    cross.CompilerHlslAddVertexAttributeRemap(compiler, vertexInputRemap, (nuint)vertexInputRemapCount);
                }

                cross.CompilerHlslSetResourceBindingFlags(compiler, 0);
                SeparateBindlessTypes(compiler, resources);

                // A ray tracing shader reads its shader record from the root constants of the local root signature
                var executionModel = cross.CompilerGetExecutionModel(compiler);
                if (executionModel is >= ExecutionModel.RayGenerationKhr and <= ExecutionModel.CallableKhr)
                {
                    HlslResourceBinding shaderRecord;
                    cross.HlslResourceBindingInit(&shaderRecord);
                    shaderRecord.Stage = executionModel;
                    shaderRecord.DescSet = ShaderRecordDescriptorSet;
                    shaderRecord.Binding = 0;
                    shaderRecord.Cbv.RegisterSpace = ShaderRecordRegisterSpace;
                    shaderRecord.Cbv.RegisterBinding = 0;
                    cross.CompilerHlslAddResourceBinding(compiler, &shaderRecord);
                }
            }

            if (backend == Backend.Glsl)
            {
                res = cross.CompilerBuildCombinedImageSamplers(compiler);
                if (res != Result.Success)
                    throw new Exception($"{res} : Could not enable combined image samplers");

                nuint numSamplers = 0;
                CombinedImageSampler* combinedImageSamplers = null;
                res = cross.CompilerGetCombinedImageSamplers(compiler, &combinedImageSamplers, ref numSamplers);
                if (res != Result.Success)
                    throw new Exception($"{res}");

                for (uint i = 0; i < numSamplers; ++i)
                {
                    var textureName = cross.CompilerGetNameS(compiler, combinedImageSamplers[i].ImageId);
                    var samplerName = cross.CompilerGetNameS(compiler, combinedImageSamplers[i].SamplerId);
                    cross.CompilerSetName(compiler, combinedImageSamplers[i].CombinedId, $"SPIRV_Cross_Combined{textureName}{samplerName}");
                }
            }

            res = cross.CompilerCompile(compiler, &translated);
            if (res != Result.Success)
                throw new Exception($"{res} : could not compile code: {cross.ContextGetLastErrorStringS(context)}");

            translatedCode = SilkMarshal.PtrToString((nint)translated);
            return translatedCode ?? throw new Exception("Could not translate code");
        }
        finally
        {
            cross.ContextReleaseAllocations(context);
            cross.ContextDestroy(context);
        }
    }

    // HLSL allows one unbounded array per register space, SDSL several over one bindless table: each further one moves to a
    // space of its own, which the root signature maps to the same descriptors
    private static void SeparateBindlessTypes(Compiler* compiler, Resources* resources)
    {
        var arraysPerSet = new Dictionary<uint, uint>();
        foreach (var type in (ReadOnlySpan<ResourceType>)[ResourceType.SeparateImage, ResourceType.StorageBuffer])
        {
            ReflectedResource* list;
            nuint count;
            cross.ResourcesGetResourceListForType(resources, type, &list, &count);
            for (nuint i = 0; i < count; i++)
            {
                var handle = cross.CompilerGetTypeHandle(compiler, list[i].TypeId);
                // An array without a size has dimension zero
                if (cross.TypeGetNumArrayDimensions(handle) == 0 || cross.TypeGetArrayDimension(handle, 0) != 0)
                    continue;
                var set = cross.CompilerGetDecoration(compiler, list[i].Id, Decoration.DescriptorSet);
                var index = arraysPerSet.GetValueOrDefault(set);
                arraysPerSet[set] = index + 1;
                if (index >= MaxBindlessTypesPerTable)
                    throw new NotSupportedException($"A shader declares more than {MaxBindlessTypesPerTable} unbounded resource arrays in set {set}.");
                if (index > 0)
                    cross.CompilerSetDecoration(compiler, list[i].Id, Decoration.DescriptorSet, set + index * BindlessSpaceStride);
            }
        }
    }

    // BindlessResources.RegisterSpaceStride and MaxTypesPerTable of the Direct3D 12 root signature
    private const uint BindlessSpaceStride = 10, MaxBindlessTypesPerTable = 8;

    /// <summary>The register space of the shader record constants on Direct3D 12, as the local root signature of a ray tracing pipeline declares it.</summary>
    internal const uint ShaderRecordRegisterSpace = 30;

    // SPVC_HLSL_SHADER_RECORD_DESC_SET, from the ray tracing patch of the SPIRV-Cross build in stride3d/stride-deps
    const uint ShaderRecordDescriptorSet = ~1u;

    // SPVC_COMPILER_OPTION_HLSL_TESS_INPUT_CONTROL_POINTS, which Silk.NET's CompilerOption doesn't have yet.
    const CompilerOption HlslTessInputControlPoints = (CompilerOption)(97 | 0x4000000);

    // The shader compiler sizes each stage input of a hull shader to the N of its InputPatch<T, N>
    // (InterfaceProcessor), so that size is read back from the outermost array dimension. 0 (the SPIRV-Cross
    // default) when there is no such input.
    static uint GetInputPatchSize(Compiler* compiler, Resources* resources)
    {
        ReflectedResource* inputs;
        nuint inputCount;
        cross.ResourcesGetResourceListForType(resources, ResourceType.StageInput, &inputs, &inputCount);
        for (nuint i = 0; i < inputCount; ++i)
        {
            var type = cross.CompilerGetTypeHandle(compiler, inputs[i].TypeId);
            var dimensions = cross.TypeGetNumArrayDimensions(type);
            if (dimensions > 0 && cross.TypeArrayDimensionIsLiteral(type, dimensions - 1) != 0)
                return cross.TypeGetArrayDimension(type, dimensions - 1);
        }
        return 0;
    }
}

