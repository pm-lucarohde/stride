// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   How <see cref="CommandList.CopyAccelerationStructure"/> copies an acceleration structure.
/// </summary>
public enum AccelerationStructureCopyMode
{
    /// <summary>An exact copy; the destination is as large as the source.</summary>
    Clone,

    /// <summary>A compacted copy of a structure built with <see cref="AccelerationStructureBuildFlags.AllowCompaction"/>.</summary>
    Compact,
}
