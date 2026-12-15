// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   Options for building an <see cref="AccelerationStructure"/>.
/// </summary>
[Flags]
public enum AccelerationStructureBuildFlags
{
    /// <summary>No option: the driver balances trace and build speed.</summary>
    None = 0,

    /// <summary>The structure can be updated (refit) later from changed inputs with the same topology.</summary>
    AllowUpdate = 1,

    /// <summary>The structure can be compacted with <see cref="AccelerationStructureCopyMode.Compact"/>.</summary>
    AllowCompaction = 2,

    /// <summary>Favor fast ray traversal over build time, for static geometry.</summary>
    PreferFastTrace = 4,

    /// <summary>Favor build time over ray traversal, for geometry rebuilt often.</summary>
    PreferFastBuild = 8,

    /// <summary>Use less memory, at the cost of build time and traversal speed.</summary>
    MinimizeMemory = 16,
}
