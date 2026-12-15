// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   The hardware ray tracing models a device can run.
/// </summary>
[Flags]
public enum RayTracingSupport
{
    /// <summary>No hardware ray tracing.</summary>
    None = 0,

    /// <summary>Rays traced from compute, pixel and other shaders with a ray query (inline ray tracing).</summary>
    Inline = 1,

    /// <summary>Ray tracing pipelines: ray generation, hit and miss shaders, dispatched with a shader binding table.</summary>
    Pipeline = 2,
}
