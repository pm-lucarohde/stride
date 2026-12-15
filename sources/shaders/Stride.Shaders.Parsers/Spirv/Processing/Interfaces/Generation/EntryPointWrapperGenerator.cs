using Stride.Shaders.Core;
using Stride.Shaders.Parsing.Analysis;
using Stride.Shaders.Parsing.SDSL.AST;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Processing.Interfaces.Models;
using Stride.Shaders.Spirv.Processing.Interfaces.Transformation;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Spirv.Processing.Interfaces.Generation;

internal static class EntryPointWrapperGenerator
{
    public static InterfaceProcessor.EntryPointInfo GenerateWrapper(SpirvContext context,
        SpirvBuffer buffer,
        Symbol entryPoint,
        ExecutionModel executionModel,
        AnalysisResult analysisResult,
        LiveAnalysis liveAnalysis,
        StageStreamLayout streamLayout,
        Symbol? patchConstantEntryPoint)
    {
        var entryPointFunctionType = (FunctionType)entryPoint.Type;
        var voidType = context.GetOrRegister(ScalarType.Void);

        // Add new entry point wrapper
        var newEntryPointFunctionType = context.GetOrRegister(new FunctionType(ScalarType.Void, []));
        var newEntryPointFunction = buffer.Add(new OpFunction(voidType, context.Bound++, FunctionControlMask.None, newEntryPointFunctionType));
        buffer.Add(new OpLabel(context.Bound++));
        var variableInsertIndex = buffer.Count;
        var entryPointName = $"{entryPoint.Id.Name}_Wrapper";
        context.AddName(newEntryPointFunction, entryPointName);

        // Variable initializers, in the order of the variables in the buffer: the statics of a shader after those of the shaders it
        // inherits, each in declaration order. An initial value only reads the statics declared before it (SDSL0321).
        foreach (var variable in analysisResult.Variables)
        {
            // Note: we check UsedThisStage to make sure variable is actually used in the shader (otherwise it won't be emitted if not part of all used variables in OpEntryPoint)
            if (variable.Value.UsedThisStage
                && variable.Value.VariableMethodInitializerId is int methodInitializerId)
            {
                // Skip initializer stores for Uniform variables — writing to a cbuffer is illegal
                // in both SPIR-V and HLSL. These default values are set from the CPU side instead.
                if (variable.Value.Type.StorageClass == Specification.StorageClass.Uniform)
                    continue;

                liveAnalysis.ExtraReferencedMethods.Add(methodInitializerId);

                var variableValueType = variable.Value.Type.BaseType;
                var methodInitializerCall = buffer.Add(new OpFunctionCall(context.GetOrRegister(variableValueType), context.Bound++, methodInitializerId, []));
                buffer.Add(new OpStore(variable.Value.VariableId, methodInitializerCall.ResultId, null, []));
            }
        }

        // Update entry point type (since Streams type might have been replaced)
        entryPointFunctionType = (FunctionType)entryPoint.Type;

        var builtinVariables = new Dictionary<string, (SymbolType Type, int Id)>();
        var entryPointExtraVariables = new List<int>();

        int GetOrDeclareBuiltInValue(SymbolType type, string semantic)
        {
            semantic = semantic.ToUpperInvariant();
            if (builtinVariables.TryGetValue(semantic, out var result))
            {
                if (result.Type != type)
                    throw new InvalidOperationException($"Semantic {semantic} requested with type {type} but last time with {result.Type}");
                return result.Id;
            }

            // Declare the global builtin, whose type may differ from the parameter's (SV_DomainLocation is always a float3)
            var variableId = context.Bound++;
            var builtinType = type;
            if (!BuiltinProcessor.ProcessBuiltinsDecoration(context, executionModel, variableId, StreamVariableType.Input, semantic, ref builtinType))
                throw new InvalidOperationException();
            var variable = context.Add(new OpVariable(context.GetOrRegister(new PointerType(builtinType, Specification.StorageClass.Input)), variableId, Specification.StorageClass.Input, null)).ResultId;
            entryPointExtraVariables.Add(variable);
            var value = buffer.Add(new OpLoad(context.GetOrRegister(builtinType), context.Bound++, variable, null, [])).ResultId;
            value = BuiltinProcessor.ConvertInterfaceVariable(buffer, context, builtinType, type, value);
            builtinVariables.Add(semantic, (type, value));
            return value;
        }

        void FillSemanticArguments(FunctionType functionType, Span<int> arguments)
        {
            foreach (var i in context)
            {
                if (i.Op == Op.OpMemberDecorateString
                    && ((OpMemberDecorateString)i) is
                    {
                        StructType: int t,
                        Decoration: Decoration.UserSemantic,
                        Value: string semantic,
                        Member: int argumentIndex,
                    } && t == entryPoint.IdRef
                   )
                {
                    var argumentType = ((PointerType)functionType.ParameterTypes[argumentIndex].Type).BaseType;

                    var value = GetOrDeclareBuiltInValue(argumentType, semantic);

                    // Create local variable with StorageClass.Function that we can use as argument
                    var localVariable = buffer.Insert(variableInsertIndex++, new OpVariable(context.GetOrRegister(new PointerType(argumentType, Specification.StorageClass.Function)), context.Bound++, Specification.StorageClass.Function, null)).ResultId;
                    buffer.Add(new OpStore(localVariable, value, null, []));
                    arguments[argumentIndex] = localVariable;

                    i.SetOpNop();
                }
            }
        }

        // Fill parameters with semantics
        Span<int> arguments = stackalloc int[entryPointFunctionType.ParameterTypes.Count];
        FillSemanticArguments(entryPointFunctionType, arguments);

        // Setup input and call original main()
        if (streamLayout.ArrayInputSize != null)
        {
            // Copy variables to Input[X] which is first method parameter of main()
            // Pattern is a loop over index i looking like:
            //  inputs[i].Position = gl_Position[i];
            //  inputs[i].Normal = in_GS_normals[i];
            var inputsVariable = buffer.Insert(variableInsertIndex++, new OpVariable(context.GetOrRegister(new PointerType(new ArrayType(streamLayout.InputType, streamLayout.ArrayInputSize.Value), Specification.StorageClass.Function)), context.Bound++, Specification.StorageClass.Function, null)).ResultId;
            context.AddName(inputsVariable, "inputs");

            int ConvertInputsArray()
            {
                Span<int> inputLoadValues = stackalloc int[streamLayout.InputType.Members.Count];
                for (var inputIndex = 0; inputIndex < streamLayout.InputStreams.Count; inputIndex++)
                {
                    var stream = streamLayout.InputStreams[inputIndex];
                    var loadedValue = buffer.Add(new OpLoad(context.GetOrRegister(new ArrayType(stream.InterfaceType, streamLayout.ArrayInputSize.Value)), context.Bound++, stream.Id, null, []));
                    inputLoadValues[inputIndex] = loadedValue.ResultId;
                }

                Span<int> inputFieldValues = stackalloc int[streamLayout.InputType.Members.Count];
                Span<int> inputValues = stackalloc int[streamLayout.ArrayInputSize.Value];
                for (int arrayIndex = 0; arrayIndex < streamLayout.ArrayInputSize; ++arrayIndex)
                {
                    for (var inputIndex = 0; inputIndex < streamLayout.InputStreams.Count; inputIndex++)
                    {
                        var stream = streamLayout.InputStreams[inputIndex];
                        inputFieldValues[inputIndex] = buffer.Add(new OpCompositeExtract(context.GetOrRegister(stream.InterfaceType), context.Bound++, inputLoadValues[inputIndex], [arrayIndex])).ResultId;
                        inputFieldValues[inputIndex] = BuiltinProcessor.ConvertInterfaceVariable(buffer, context, stream.InterfaceType, stream.Info.Type, inputFieldValues[inputIndex]);
                    }

                    inputValues[arrayIndex] = buffer.Add(new OpCompositeConstruct(context.GetOrRegister(streamLayout.InputType), context.Bound++, [.. inputFieldValues])).ResultId;
                }

                var inputsData1 = buffer.Add(new OpCompositeConstruct(context.GetOrRegister(new ArrayType(streamLayout.InputType, streamLayout.ArrayInputSize.Value)), context.Bound++, [.. inputValues])).ResultId;
                return inputsData1;
            }

            var inputsData = ConvertInputsArray();

            buffer.Add(new OpStore(inputsVariable, inputsData, null, []));

            var entryPointTypeId = context.GetOrRegister(entryPoint.Type);
            if (executionModel == ExecutionModel.TessellationControl || executionModel == ExecutionModel.TessellationEvaluation)
            {
                var arraySize = executionModel == ExecutionModel.TessellationControl
                    ? streamLayout.ArrayOutputSize ?? throw new InvalidOperationException("Can't figure array output size for tessellation shader")
                    : streamLayout.ArrayInputSize.Value;
                bool hullTessellationOutputsGenerated = false;
                int GenerateHullTessellationOutputs()
                {
                    if (hullTessellationOutputsGenerated)
                        throw new InvalidOperationException("Hull OutputPatch can only be used in once place (constant patch)");
                    hullTessellationOutputsGenerated = true;
                    var outputsVariable = buffer.Insert(variableInsertIndex++, new OpVariable(context.GetOrRegister(new PointerType(new ArrayType(streamLayout.OutputType, arraySize), Specification.StorageClass.Function)), context.Bound++, Specification.StorageClass.Function, null)).ResultId;
                    context.AddName(outputsVariable, "outputs");

                    for (int arrayIndex = 0; arrayIndex < arraySize; ++arrayIndex)
                    {
                        for (var outputIndex = 0; outputIndex < streamLayout.OutputStreams.Count; outputIndex++)
                        {
                            var stream = streamLayout.OutputStreams[outputIndex];
                            var outputsVariablePtr = buffer.Add(new OpAccessChain(context.GetOrRegister(new PointerType(stream.Info.Type, Specification.StorageClass.Function)),
                                context.Bound++, outputsVariable,
                                [context.CompileConstant(arrayIndex).Id, context.CompileConstant(outputIndex).Id])).ResultId;
                            var outputSourcePtr = buffer.Add(new OpAccessChain(context.GetOrRegister(new PointerType(stream.InterfaceType, Specification.StorageClass.Output)),
                                context.Bound++, stream.Id,
                                [context.CompileConstant(arrayIndex).Id])).ResultId;
                            var outputsSourceValue = buffer.Add(new OpLoad(context.GetOrRegister(stream.InterfaceType), context.Bound++, outputSourcePtr, null, [])).ResultId;
                            outputsSourceValue = BuiltinProcessor.ConvertInterfaceVariable(buffer, context, stream.InterfaceType, stream.Info.Type, outputsSourceValue);
                            buffer.Add(new OpStore(outputsVariablePtr, outputsSourceValue, null, []));
                        }
                    }

                    return outputsVariable;
                }

                void FillTessellationArguments(Symbol function, Span<int> arguments)
                {
                    var functionType = (FunctionType)function.Type;
                    var functionTypeId = context.GetOrRegister(functionType);
                    for (int i = 0; i < functionType.ParameterTypes.Count; i++)
                    {
                        var parameterType = ((PointerType)functionType.ParameterTypes[i].Type).BaseType;
                        var parameterModifiers = functionType.ParameterTypes[i].Modifiers;
                        switch (parameterType)
                        {
                            // Hull/Domain inputs
                            case PatchType inputPatchType when
                                (inputPatchType.Kind == PatchTypeKindSDSL.Input && executionModel == ExecutionModel.TessellationControl)
                                || (inputPatchType.Kind == PatchTypeKindSDSL.Output && executionModel == ExecutionModel.TessellationEvaluation):
                                {
                                    arguments[i] = inputsVariable;
                                    break;
                                }
                            // Hull outputs
                            case PatchType { Kind: PatchTypeKindSDSL.Output } outputPatchType when executionModel == ExecutionModel.TessellationControl:
                                {
                                    arguments[i] = GenerateHullTessellationOutputs();
                                    break;
                                }
                            case StreamsType t when t.Kind is StreamsKindSDSL.Constants && parameterModifiers is ParameterModifiers.None or ParameterModifiers.In:
                                {
                                    // Parameter is "HS_CONSTANTS constants"
                                    var constantVariable = buffer.Insert(variableInsertIndex++, new OpVariable(context.GetOrRegister(new PointerType(streamLayout.ConstantsType!, Specification.StorageClass.Function)), context.Bound++, Specification.StorageClass.Function, null)).ResultId;
                                    arguments[i] = constantVariable;
                                    // Copy back values from semantic/builtin variables to Constants struct
                                    foreach (var stream in streamLayout.PatchInputStreams)
                                    {
                                        var inputPtr = buffer.Add(new OpAccessChain(context.GetOrRegister(new PointerType(stream.Info.Type, Specification.StorageClass.Function)), context.Bound++, constantVariable, [context.CompileConstant(stream.Info.StreamStructFieldIndex).Id])).ResultId;
                                        var inputResult = buffer.Add(new OpLoad(context.GetOrRegister(stream.InterfaceType), context.Bound++, stream.Id, null, [])).ResultId;
                                        inputResult = BuiltinProcessor.ConvertInterfaceVariable(buffer, context, stream.InterfaceType, stream.Info.Type, inputResult);
                                        buffer.Add(new OpStore(inputPtr, inputResult, null, []));
                                    }
                                    break;
                                }
                            case StreamsType t when t.Kind is StreamsKindSDSL.Output or StreamsKindSDSL.Constants && parameterModifiers == ParameterModifiers.Out:
                                {
                                    // Parameter is "out HS_OUTPUT output" or "out HS_CONSTANTS constants"
                                    var structType = t.Kind switch
                                    {
                                        StreamsKindSDSL.Output => streamLayout.OutputType,
                                        StreamsKindSDSL.Constants => streamLayout.ConstantsType!,
                                        _ => throw new NotSupportedException($"Unsupported StreamsKindSDSL for output parameter: {t.Kind}"),
                                    };
                                    var outVariable = buffer.Insert(variableInsertIndex++, new OpVariable(context.GetOrRegister(new PointerType(structType, Specification.StorageClass.Function)), context.Bound++, Specification.StorageClass.Function, null)).ResultId;
                                    arguments[i] = outVariable;
                                    break;
                                }
                            case var t when arguments[i] == 0:
                                throw new NotImplementedException($"Can't process argument {i + 1} of type {parameterType} in method {entryPoint.Id.Name}");
                        }
                    }
                }

                void ProcessTessellationArguments(Symbol function, Span<int> arguments)
                {
                    var functionType = (FunctionType)function.Type;
                    for (int i = 0; i < functionType.ParameterTypes.Count; i++)
                    {
                        var parameterType = ((PointerType)functionType.ParameterTypes[i].Type).BaseType;
                        var parameterModifiers = functionType.ParameterTypes[i].Modifiers;
                        switch (parameterType)
                        {
                            case StreamsType { Kind: StreamsKindSDSL.Output } when parameterModifiers == ParameterModifiers.Out:
                                {
                                    // Parameter is "out HS_OUTPUT output"
                                    var outputVariable = arguments[i];
                                    // Load as value
                                    outputVariable = buffer.Add(new OpLoad(context.GetOrRegister(streamLayout.OutputType), context.Bound++, outputVariable, null, [])).ResultId;
                                    // Do we need to index into array? if yes, get index (gl_invocationID)
                                    int? invocationIdValue = streamLayout.ArrayOutputSize != null ? GetOrDeclareBuiltInValue(ScalarType.UInt, "SV_OutputControlPointID") : null;
                                    // Copy back values from Output struct to semantic/builtin variables
                                    for (var outputIndex = 0; outputIndex < streamLayout.OutputStreams.Count; outputIndex++)
                                    {
                                        var stream = streamLayout.OutputStreams[outputIndex];
                                        var outputResult = buffer.Add(new OpCompositeExtract(context.GetOrRegister(stream.Info.Type), context.Bound++, outputVariable, [outputIndex])).ResultId;
                                        outputResult = BuiltinProcessor.ConvertInterfaceVariable(buffer, context, stream.Info.Type, stream.InterfaceType, outputResult);
                                        var outputTargetPtr = streamLayout.ArrayOutputSize != null
                                            ? buffer.Add(new OpAccessChain(context.GetOrRegister(new PointerType(stream.InterfaceType, Specification.StorageClass.Output)),
                                                context.Bound++, stream.Id,
                                                [invocationIdValue!.Value])).ResultId
                                            : stream.Id;
                                        buffer.Add(new OpStore(outputTargetPtr, outputResult, null, []));
                                    }
                                    break;
                                }
                            case StreamsType { Kind: StreamsKindSDSL.Constants } when parameterModifiers == ParameterModifiers.Out:
                                {
                                    // Parameter is "out HS_OUTPUT output"
                                    var outputVariable = arguments[i];
                                    // Load as value
                                    outputVariable = buffer.Add(new OpLoad(context.GetOrRegister(streamLayout.ConstantsType ?? throw new InvalidOperationException()), context.Bound++, outputVariable, null, [])).ResultId;
                                    // Copy back values from Output struct to semantic/builtin variables
                                    foreach (var stream in streamLayout.PatchOutputStreams)
                                    {
                                        var outputResult = buffer.Add(new OpCompositeExtract(context.GetOrRegister(stream.Info.Type), context.Bound++, outputVariable, [stream.Info.StreamStructFieldIndex])).ResultId;
                                        outputResult = BuiltinProcessor.ConvertInterfaceVariable(buffer, context, stream.Info.Type, stream.InterfaceType, outputResult);
                                        buffer.Add(new OpStore(stream.Id, outputResult, null, []));
                                    }
                                    break;
                                }
                        }
                    }
                }

                FillTessellationArguments(entryPoint, arguments);

                // Call main(inputs, output, ...)
                buffer.Add(new OpFunctionCall(voidType, context.Bound++, entryPoint.IdRef, new(arguments)));

                ProcessTessellationArguments(entryPoint, arguments);

                if (patchConstantEntryPoint != null)
                {
                    // Insert a barrier
                    buffer.Add(new OpControlBarrier(context.CompileConstant(2).Id, context.CompileConstant(4).Id, context.CompileConstant(0).Id));

                    liveAnalysis.MarkMethodUsed(patchConstantEntryPoint.IdRef);

                    // Load gl_InvocationID to check if we're invocation 0
                    var invocationIdValue = GetOrDeclareBuiltInValue(ScalarType.UInt, "SV_OutputControlPointID");

                    // Compare with 0
                    var zeroConstant = context.CompileConstant(0u).Id;
                    var isInvocationZero = buffer.Add(new OpIEqual(context.GetOrRegister(ScalarType.Boolean), context.Bound++, invocationIdValue, zeroConstant)).ResultId;

                    // Create labels for if-then-merge
                    var thenLabel = context.Bound++;
                    var mergeLabel = context.Bound++;

                    // Branch based on condition
                    buffer.Add(new OpSelectionMerge(mergeLabel, SelectionControlMask.None));
                    buffer.Add(new OpBranchConditional(isInvocationZero, thenLabel, mergeLabel, []));

                    // Then block: call patch constant function
                    buffer.Add(new OpLabel(thenLabel));

                    var patchConstantEntryPointType = (FunctionType)patchConstantEntryPoint.Type;
                    Span<int> patchArguments = stackalloc int[patchConstantEntryPointType.ParameterTypes.Count];
                    FillSemanticArguments(patchConstantEntryPointType, patchArguments);
                    FillTessellationArguments(patchConstantEntryPoint, patchArguments);
                    buffer.Add(new OpFunctionCall(voidType, context.Bound++, patchConstantEntryPoint.IdRef, new(patchArguments)));
                    ProcessTessellationArguments(patchConstantEntryPoint, patchArguments);

                    buffer.Add(new OpBranch(mergeLabel));

                    // Merge block
                    buffer.Add(new OpLabel(mergeLabel));
                }
            }
            else if (executionModel == ExecutionModel.Geometry)
            {
                // Change signature of main() to not use the output Stream anymore
                // TODO: Check it's really the 2nd parameter
                SpirvBuilder.FunctionRemoveParameter(context, buffer, entryPoint, 1);

                // Extract and remove execution mode (line, point, triangleadj, etc.)
                var executionMode = entryPointFunctionType.ParameterTypes[0].Modifiers;
                if (executionMode == ParameterModifiers.None)
                    throw new InvalidOperationException("Execution mode primitive is missing for first parameter of geometry shader");

                // Extract output topology from the GeometryStreamType parameter before removing it
                var outputStreamType = ((PointerType)entryPointFunctionType.ParameterTypes[1].Type).BaseType as GeometryStreamType
                    ?? throw new InvalidOperationException("Second parameter of geometry shader must be a GeometryStreamType");

                entryPointFunctionType.ParameterTypes[0] = entryPointFunctionType.ParameterTypes[0] with { Modifiers = ParameterModifiers.None };
                entryPointFunctionType.ParameterTypes.RemoveAt(1);

                context.ReplaceType(entryPointFunctionType, entryPointTypeId);
                context.Add(new OpExecutionMode(entryPoint.IdRef, executionMode switch
                {
                    ParameterModifiers.Point => ExecutionMode.InputPoints,
                    ParameterModifiers.Line => ExecutionMode.InputLines,
                    ParameterModifiers.LineAdjacency => ExecutionMode.InputLinesAdjacency,
                    ParameterModifiers.Triangle => ExecutionMode.Triangles,
                    ParameterModifiers.TriangleAdjacency => ExecutionMode.InputTrianglesAdjacency,
                    _ => throw new NotSupportedException($"Unsupported geometry input execution mode: {executionMode}"),
                }, []));
                context.Add(new OpExecutionMode(entryPoint.IdRef, outputStreamType.Kind switch
                {
                    GeometryStreamOutputKindSDSL.Point => ExecutionMode.OutputPoints,
                    GeometryStreamOutputKindSDSL.Line => ExecutionMode.OutputLineStrip,
                    GeometryStreamOutputKindSDSL.Triangle => ExecutionMode.OutputTriangleStrip,
                    _ => throw new NotSupportedException($"Unsupported geometry stream output kind: {outputStreamType.Kind}"),
                }, []));
                // Vulkan requires the invocation count on every geometry shader (HLSL [instance] defaults to 1)
                context.Add(new OpExecutionMode(entryPoint.IdRef, ExecutionMode.Invocations, new(1)));

                arguments[0] = inputsVariable;

                // Call main(inputs) without 2nd argument
                buffer.Add(new OpFunctionCall(voidType, context.Bound++, entryPoint.IdRef, [arguments[0], .. arguments[2..]]));
            }
        }
        else
        {
            // We assume a void returning function and Input/Output is all handled with streams
            // Note: we could in the future support having Input/Output in the function signature, just like we do for HS/DS/GS

            // Copy variables from input to streams struct
            foreach (var stream in streamLayout.InputStreams)
            {
                var streamPointer = buffer.Add(new OpAccessChain(context.GetOrRegister(new PointerType(stream.Info.Type, Specification.StorageClass.Private)), context.Bound++, streamLayout.StreamsVariableId, [context.CompileConstant(stream.Info.StreamStructFieldIndex).Id])).ResultId;
                var inputResult = buffer.Add(new OpLoad(context.GetOrRegister(stream.InterfaceType), context.Bound++, stream.Id, null, [])).ResultId;
                inputResult = BuiltinProcessor.ConvertInterfaceVariable(buffer, context, stream.InterfaceType, stream.Info.Type, inputResult);
                buffer.Add(new OpStore(streamPointer, inputResult, null, []));
            }

            // Call main()
            buffer.Add(new OpFunctionCall(voidType, context.Bound++, entryPoint.IdRef, new(arguments)));

            // Copy variables from streams struct to output
            foreach (var stream in streamLayout.OutputStreams)
            {
                var baseType = stream.Info.Type;
                var streamPointer = buffer.Add(new OpAccessChain(context.GetOrRegister(new PointerType(stream.Info.Type, Specification.StorageClass.Private)), context.Bound++, streamLayout.StreamsVariableId, [context.CompileConstant(stream.Info.StreamStructFieldIndex).Id])).ResultId;
                var outputResult = buffer.Add(new OpLoad(context.Types[baseType], context.Bound++, streamPointer, null, [])).ResultId;
                outputResult = BuiltinProcessor.ConvertInterfaceVariable(buffer, context, stream.Info.Type, stream.InterfaceType, outputResult);
                buffer.Add(new OpStore(stream.Id, outputResult, null, []));
            }
        }

        buffer.Add(new OpReturn());
        buffer.Add(new OpFunctionEnd());

        // Note: we overallocate and filter with UsedThisStage after
        Span<int> entryPointInterfaceVariables = stackalloc int[streamLayout.InputStreams.Count + streamLayout.OutputStreams.Count + streamLayout.PatchInputStreams.Count + streamLayout.PatchOutputStreams.Count + 1 + analysisResult.Variables.Count + analysisResult.CBuffers.Count + analysisResult.Resources.Count + entryPointExtraVariables.Count];
        int pvariableIndex = 0;
        foreach (var inputStream in streamLayout.InputStreams)
            if (inputStream.Info.UsedThisStage)
                entryPointInterfaceVariables[pvariableIndex++] = inputStream.Id;
        foreach (var outputStream in streamLayout.OutputStreams)
            if (outputStream.Info.UsedThisStage)
                entryPointInterfaceVariables[pvariableIndex++] = outputStream.Id;
        foreach (var inputStream in streamLayout.PatchInputStreams)
            if (inputStream.Info.UsedThisStage)
                entryPointInterfaceVariables[pvariableIndex++] = inputStream.Id;
        foreach (var outputStream in streamLayout.PatchOutputStreams)
            if (outputStream.Info.UsedThisStage)
                entryPointInterfaceVariables[pvariableIndex++] = outputStream.Id;
        entryPointInterfaceVariables[pvariableIndex++] = streamLayout.StreamsVariableId;
        foreach (var variable in analysisResult.Variables)
        {
            if (variable.Value.UsedThisStage)
                entryPointInterfaceVariables[pvariableIndex++] = variable.Key;
        }
        foreach (var cbuffer in analysisResult.CBuffers)
        {
            if (cbuffer.Value.UsedThisStage)
                entryPointInterfaceVariables[pvariableIndex++] = cbuffer.Key;
        }
        foreach (var resource in analysisResult.Resources)
        {
            if (resource.Value.UsedThisStage)
                entryPointInterfaceVariables[pvariableIndex++] = resource.Key;
        }

        foreach (var variable in entryPointExtraVariables)
        {
            entryPointInterfaceVariables[pvariableIndex++] = variable;
        }

        liveAnalysis.ExtraReferencedMethods.Add(newEntryPointFunction);

        return new InterfaceProcessor.EntryPointInfo(entryPointName, newEntryPointFunction.ResultId, executionModel, [.. entryPointInterfaceVariables.Slice(0, pvariableIndex)]) { ArrayInputSize = streamLayout.ArrayInputSize };
    }

    /// <summary>Generates a SPIR-V entry point wrapper for a ray tracing pipeline stage.</summary>
    public static InterfaceProcessor.EntryPointInfo GenerateRayTracingWrapper(SpirvContext context,
        SpirvBuffer buffer,
        Symbol entryPoint,
        ExecutionModel executionModel,
        AnalysisResult analysisResult,
        LiveAnalysis liveAnalysis,
        List<AnyHitPayload> anyHitPayloads)
    {
        var functionType = (FunctionType)entryPoint.Type;
        var voidType = context.GetOrRegister(ScalarType.Void);
        var wrapperType = context.GetOrRegister(new FunctionType(ScalarType.Void, []));
        var wrapper = buffer.Add(new OpFunction(voidType, context.Bound++, FunctionControlMask.None, wrapperType));
        buffer.Add(new OpLabel(context.Bound++));
        var variableInsertIndex = buffer.Count;
        context.AddName(wrapper, $"{entryPoint.Id.Name}_Wrapper");

        foreach (var variable in analysisResult.Variables)
        {
            if (variable.Value.UsedThisStage && variable.Value.VariableMethodInitializerId is int initId
                && variable.Value.Type.StorageClass != Specification.StorageClass.Uniform)
            {
                liveAnalysis.ExtraReferencedMethods.Add(initId);
                var valueType = variable.Value.Type.BaseType;
                var initCall = buffer.Add(new OpFunctionCall(context.GetOrRegister(valueType), context.Bound++, initId, []));
                buffer.Add(new OpStore(variable.Value.VariableId, initCall.ResultId, null, []));
            }
        }

        var extraInterface = new List<int>();
        Span<int> arguments = stackalloc int[functionType.ParameterTypes.Count];
        int copyBackGlobal = 0, copyBackLocal = 0, copyBackTypeId = 0;

        if (functionType.ParameterTypes.Count >= 1)
        {
            var incomingClass = executionModel == ExecutionModel.CallableKHR
                ? Specification.StorageClass.IncomingCallableDataKHR
                : Specification.StorageClass.IncomingRayPayloadKHR;
            var payloadType = ((PointerType)functionType.ParameterTypes[0].Type).BaseType;
            var payloadTypeId = context.GetOrRegister(payloadType);
            var incomingVar = IncomingVariable(context, context.GetOrRegister(new PointerType(payloadType, incomingClass)), incomingClass);
            extraInterface.Add(incomingVar);

            var localPayload = buffer.Insert(variableInsertIndex++, new OpVariable(context.GetOrRegister(new PointerType(payloadType, Specification.StorageClass.Function)), context.Bound++, Specification.StorageClass.Function, null)).ResultId;
            var loaded = buffer.Add(new OpLoad(payloadTypeId, context.Bound++, incomingVar, null, [])).ResultId;
            buffer.Add(new OpStore(localPayload, loaded, null, []));
            arguments[0] = localPayload;
            (copyBackGlobal, copyBackLocal, copyBackTypeId) = (incomingVar, localPayload, payloadTypeId);
        }

        if (functionType.ParameterTypes.Count == 2)
        {
            var attrType = ((PointerType)functionType.ParameterTypes[1].Type).BaseType;
            var attrTypeId = context.GetOrRegister(attrType);
            var attrVar = context.Add(new OpVariable(context.GetOrRegister(new PointerType(attrType, Specification.StorageClass.HitAttributeKHR)), context.Bound++, Specification.StorageClass.HitAttributeKHR, null)).ResultId;
            extraInterface.Add(attrVar);

            var localAttr = buffer.Insert(variableInsertIndex++, new OpVariable(context.GetOrRegister(new PointerType(attrType, Specification.StorageClass.Function)), context.Bound++, Specification.StorageClass.Function, null)).ResultId;
            var loaded = buffer.Add(new OpLoad(attrTypeId, context.Bound++, attrVar, null, [])).ResultId;
            buffer.Add(new OpStore(localAttr, loaded, null, []));
            arguments[1] = localAttr;
        }

        if (executionModel == ExecutionModel.AnyHitKHR && copyBackGlobal != 0)
            anyHitPayloads.Add(new(entryPoint.IdRef, copyBackGlobal, copyBackTypeId));

        buffer.Add(new OpFunctionCall(voidType, context.Bound++, entryPoint.IdRef, new(arguments)));

        if (copyBackGlobal != 0)
        {
            var updated = buffer.Add(new OpLoad(copyBackTypeId, context.Bound++, copyBackLocal, null, [])).ResultId;
            buffer.Add(new OpStore(copyBackGlobal, updated, null, []));
        }

        buffer.Add(new OpReturn());
        buffer.Add(new OpFunctionEnd());

        // Collect all global interface variables referenced by this stage
        var interfaceVars = new HashSet<int>(extraInterface);
        foreach (var v in analysisResult.Variables)
            if (v.Value.UsedThisStage) interfaceVars.Add(v.Key);
        foreach (var cb in analysisResult.CBuffers)
            if (cb.Value.UsedThisStage) interfaceVars.Add(cb.Key);
        foreach (var res in analysisResult.Resources)
            if (res.Value.UsedThisStage) interfaceVars.Add(res.Key);

        var contextGlobals = new HashSet<int>();
        var shaderRecordVars = new HashSet<int>();
        var hitAttrVars = new HashSet<int>();
        foreach (var i in context)
        {
            if (i.Op == Op.OpVariable && (OpVariable)i is { } v)
            {
                if (v.StorageClass is Specification.StorageClass.Input or Specification.StorageClass.RayPayloadKHR or Specification.StorageClass.HitAttributeKHR or Specification.StorageClass.CallableDataKHR)
                    contextGlobals.Add(v.ResultId);
                if (v.StorageClass == Specification.StorageClass.HitAttributeKHR)
                    hitAttrVars.Add(v.ResultId);
            }
        }
        foreach (var v in analysisResult.Variables)
        {
            if (v.Value.Type.StorageClass == Specification.StorageClass.ShaderRecordBufferKHR)
                shaderRecordVars.Add(v.Key);
        }
        if (contextGlobals.Count > 0)
        {
            foreach (var method in liveAnalysis.ReferencedMethods)
            {
                if (!method.Value.UsedThisStage)
                    continue;
                var (start, end) = SpirvBuilder.FindMethodBounds(buffer, method.Key);
                for (var idx = start; idx < end; idx++)
                {
                    foreach (var op in buffer[idx].Data)
                    {
                        if (op.Kind == OperandKind.IdRef && contextGlobals.Contains(op.Words[0]))
                            interfaceVars.Add(op.Words[0]);
                    }
                }
            }
        }

        var recordCount = 0;
        var hitAttrCount = 0;
        foreach (var v in interfaceVars)
        {
            if (shaderRecordVars.Contains(v)) recordCount++;
            if (hitAttrVars.Contains(v)) hitAttrCount++;
        }
        if (recordCount > 1)
            throw new InvalidOperationException($"Ray tracing stage '{entryPoint.Id.Name}' uses {recordCount} [shaderrecord] variables; at most one is allowed per entry point.");
        if (hitAttrCount > 1)
            throw new InvalidOperationException($"Ray tracing stage '{entryPoint.Id.Name}' uses {hitAttrCount} distinct hit attribute types; at most one is allowed per entry point.");

        liveAnalysis.ExtraReferencedMethods.Add(wrapper);
        return new InterfaceProcessor.EntryPointInfo(entryPoint.Id.Name, wrapper.ResultId, executionModel, [.. interfaceVars]);
    }

    /// <summary>An any-hit entry point with its payload: the variable it is read from and written back to, and its type.</summary>
    public readonly record struct AnyHitPayload(int Function, int IncomingVariable, int PayloadType);

    // Stages with the same payload type share one incoming variable, so a helper they share can write it back
    private static int IncomingVariable(SpirvContext context, int pointerType, Specification.StorageClass storageClass)
    {
        foreach (var i in context)
        {
            if (i.Op == Op.OpVariable && (OpVariable)i is { } v && v.StorageClass == storageClass && v.ResultType == pointerType)
                return v.ResultId;
        }
        return context.Add(new OpVariable(pointerType, context.Bound++, storageClass, null)).ResultId;
    }

    /// <summary>Copies the payload back before each instruction that ends an any-hit invocation, and before each call that may.</summary>
    /// <remarks>Such an invocation never returns, so the copies out of inout arguments after the calls would never run.</remarks>
    public static void InsertAnyHitPayloadCopyBacks(SpirvContext context, SpirvBuffer buffer, List<AnyHitPayload> anyHitPayloads)
    {
        if (anyHitPayloads.Count == 0)
            return;
        var terminating = new HashSet<int>();
        var callSites = new Dictionary<int, List<(int Caller, int CallId)>>();
        var currentFn = 0;
        foreach (var i in buffer)
        {
            if (i.Op == Op.OpFunction)
                currentFn = i.Words[2];
            else if (i.Op is Op.OpTerminateRayKHR or Op.OpIgnoreIntersectionKHR)
                terminating.Add(currentFn);
            else if (i.Op == Op.OpFunctionCall)
            {
                if (!callSites.TryGetValue(i.Words[3], out var list))
                    callSites[i.Words[3]] = list = [];
                list.Add((currentFn, i.Words[2]));
            }
        }
        if (terminating.Count == 0)
            return;

        bool changed;
        do
        {
            changed = false;
            foreach (var (callee, sites) in callSites)
            {
                if (terminating.Contains(callee))
                {
                    foreach (var site in sites)
                        changed |= terminating.Add(site.Caller);
                }
            }
        } while (changed);

        var payloads = new Dictionary<int, (int Pointer, AnyHitPayload Payload)>();
        foreach (var anyHit in anyHitPayloads)
        {
            if (FunctionParameters(buffer, anyHit.Function) is [var parameter, ..])
                payloads[anyHit.Function] = (parameter, anyHit);
        }
        FindHelperPayloads(buffer, terminating, callSites, payloads);

        foreach (var (fn, (pointer, payload)) in payloads)
        {
            var (start, end) = SpirvBuilder.FindMethodBounds(buffer, fn);
            for (var idx = end - 1; idx >= start; idx--)
            {
                var instruction = buffer[idx];
                if (instruction.Op is Op.OpTerminateRayKHR or Op.OpIgnoreIntersectionKHR
                    || (instruction.Op == Op.OpFunctionCall && terminating.Contains(instruction.Words[3])))
                {
                    var loaded = buffer.Insert(idx, new OpLoad(payload.PayloadType, context.Bound++, pointer, null, [])).ResultId;
                    buffer.Insert(idx + 1, new OpStore(payload.IncomingVariable, loaded, null, []));
                }
            }
        }
    }

    // A helper that may end the hit holds the payload in a parameter when every call passes the caller's payload,
    // as a pointer or as an inout copy (stored from it before the call, copied back to it after)
    private static void FindHelperPayloads(SpirvBuffer buffer, HashSet<int> terminating,
        Dictionary<int, List<(int Caller, int CallId)>> callSites, Dictionary<int, (int Pointer, AnyHitPayload Payload)> payloads)
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var callee in terminating)
            {
                if (payloads.ContainsKey(callee) || !callSites.TryGetValue(callee, out var sites))
                    continue;
                var argumentIndex = -1;
                AnyHitPayload payload = default;
                foreach (var (caller, callId) in sites)
                {
                    var index = payloads.TryGetValue(caller, out var callerPayload) ? PayloadArgumentIndex(buffer, caller, callId, callerPayload.Pointer) : -1;
                    if (index < 0 || (argumentIndex >= 0 && (index != argumentIndex || callerPayload.Payload.IncomingVariable != payload.IncomingVariable)))
                    {
                        argumentIndex = -1;
                        break;
                    }
                    (argumentIndex, payload) = (index, callerPayload.Payload);
                }
                if (argumentIndex >= 0)
                {
                    payloads[callee] = (FunctionParameters(buffer, callee)[argumentIndex], payload);
                    changed = true;
                }
            }
        } while (changed);
    }

    private static int PayloadArgumentIndex(SpirvBuffer buffer, int caller, int callId, int payload)
    {
        var (start, end) = SpirvBuilder.FindMethodBounds(buffer, caller);
        var loadSources = new Dictionary<int, int>();
        var copiedIn = new HashSet<int>();
        var copiedOut = new HashSet<int>();
        var arguments = Array.Empty<int>();
        for (var idx = start; idx < end; idx++)
        {
            var instruction = buffer[idx];
            if (instruction.Op == Op.OpLoad)
                loadSources[instruction.Words[2]] = instruction.Words[3];
            else if (instruction.Op == Op.OpStore && loadSources.TryGetValue(instruction.Words[2], out var source))
            {
                if (source == payload)
                    copiedIn.Add(instruction.Words[1]);
                if (instruction.Words[1] == payload)
                    copiedOut.Add(source);
            }
            else if (instruction.Op == Op.OpFunctionCall && instruction.Words[2] == callId)
                arguments = instruction.Words[4..].ToArray();
        }
        for (var index = 0; index < arguments.Length; index++)
        {
            if (arguments[index] == payload || (copiedIn.Contains(arguments[index]) && copiedOut.Contains(arguments[index])))
                return index;
        }
        return -1;
    }

    private static List<int> FunctionParameters(SpirvBuffer buffer, int functionId)
    {
        var (start, end) = SpirvBuilder.FindMethodBounds(buffer, functionId);
        var parameters = new List<int>();
        for (var idx = start + 1; idx < end && buffer[idx].Op != Op.OpLabel; idx++)
        {
            if (buffer[idx].Op == Op.OpFunctionParameter)
                parameters.Add(buffer[idx].Words[2]);
        }
        return parameters;
    }
}
