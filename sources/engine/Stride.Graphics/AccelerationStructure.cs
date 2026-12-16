// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   A GPU structure that rays traverse to find their hits: geometry (bottom level) or instances of it (top level).
/// </summary>
public sealed partial class AccelerationStructure : GraphicsResource
{
    /// <summary>
    ///   The alignment of <see cref="AccelerationStructureBuildDescription.ScratchOffset"/>, in bytes.
    /// </summary>
    public const int ScratchAlignment = 256;

    /// <summary>
    ///   Gets the level of the structure.
    /// </summary>
    public AccelerationStructureLevel Level { get; }

    /// <summary>
    ///   Gets the memory reserved for the structure, in bytes.
    /// </summary>
    public long SizeInBytes { get; }

    /// <summary>
    ///   Gets the GPU address of the structure, which <see cref="RayTracingInstance.AccelerationStructureAddress"/> refers to.
    /// </summary>
    public ulong DeviceAddress { get; }

    /// <summary>Gets the flags of the last build or copy recorded into the structure, or null before the first.</summary>
    internal AccelerationStructureBuildFlags? BuildFlags { get; set; }

    /// <summary>Creates an empty acceleration structure, to be built with <see cref="CommandList.BuildAccelerationStructures"/>.</summary>
    /// <param name="sizeInBytes">The size, from <see cref="GraphicsDevice.GetAccelerationStructureBuildSizes"/> or a compacted size.</param>
    /// <exception cref="NotSupportedException">The device has no hardware ray tracing.</exception>
    public static AccelerationStructure New(GraphicsDevice device, AccelerationStructureLevel level, long sizeInBytes)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (level is not (AccelerationStructureLevel.Bottom or AccelerationStructureLevel.Top))
            throw new ArgumentOutOfRangeException(nameof(level), level, "Use AccelerationStructureLevel.Bottom or Top.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);
        device.CheckAccelerationStructureSupport();

        return new AccelerationStructure(device, level, sizeInBytes);
    }

    /// <summary>
    ///   Initializes a new instance of the <see cref="AccelerationStructure"/> class.
    /// </summary>
    private AccelerationStructure(GraphicsDevice device, AccelerationStructureLevel level, long sizeInBytes) : base(device)
    {
        Level = level;
        SizeInBytes = sizeInBytes;
        DeviceAddress = InitializeImpl();
    }

    /// <summary>
    ///   Creates the native structure and returns its GPU address.
    /// </summary>
    private unsafe partial ulong InitializeImpl();
}
