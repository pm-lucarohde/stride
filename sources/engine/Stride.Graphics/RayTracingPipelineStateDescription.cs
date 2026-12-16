// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders;

namespace Stride.Graphics;

/// <summary>Describes a <see cref="RayTracingPipelineState"/> created from a ray tracing effect library.</summary>
public struct RayTracingPipelineStateDescription
{
    /// <summary>The compiled effect library holding the ray tracing shader entry points.</summary>
    public EffectBytecode EffectBytecode;

    /// <summary>The root signature matching the effect's resource groups.</summary>
    public RootSignature RootSignature;

    /// <summary>The shader groups exposed to <see cref="ShaderBindingTable"/> records, indexed in order.</summary>
    public RayTracingShaderGroupDescription[] ShaderGroups;

    /// <summary>The deepest recursive ray trace depth allowed (at least 1).</summary>
    public int MaxRayRecursionDepth;

    /// <summary>The largest ray payload size in bytes.</summary>
    public int MaxPayloadSize;

    /// <summary>The largest hit attribute size in bytes (8 for triangle barycentrics).</summary>
    public int MaxAttributeSize;

    /// <summary>The largest inline data in bytes that a shader binding table record gives its shader, or 0 for none.</summary>
    /// <remarks>At most <see cref="RayTracingPipelineState.ShaderRecordSizeLimit"/>; shader binding tables reject records with more data.</remarks>
    public int MaxShaderRecordSize;

    /// <summary>Initializes a description with default recursion depth of 1 and attribute size of 8 bytes.</summary>
    public RayTracingPipelineStateDescription()
    {
        MaxRayRecursionDepth = 1;
        MaxAttributeSize = 8;
    }
}
