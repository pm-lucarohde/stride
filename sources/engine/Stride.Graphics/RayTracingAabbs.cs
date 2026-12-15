// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   Axis-aligned bounding boxes (six floats: minimum then maximum corner) for a bottom-level <see cref="AccelerationStructure"/>.
/// </summary>
public struct RayTracingAabbs
{
    /// <summary>The buffer holding the boxes, created with <see cref="BufferFlags.AccelerationStructureInput"/>.</summary>
    public Buffer Buffer;

    /// <summary>The offset of the first box in <see cref="Buffer"/>, in bytes; a multiple of 8.</summary>
    public int Offset;

    /// <summary>The number of boxes.</summary>
    public int Count;

    /// <summary>The distance between two boxes, in bytes; a multiple of 8, at least 24.</summary>
    public int Stride;
}
