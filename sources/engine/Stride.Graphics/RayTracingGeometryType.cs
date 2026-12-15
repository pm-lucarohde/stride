// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   The kind of primitives a <see cref="RayTracingGeometryDescription"/> holds.
/// </summary>
public enum RayTracingGeometryType
{
    /// <summary>Triangles, from a vertex buffer and an optional index buffer.</summary>
    Triangles,

    /// <summary>Axis-aligned bounding boxes, intersected by an intersection shader.</summary>
    Aabbs,
}
