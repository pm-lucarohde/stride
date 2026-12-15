// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   One geometry of a bottom-level <see cref="AccelerationStructure"/>: triangles or bounding boxes.
/// </summary>
public struct RayTracingGeometryDescription
{
    /// <summary>The kind of primitives: which of <see cref="Triangles"/> and <see cref="Aabbs"/> is used.</summary>
    public RayTracingGeometryType Type;

    /// <summary>The options of the geometry.</summary>
    public RayTracingGeometryFlags Flags;

    /// <summary>The triangles, when <see cref="Type"/> is <see cref="RayTracingGeometryType.Triangles"/>.</summary>
    public RayTracingTriangles Triangles;

    /// <summary>The boxes, when <see cref="Type"/> is <see cref="RayTracingGeometryType.Aabbs"/>.</summary>
    public RayTracingAabbs Aabbs;

    /// <summary>
    ///   Creates a geometry of triangles.
    /// </summary>
    public static RayTracingGeometryDescription FromTriangles(in RayTracingTriangles triangles, RayTracingGeometryFlags flags = RayTracingGeometryFlags.Opaque)
        => new() { Type = RayTracingGeometryType.Triangles, Flags = flags, Triangles = triangles };

    /// <summary>
    ///   Creates a geometry of axis-aligned bounding boxes.
    /// </summary>
    public static RayTracingGeometryDescription FromAabbs(in RayTracingAabbs aabbs, RayTracingGeometryFlags flags = RayTracingGeometryFlags.Opaque)
        => new() { Type = RayTracingGeometryType.Aabbs, Flags = flags, Aabbs = aabbs };

    /// <summary>
    ///   Gets the number of primitives: triangles or boxes.
    /// </summary>
    public readonly int PrimitiveCount => Type == RayTracingGeometryType.Triangles ? Triangles.TriangleCount : Aabbs.Count;
}
