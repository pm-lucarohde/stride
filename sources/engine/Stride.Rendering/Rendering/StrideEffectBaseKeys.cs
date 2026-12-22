// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Rendering;
using Stride.Shaders;

namespace Stride.Rendering
{
    [EffectKeys]
    public static class StrideEffectBaseKeys
    {
        public static readonly PermutationParameterKey<ShaderSource> ExtensionPostVertexStageShader = ParameterKeys.NewPermutation<ShaderSource>();

        public static readonly PermutationParameterKey<ShaderSource> ComputeVelocityShader = ParameterKeys.NewPermutation<ShaderSource>();

        public static readonly PermutationParameterKey<ShaderSource> RenderTargetExtensions = ParameterKeys.NewPermutation<ShaderSource>();

        public static readonly PermutationParameterKey<bool> HasInstancing = ParameterKeys.NewPermutation<bool>();

        public static readonly PermutationParameterKey<int> ModelTransformUsage = ParameterKeys.NewPermutation<int>();

        public static readonly PermutationParameterKey<int> MorphTargets = ParameterKeys.NewPermutation<int>();

        /// <summary>Compiles the effect for Direct3D 12 with the compiler that ray queries and bindless tables need.</summary>
        /// <remarks>The passes of a mesh give equal depths only when one compiler built all their vertex shaders.</remarks>
        public static readonly PermutationParameterKey<bool> UseDxc = ParameterKeys.NewPermutation<bool>();
    }
}
