// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   Options for a geometry in a bottom-level <see cref="AccelerationStructure"/>.
/// </summary>
[Flags]
public enum RayTracingGeometryFlags
{
    /// <summary>No option: any-hit shaders run for the geometry.</summary>
    None = 0,

    /// <summary>The geometry has no transparency: no any-hit shader runs for it, which makes tracing faster.</summary>
    Opaque = 1,

    /// <summary>The any-hit shader runs at most once per primitive along a ray.</summary>
    NoDuplicateAnyHitInvocation = 2,
}
