// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;

namespace Stride.Graphics;

/// <summary>
///   An instance of a bottom-level <see cref="AccelerationStructure"/> in a top-level one, as the GPU reads it (64 bytes).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 64)]
public struct RayTracingInstance
{
    /// <summary>The first row of the 3×4 object-to-world transform (column vectors: translation in W).</summary>
    [FieldOffset(0)] public Vector4 TransformRow0;

    /// <summary>The second row of the 3×4 object-to-world transform.</summary>
    [FieldOffset(16)] public Vector4 TransformRow1;

    /// <summary>The third row of the 3×4 object-to-world transform.</summary>
    [FieldOffset(32)] public Vector4 TransformRow2;

    [FieldOffset(48)] private uint instanceIdAndMask;
    [FieldOffset(52)] private uint hitGroupOffsetAndFlags;

    /// <summary>The <see cref="AccelerationStructure.DeviceAddress"/> of the bottom-level structure.</summary>
    [FieldOffset(56)] public ulong AccelerationStructureAddress;

    /// <summary>
    ///   Creates an instance of a bottom-level structure placed with a world matrix.
    /// </summary>
    public RayTracingInstance(in Matrix world, AccelerationStructure bottomLevel, uint instanceId = 0, byte mask = 0xFF)
    {
        ArgumentNullException.ThrowIfNull(bottomLevel);
        ObjectDisposedException.ThrowIf(bottomLevel.LifetimeState == GraphicsResourceLifetimeState.Destroyed, bottomLevel);
        if (bottomLevel.Level != AccelerationStructureLevel.Bottom)
            throw new ArgumentException("A ray tracing instance requires a bottom-level acceleration structure.", nameof(bottomLevel));

        this = default;
        SetTransform(world);
        AccelerationStructureAddress = bottomLevel.DeviceAddress;
        InstanceId = instanceId;
        Mask = mask;
    }

    /// <summary>
    ///   Sets the transform from a Stride world matrix (row vectors, translation in the fourth row).
    /// </summary>
    public void SetTransform(in Matrix world)
    {
        TransformRow0 = new Vector4(world.M11, world.M21, world.M31, world.M41);
        TransformRow1 = new Vector4(world.M12, world.M22, world.M32, world.M42);
        TransformRow2 = new Vector4(world.M13, world.M23, world.M33, world.M43);
    }

    /// <summary>The value shaders read as the instance ID; 24 bits.</summary>
    public uint InstanceId
    {
        readonly get => instanceIdAndMask & 0xFFFFFF;
        set => instanceIdAndMask = (instanceIdAndMask & 0xFF000000) | (value & 0xFFFFFF);
    }

    /// <summary>The visibility mask: a ray hits the instance only when this ANDed with the ray's mask is not 0.</summary>
    public byte Mask
    {
        readonly get => (byte) (instanceIdAndMask >> 24);
        set => instanceIdAndMask = (instanceIdAndMask & 0xFFFFFF) | ((uint) value << 24);
    }

    /// <summary>The offset of the instance's hit groups in a shader binding table; 24 bits.</summary>
    public uint HitGroupOffset
    {
        readonly get => hitGroupOffsetAndFlags & 0xFFFFFF;
        set => hitGroupOffsetAndFlags = (hitGroupOffsetAndFlags & 0xFF000000) | (value & 0xFFFFFF);
    }

    /// <summary>The options of the instance.</summary>
    public RayTracingInstanceFlags Flags
    {
        readonly get => (RayTracingInstanceFlags) (hitGroupOffsetAndFlags >> 24);
        set => hitGroupOffsetAndFlags = (hitGroupOffsetAndFlags & 0xFFFFFF) | ((uint) value << 24);
    }
}
