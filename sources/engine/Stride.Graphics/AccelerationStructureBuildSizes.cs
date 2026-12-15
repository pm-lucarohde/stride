// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   The memory an <see cref="AccelerationStructure"/> build needs, from <see cref="GraphicsDevice.GetAccelerationStructureBuildSizes"/>.
/// </summary>
public readonly record struct AccelerationStructureBuildSizes
{
    /// <summary>The size of the structure, in bytes.</summary>
    public long AccelerationStructureSize { get; init; }

    /// <summary>The scratch memory of a full build, in bytes.</summary>
    public long BuildScratchSize { get; init; }

    /// <summary>The scratch memory of an update, in bytes; 0 without <see cref="AccelerationStructureBuildFlags.AllowUpdate"/>.</summary>
    public long UpdateScratchSize { get; init; }
}
