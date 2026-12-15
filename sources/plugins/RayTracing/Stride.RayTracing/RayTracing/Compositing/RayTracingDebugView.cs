// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Rendering.RayTracing;

/// <summary>What <see cref="ForwardRendererRayTracing"/> draws over the view to inspect the ray tracing scene.</summary>
public enum RayTracingDebugView
{
    /// <summary>The view as rendered.</summary>
    None,

    /// <summary>The albedo at the closest hit of one camera ray per pixel.</summary>
    HitAlbedo,
}
