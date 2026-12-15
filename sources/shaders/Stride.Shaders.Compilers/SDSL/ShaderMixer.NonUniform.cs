// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Compilers.SDSL;

public partial class ShaderMixer
{
    /// <summary>Decorates NonUniform what a NonUniformResourceIndex reaches, including locals, branches, arithmetic and method parameters.</summary>
    private static void DecorateNonUniformResources(SpirvContext context, SpirvBuffer temp)
    {
        var nonUniform = new HashSet<int>();
        var opaqueTypes = new HashSet<int>();
        foreach (var i in context)
        {
            if (i.Op == Op.OpDecorate && (OpDecorate)i is { Decoration: Decoration.NonUniform } decorate)
                nonUniform.Add(decorate.Target);
            else if (i.Op is Op.OpTypeImage or Op.OpTypeSampler or Op.OpTypeSampledImage)
                opaqueTypes.Add(i.Data.Memory.Span[1]);
        }
        if (nonUniform.Count == 0)
            return;

        // Track Function/Private OpVariables separately: SPIR-V forbids OpDecorate NonUniform on OpVariable
        var localVars = new HashSet<int>();
        var nonUniformVars = new HashSet<int>();
        var parameters = new Dictionary<int, List<int>>();
        List<int>? currentParameters = null;
        foreach (var i in temp)
        {
            if (i.Op == Op.OpFunction)
                parameters[((OpFunction)i).ResultId] = currentParameters = [];
            else if (i.Op == Op.OpFunctionParameter)
                currentParameters!.Add(((OpFunctionParameter)i).ResultId);
            else if (i.Op == Op.OpVariable && (OpVariable)i is { StorageClass: StorageClass.Function or StorageClass.Private } localVar)
                localVars.Add(localVar.ResultId);
        }

        // A method can come before its callers: repeat until nothing is added
        var added = new List<int>();
        bool changed;
        do
        {
            changed = false;
            foreach (var i in temp)
            {
                switch (i.Op)
                {
                    case Op.OpStore when nonUniform.Contains(i.Words[2]) && localVars.Contains(i.Words[1]):
                        if (nonUniformVars.Add(i.Words[1]))
                            changed = true;
                        break;
                    case Op.OpAccessChain when (OpAccessChain)i is { } chain && (nonUniform.Contains(chain.BaseId) || AnyNonUniform(chain.Indexes.Elements.Span)):
                        Add(chain.ResultId);
                        break;
                    case Op.OpInBoundsAccessChain when (OpInBoundsAccessChain)i is { } chain && (nonUniform.Contains(chain.BaseId) || AnyNonUniform(chain.Indexes.Elements.Span)):
                        Add(chain.ResultId);
                        break;
                    case Op.OpLoad when (OpLoad)i is { } load && (nonUniformVars.Contains(load.Pointer) || (opaqueTypes.Contains(load.ResultType) && nonUniform.Contains(load.Pointer))):
                        Add(load.ResultId);
                        break;
                    case Op.OpSampledImage when (OpSampledImage)i is { } sampledImage && (nonUniform.Contains(sampledImage.Image) || nonUniform.Contains(sampledImage.Sampler)):
                        Add(sampledImage.ResultId);
                        break;
                    case Op.OpImage when (OpImage)i is { } image && nonUniform.Contains(image.SampledImage):
                        Add(image.ResultId);
                        break;
                    case Op.OpCopyObject when (OpCopyObject)i is { } copy && nonUniform.Contains(copy.Operand):
                        Add(copy.ResultId);
                        break;
                    case Op.OpSelect:
                        if (AnyNonUniform(i.Words[3..]))
                            Add(i.Words[2]);
                        break;
                    case Op.OpPhi:
                        var phiWords = i.Words;
                        for (var k = 3; k < phiWords.Length; k += 2)
                        {
                            if (nonUniform.Contains(phiWords[k]))
                            {
                                Add(phiWords[2]);
                                break;
                            }
                        }
                        break;
                    case Op.OpBitcast or Op.OpSConvert or Op.OpUConvert or Op.OpConvertFToU or Op.OpConvertFToS
                        or Op.OpIAdd or Op.OpISub or Op.OpIMul or Op.OpUDiv or Op.OpSDiv or Op.OpUMod or Op.OpSRem or Op.OpSMod
                        or Op.OpShiftRightLogical or Op.OpShiftRightArithmetic or Op.OpShiftLeftLogical
                        or Op.OpBitwiseOr or Op.OpBitwiseXor or Op.OpBitwiseAnd or Op.OpNot or Op.OpSNegate:
                        if (AnyNonUniform(i.Words[3..]))
                            Add(i.Words[2]);
                        break;
                    case Op.OpCompositeExtract:
                        if (nonUniform.Contains(i.Words[3]))
                            Add(i.Words[2]);
                        break;
                    case Op.OpFunctionCall when (OpFunctionCall)i is { } call && parameters.TryGetValue(call.Function, out var calleeParameters):
                        var arguments = call.Arguments.Elements.Span;
                        for (var k = 0; k < arguments.Length && k < calleeParameters.Count; k++)
                        {
                            if (nonUniform.Contains(arguments[k]))
                                Add(calleeParameters[k]);
                            if (nonUniformVars.Contains(arguments[k]) && nonUniformVars.Add(calleeParameters[k]))
                                changed = true;
                        }
                        break;
                }
            }
        } while (changed);

        foreach (var id in added)
            context.Add(new OpDecorate(id, Decoration.NonUniform, []));

        bool AnyNonUniform(ReadOnlySpan<int> ids)
        {
            foreach (var id in ids)
            {
                if (nonUniform.Contains(id))
                    return true;
            }
            return false;
        }

        void Add(int id)
        {
            if (nonUniform.Add(id))
            {
                added.Add(id);
                changed = true;
            }
        }
    }
}
