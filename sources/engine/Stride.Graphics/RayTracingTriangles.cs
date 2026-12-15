// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   Triangles for a bottom-level <see cref="AccelerationStructure"/>, read from buffers created with <see cref="BufferFlags.AccelerationStructureInput"/>.
/// </summary>
public struct RayTracingTriangles
{
    /// <summary>The buffer holding the vertex positions.</summary>
    public Buffer VertexBuffer;

    /// <summary>The offset of the first vertex position in <see cref="VertexBuffer"/>, in bytes.</summary>
    public int VertexOffset;

    /// <summary>The distance between two vertex positions, in bytes.</summary>
    public int VertexStride;

    /// <summary>The number of vertices the triangles index.</summary>
    public int VertexCount;

    /// <summary>The format of a position, such as <see cref="PixelFormat.R32G32B32_Float"/>; only its first three components are read.</summary>
    public PixelFormat VertexFormat;

    /// <summary>The buffer holding the indices, three per triangle; <see langword="null"/> with <see cref="IndexCount"/> 0 for one triangle per three vertices.</summary>
    public Buffer IndexBuffer;

    /// <summary>The offset of the first index in <see cref="IndexBuffer"/>, in bytes.</summary>
    public int IndexOffset;

    /// <summary>The number of indices, or 0 without indices.</summary>
    public int IndexCount;

    /// <summary>The size of an index.</summary>
    public IndexElementSize IndexFormat;

    /// <summary>An optional buffer holding a row-major 3×4 transform applied to the positions, or <see langword="null"/>.</summary>
    public Buffer TransformBuffer;

    /// <summary>The offset of the transform in <see cref="TransformBuffer"/>, in bytes; a multiple of 16.</summary>
    public int TransformOffset;

    /// <summary>
    ///   Gets the number of triangles.
    /// </summary>
    public readonly int TriangleCount => (IndexCount > 0 ? IndexCount : VertexCount) / 3;
}
