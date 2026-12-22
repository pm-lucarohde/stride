// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Rendering.RayTracing;

/// <summary>What <see cref="ForwardRendererRayTracing"/> draws over the view to inspect the ray tracing scene and GI.</summary>
public enum RayTracingDebugView
{
    /// <summary>The view as rendered.</summary>
    None,

    /// <summary>The albedo at the closest hit of one camera ray per pixel.</summary>
    HitAlbedo,

    /// <summary>Dominant surfel irradiance tinted subtly by surfel index.</summary>
    Surfels,

    /// <summary>Spatial grid cell surfel density heatmap.</summary>
    GridHeatmap,

    /// <summary>Per-surfel irradiance variance heatmap.</summary>
    Variance,

    /// <summary>Per-surfel allocated ray count heatmap.</summary>
    RayCounts,

    /// <summary>Active probe clipmap level color-coded and modulated by probe irradiance.</summary>
    ProbeLevels,

    /// <summary>Indirect diffuse irradiance, upsampled as the opaque pass does it.</summary>
    IndirectDiffuse,
}
