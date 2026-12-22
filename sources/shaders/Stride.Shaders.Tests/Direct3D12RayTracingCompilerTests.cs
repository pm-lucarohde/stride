// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using Silk.NET.SPIRV;
using Silk.NET.SPIRV.Cross;
using Stride.Core.Diagnostics;
using Stride.Graphics;
using Stride.Shaders.Compiler;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Processing.Interfaces;
using Stride.Shaders.Spirv.Tools;
using Spv = Stride.Shaders.Spirv.Tools.Spv;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>Checks which Direct3D 12 effects compile through SPIRV-Cross and DXC, and the HLSL that SPIRV-Cross writes for them.</summary>
public class Direct3D12RayTracingCompilerTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-d3d12-rt");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void PlainComputeShaderStaysOnSpirvToDxil()
    {
        var (bytecode, entryPoints) = Mix("PlainCompute", """
            shader PlainCompute
            {
                stage stream uint3 DispatchThreadId : SV_DispatchThreadID;
                RWStructuredBuffer<float4> Output;

                [numthreads(8, 1, 1)]
                void CSMain()
                {
                    Output[streams.DispatchThreadId.x] = float4(1, 2, 3, 4);
                }
            }
            """);

        var (hasRtLib, needsDxc) = EffectCompiler.NeedsDxcRoute(bytecode, entryPoints);
        Assert.False(hasRtLib);
        Assert.False(needsDxc);
    }

    private const string InlineRayQueryBindlessSource = """
        shader InlineRayQueryBindless
        {
            stage stream uint3 DispatchThreadId : SV_DispatchThreadID;
            RaytracingAccelerationStructure Scene;
            Texture2D<float4> SceneTextures[];
            ByteAddressBuffer SceneBuffers[];
            SamplerState LinearSampler;
            RWStructuredBuffer<float4> Output;

            [numthreads(8, 1, 1)]
            void CSMain()
            {
                uint idx = streams.DispatchThreadId.x;
                RayDesc ray;
                ray.Origin = float3(0, 0, -2);
                ray.Direction = float3(0, 0, 1);
                ray.TMin = 0.001;
                ray.TMax = 100.0;
                RayQuery<RAY_FLAG_NONE> query;
                query.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
                while (query.Proceed())
                {
                    if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
                        query.CommitNonOpaqueTriangleHit();
                }
                float4 color = float4(0, 0, 0, 1);
                if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                {
                    uint id = query.CommittedInstanceID();
                    uint rawWord = SceneBuffers[NonUniformResourceIndex(id)].Load(0);
                    color = SceneTextures[NonUniformResourceIndex(rawWord)].SampleLevel(LinearSampler, float2(0.5, 0.5), 0);
                }
                Output[idx] = color;
            }
        }
        """;

    [Fact]
    public void InlineRayQueryAndBindlessRoutesToDxc()
    {
        var (bytecode, entryPoints) = Mix("InlineRayQueryBindless", InlineRayQueryBindlessSource);

        var (hasRtLib, needsDxc) = EffectCompiler.NeedsDxcRoute(bytecode, entryPoints);
        Assert.False(hasRtLib);
        Assert.True(needsDxc);
    }

    [Fact]
    public void BindlessTablesWithoutRayQueryRouteToDxc()
    {
        var (bytecode, entryPoints) = Mix("BindlessOnly", """
            shader BindlessOnly
            {
                stage stream uint3 DispatchThreadId : SV_DispatchThreadID;
                ByteAddressBuffer SceneBuffers[];
                RWStructuredBuffer<uint> Output;

                [numthreads(8, 1, 1)]
                void CSMain()
                {
                    uint idx = streams.DispatchThreadId.x;
                    Output[idx] = SceneBuffers[NonUniformResourceIndex(idx)].Load(0);
                }
            }
            """);

        var (hasRtLib, needsDxc) = EffectCompiler.NeedsDxcRoute(bytecode, entryPoints);
        Assert.False(hasRtLib);
        Assert.True(needsDxc);
    }

    [Fact]
    public void InlineRayQueryAndBindlessTranslatesToHlsl65()
    {
        SpirvCrossSupport.SkipUnlessAvailable();
        var (bytecode, _) = Mix("InlineRayQueryBindlessHlsl", InlineRayQueryBindlessSource);

        var words = MemoryMarshal.Cast<byte, uint>(bytecode).ToArray();
        var translator = new SpirvTranslator(words.AsMemory());
        var eps = translator.GetEntryPoints();
        Assert.Single(eps);
        var hlsl = translator.Translate(Backend.Hlsl, eps[0], hlslShaderModel: 65, preserveStructuredBuffers: false);

        Assert.Contains("RaytracingAccelerationStructure", hlsl);
        Assert.Contains("RayQuery<", hlsl);
        Assert.Contains("TraceRayInline", hlsl);
        Assert.Contains("NonUniformResourceIndex", hlsl);
        Assert.Contains("space1", hlsl);
        Assert.Contains("space2", hlsl);
        Assert.Contains("ByteAddressBuffer", hlsl);
    }

    [Fact]
    public void ResourceTypesOfOneBindlessTableGetTheirOwnSpaces()
    {
        SpirvCrossSupport.SkipUnlessAvailable();
        var (bytecode, _) = Mix("BindlessTypes", """
            shader BindlessTypes
            {
                stage stream uint3 DispatchThreadId : SV_DispatchThreadID;
                Texture2D<float4> Textures[];
                ByteAddressBuffer RawBuffers[];
                StructuredBuffer<float4> Colors[];
                RWStructuredBuffer<float4> Output;

                [numthreads(8, 1, 1)]
                void CSMain()
                {
                    uint idx = streams.DispatchThreadId.x;
                    Output[idx] = Textures[NonUniformResourceIndex(idx)].Load(int3(0, 0, 0)) + Colors[NonUniformResourceIndex(idx)][0]
                                + asfloat(RawBuffers[NonUniformResourceIndex(idx)].Load(0));
                }
            }
            """);

        var translator = new SpirvTranslator(MemoryMarshal.Cast<byte, uint>(bytecode).ToArray().AsMemory());
        var hlsl = translator.Translate(Backend.Hlsl, Assert.Single(translator.GetEntryPoints()), hlslShaderModel: 65, preserveStructuredBuffers: false);

        // HLSL allows one unbounded array per space; the root signature maps both buffer spaces to the same descriptors
        foreach (var space in new[] { "register(t0, space1)", "register(t0, space2)", "register(t0, space12)" })
            Assert.Equal(2, hlsl.Split(space).Length);
    }

    private const string BindlessGraphicsSource = """
        shader BindlessGraphics
        {
            stage stream float3 Position : POSITION;
            stage stream float3 Normal : NORMAL;
            stage stream float4 ShadingPosition : SV_Position;
            stage stream float4 ColorTarget : SV_Target0;

            Texture2D<float4> SceneTextures[];
            SamplerState LinearSampler;
            uint TextureIndex;

            void VSMain()
            {
                streams.ShadingPosition = float4(streams.Position + streams.Normal * 0.01, 1.0);
            }

            void PSMain()
            {
                streams.ColorTarget = SceneTextures[NonUniformResourceIndex(TextureIndex)].SampleLevel(LinearSampler, float2(0.5, 0.5), 0);
            }
        }
        """;

    [Fact]
    public void BindlessGraphicsEffectRoutesToDxcAndKeepsTexCoordInputs()
    {
        var (bytecode, entryPoints) = Mix("BindlessGraphics", BindlessGraphicsSource);

        var (hasRtLib, needsDxc) = EffectCompiler.NeedsDxcRoute(bytecode, entryPoints);
        Assert.False(hasRtLib);
        Assert.True(needsDxc);

        SpirvCrossSupport.SkipUnlessAvailable();
        var legalized = SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(bytecode));
        var translator = new SpirvTranslator(legalized.AsMemory());
        var stages = translator.GetEntryPoints().ToDictionary(
            e => e.ExecutionModel,
            e => translator.Translate(Backend.Hlsl, e, hlslShaderModel: 65, preserveStructuredBuffers: false, remapVertexInputSemantics: false));

        var vs = stages[ExecutionModel.Vertex];
        Assert.Contains(": TEXCOORD0", vs);
        Assert.Contains(": TEXCOORD1", vs);
        Assert.DoesNotContain(": POSITION", vs);
        Assert.DoesNotContain(": NORMAL", vs);

        var ps = stages[ExecutionModel.Fragment];
        Assert.Contains("space1", ps);
        Assert.Contains("NonUniformResourceIndex", ps);
    }

    private const string RayTracingLibrarySource = """
        shader RtLibraryD3D12
        {
            struct Payload { float4 Color; };
            struct HitRecord { uint MaterialId; float Intensity; };

            RaytracingAccelerationStructure Scene;
            RWTexture2D<float4> Output;
            [shaderrecord] HitRecord Record;

            [shader("raygeneration")]
            void RayGen()
            {
                uint3 idx = DispatchRaysIndex();
                RayDesc ray;
                ray.Origin = float3(0, 0, -2);
                ray.Direction = float3(0, 0, 1);
                ray.TMin = 0.001;
                ray.TMax = 100.0;
                Payload p;
                p.Color = float4(0, 0, 0, 1);
                TraceRay(Scene, RAY_FLAG_NONE, 0xFF, 0, 1, 0, ray, p);
                Output[idx.xy] = p.Color;
            }

            [shader("miss")]
            void Miss(inout Payload p)
            {
                p.Color = float4(0.1, 0.2, 0.3, 1);
            }

            [shader("closesthit")]
            void ClosestHit(inout Payload p, BuiltInTriangleIntersectionAttributes attr)
            {
                p.Color = float4(attr.barycentrics, Record.Intensity, 1);
            }
        }
        """;

    [Fact]
    public void RayTracingLibraryRoutesToDxcLibrary()
    {
        var (bytecode, entryPoints) = Mix("RtLibraryD3D12", RayTracingLibrarySource);

        var (hasRtLib, needsDxc) = EffectCompiler.NeedsDxcRoute(bytecode, entryPoints);
        Assert.True(hasRtLib);
        Assert.True(needsDxc);
    }

    [Fact]
    public void RayTracingLibraryTranslatesToDxrShaders()
    {
        SpirvCrossSupport.SkipUnlessAvailable();
        var (bytecode, _) = Mix("RtLibraryD3D12", RayTracingLibrarySource);

        var legalized = SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(bytecode));
        var translator = new SpirvTranslator(legalized.AsMemory());
        var hlsl = translator.GetEntryPoints().ToDictionary(e => e.RealName,
            e => translator.Translate(Backend.Hlsl, e, hlslShaderModel: 65, preserveStructuredBuffers: false));

        Assert.Equal(["ClosestHit", "Miss", "RayGen"], hlsl.Keys.Order());
        Assert.Contains("[shader(\"raygeneration\")]\nvoid RayGen()", hlsl["RayGen"]);
        Assert.Contains("TraceRay(", hlsl["RayGen"]);
        Assert.Contains("DispatchRaysIndex()", hlsl["RayGen"]);
        Assert.Contains("[shader(\"miss\")]\nvoid Miss(inout Payload ", hlsl["Miss"]);
        Assert.Contains("[shader(\"closesthit\")]\nvoid ClosestHit(inout Payload ", hlsl["ClosestHit"]);
        // The shader record comes from the root constants of the local root signature
        Assert.Contains($"register(b0, space{SpirvTranslator.ShaderRecordRegisterSpace})", hlsl["ClosestHit"]);
    }

    [Fact]
    public void ShaderRecordWithArraysAndTightStructuredBufferTranslatesToHlsl()
    {
        SpirvCrossSupport.SkipUnlessAvailable();
        const string code = """
            shader RtRecordLayoutD3D12
            {
                struct Inner { bool Flag; float3 Tint; };
                struct SharedRec { Inner Nested; float Weights[2]; bool Enabled; };
                struct Payload { float4 Color; };

                StructuredBuffer<float3> Positions;
                [shaderrecord] SharedRec Local;

                [shader("closesthit")]
                void ClosestHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    float w = Local.Enabled ? Local.Weights[1] : 0;
                    p.Color = float4(Local.Nested.Flag ? Local.Nested.Tint : Positions[PrimitiveIndex()], w);
                }
            }
            """;
        var (bytecode, _) = Mix("RtRecordLayoutD3D12", code);

        // The record is laid out like a constant buffer on every backend, so the bytes of a table record match
        var disassembly = Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name);
        Assert.Matches(@"OpDecorate %\S+ ArrayStride 16", disassembly);

        var legalized = SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(bytecode));
        var translator = new SpirvTranslator(legalized.AsMemory());
        var entryPoint = translator.GetEntryPoints().Single();
        var hlsl = translator.Translate(Backend.Hlsl, entryPoint, hlslShaderModel: 65, preserveStructuredBuffers: false);
        Assert.Contains($"register(b0, space{SpirvTranslator.ShaderRecordRegisterSpace})", hlsl);
    }

    [Fact]
    public void StructsOfConstantBuffersAndRecordsKeepTheirOffsetsInHlsl()
    {
        SpirvCrossSupport.SkipUnlessAvailable();
        const string code = """
            shader RtStructPaddingD3D12
            {
                struct Floats { float F[2]; };
                struct InBuffer { Floats A; float B; };
                struct InRecord { Floats C; float D; };
                struct Rec { InRecord Nested; float E; };
                struct Payload { float4 Color; };

                cbuffer Test { InBuffer Data; }
                [shaderrecord] Rec Local;

                [shader("closesthit")]
                void ClosestHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    p.Color = float4(Data.A.F[1], Data.B, Local.Nested.D, Local.E);
                }
            }
            """;
        var (bytecode, _) = Mix("RtStructPaddingD3D12", code);
        var legalized = SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(bytecode));
        var translator = new SpirvTranslator(legalized.AsMemory());
        var hlsl = translator.Translate(Backend.Hlsl, translator.GetEntryPoints().Single(), hlslShaderModel: 65, preserveStructuredBuffers: false);

        // B and D are at offset 32, where HLSL would pack them at 20 without the padding member before them
        Assert.Matches(@"Floats\S* A;\s+float3 _padding0;\s+float B;", hlsl);
        Assert.Matches(@"Floats\S* C;\s+float3 _padding0;\s+float D;", hlsl);
    }

    [Fact]
    public void HelperParameterNamedLikeThePayloadKeepsThePayloadParameter()
    {
        SpirvCrossSupport.SkipUnlessAvailable();
        const string code = """
            shader RtHelperNamesD3D12
            {
                struct Payload { float4 Color; };
                struct CallData { float Value; };

                void Shade(float4 rayPayload, inout Payload p)
                {
                    CallData data;
                    data.Value = rayPayload.x;
                    CallShader(0, data);
                    p.Color = rayPayload * data.Value;
                }

                [shader("closesthit")]
                void ClosestHit(inout Payload p, in BuiltInTriangleIntersectionAttributes a)
                {
                    Shade(float4(a.barycentrics, 0, 1), p);
                }
            }
            """;
        var (bytecode, _) = Mix("RtHelperNamesD3D12", code);
        var legalized = SpirvTools.Optimize(MemoryMarshal.Cast<byte, uint>(bytecode), ["--eliminate-dead-code-aggressive"], preserveInterface: true);
        var translator = new SpirvTranslator(legalized.AsMemory());
        var hlsl = translator.Translate(Backend.Hlsl, translator.GetEntryPoints().Single(), hlslShaderModel: 65, preserveStructuredBuffers: false);
        // The added parameter has a reserved name, so the helper's own parameter can't take it away from the body
        Assert.Contains("void RtHelperNamesD3D12_Shade(float4 rayPayload, inout Payload p)", hlsl);
        var parameter = System.Text.RegularExpressions.Regex.Match(hlsl, @"void ClosestHit\(inout Payload (_rt_rayPayload_\d+), ");
        Assert.True(parameter.Success, hlsl);
        Assert.Contains($"{parameter.Groups[1].Value} = ", hlsl);
        Assert.Contains("CallShader(", hlsl);
    }

    private (byte[] Bytecode, List<InterfaceProcessor.EntryPointInfo> EntryPoints) Mix(string name, string code)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);
        var mixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName));
        var log = new LoggerResult();
        var options = EffectCompiler.GetMixerOptions(GraphicsPlatform.Direct3D12);
        var ok = mixer.MergeSDSL(new ShaderClassSource(name), options, log, out var bytecode, out _, out _, out var entryPoints);
        Assert.True(ok && !log.HasErrors, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
        var bytes = bytecode.ToArray();
        var validation = Spv.ValidateBinary(bytes, targetVulkan: true);
        Assert.True(validation.IsValid, validation.Output);
        return (bytes, entryPoints);
    }
}
