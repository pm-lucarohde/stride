// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   One build or update of an <see cref="AccelerationStructure"/>, recorded by <see cref="CommandList.BuildAccelerationStructures"/>.
/// </summary>
public struct AccelerationStructureBuildDescription
{
    /// <summary>What the structure is built from.</summary>
    public AccelerationStructureInputs Inputs;

    /// <summary>The structure to build, at least as large as <see cref="AccelerationStructureBuildSizes.AccelerationStructureSize"/>.</summary>
    public AccelerationStructure Destination;

    /// <summary>For an update, the structure built before (it can be <see cref="Destination"/>); <see langword="null"/> for a full build.</summary>
    public AccelerationStructure UpdateSource;

    /// <summary>The scratch memory, used only during the build: a Default Buffer with <see cref="BufferFlags.UnorderedAccess"/>, such as a structured one.</summary>
    public Buffer ScratchBuffer;

    /// <summary>The offset of the scratch memory in <see cref="ScratchBuffer"/>, in bytes; a multiple of <see cref="AccelerationStructure.ScratchAlignment"/>.</summary>
    public long ScratchOffset;
}
