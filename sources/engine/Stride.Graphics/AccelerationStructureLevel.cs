// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   The level of an <see cref="AccelerationStructure"/> in the two-level hierarchy that rays traverse.
/// </summary>
public enum AccelerationStructureLevel
{
    /// <summary>Holds geometry: triangles or axis-aligned bounding boxes.</summary>
    Bottom,

    /// <summary>Holds instances of bottom-level acceleration structures, each with a transform.</summary>
    Top,
}
