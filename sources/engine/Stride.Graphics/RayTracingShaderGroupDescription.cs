// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>Describes one shader group of a <see cref="RayTracingPipelineState"/> by the entry point names in its effect library.</summary>
public readonly record struct RayTracingShaderGroupDescription
{
    /// <summary>The kind of shader group.</summary>
    public RayTracingShaderGroupType Type { get; init; }

    /// <summary>Entry point name for a <see cref="RayTracingShaderGroupType.General"/> group.</summary>
    public string GeneralShader { get; init; }

    /// <summary>Optional closest-hit entry point name for a hit group.</summary>
    public string ClosestHitShader { get; init; }

    /// <summary>Optional any-hit entry point name for a hit group.</summary>
    public string AnyHitShader { get; init; }

    /// <summary>Intersection entry point name for a <see cref="RayTracingShaderGroupType.ProceduralHitGroup"/>.</summary>
    public string IntersectionShader { get; init; }

    /// <summary>Creates a general group for a ray generation, miss or callable entry point.</summary>
    public static RayTracingShaderGroupDescription General(string shaderName) => new()
    {
        Type = RayTracingShaderGroupType.General,
        GeneralShader = shaderName,
    };

    /// <summary>Creates a triangle hit group with optional closest-hit and any-hit entry points.</summary>
    public static RayTracingShaderGroupDescription TrianglesHitGroup(string closestHitShader, string anyHitShader = null) => new()
    {
        Type = RayTracingShaderGroupType.TrianglesHitGroup,
        ClosestHitShader = closestHitShader,
        AnyHitShader = anyHitShader,
    };

    /// <summary>Creates a procedural hit group with an intersection entry point and optional hit shaders.</summary>
    public static RayTracingShaderGroupDescription ProceduralHitGroup(string intersectionShader, string closestHitShader = null, string anyHitShader = null) => new()
    {
        Type = RayTracingShaderGroupType.ProceduralHitGroup,
        IntersectionShader = intersectionShader,
        ClosestHitShader = closestHitShader,
        AnyHitShader = anyHitShader,
    };
}
