// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   Options for an instance in a top-level <see cref="AccelerationStructure"/>.
/// </summary>
[Flags]
public enum RayTracingInstanceFlags : byte
{
    /// <summary>No option.</summary>
    None = 0,

    /// <summary>Back faces are not culled for the instance.</summary>
    TriangleCullDisable = 1,

    /// <summary>Counter-clockwise triangles (in object space) are front faces, instead of clockwise ones.</summary>
    TriangleFrontCounterClockwise = 2,

    /// <summary>All geometries of the instance are opaque, whatever their flags.</summary>
    ForceOpaque = 4,

    /// <summary>No geometry of the instance is opaque, whatever its flags.</summary>
    ForceNonOpaque = 8,
}
