// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   What an <see cref="AccelerationStructure"/> is built from: geometries for the bottom level, instances for the top level.
/// </summary>
public struct AccelerationStructureInputs
{
    /// <summary>The level of the structure to build.</summary>
    public AccelerationStructureLevel Level;

    /// <summary>The build options.</summary>
    public AccelerationStructureBuildFlags Flags;

    /// <summary>The geometries of a bottom-level structure.</summary>
    public RayTracingGeometryDescription[] Geometries;

    /// <summary>The buffer of <see cref="RayTracingInstance"/> of a top-level structure, created with <see cref="BufferFlags.AccelerationStructureInput"/>.</summary>
    public Buffer InstanceBuffer;

    /// <summary>The offset of the first instance in <see cref="InstanceBuffer"/>, in bytes; a multiple of 16.</summary>
    public int InstanceOffset;

    /// <summary>The number of instances of a top-level structure.</summary>
    public int InstanceCount;

    /// <summary>
    ///   Describes the inputs of a bottom-level structure.
    /// </summary>
    public static AccelerationStructureInputs BottomLevel(AccelerationStructureBuildFlags flags, params RayTracingGeometryDescription[] geometries)
        => new() { Level = AccelerationStructureLevel.Bottom, Flags = flags, Geometries = geometries };

    /// <summary>
    ///   Describes the inputs of a top-level structure.
    /// </summary>
    public static AccelerationStructureInputs TopLevel(AccelerationStructureBuildFlags flags, Buffer instanceBuffer, int instanceCount, int instanceOffset = 0)
        => new() { Level = AccelerationStructureLevel.Top, Flags = flags, InstanceBuffer = instanceBuffer, InstanceCount = instanceCount, InstanceOffset = instanceOffset };
}
