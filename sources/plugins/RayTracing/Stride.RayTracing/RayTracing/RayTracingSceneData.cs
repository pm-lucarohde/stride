// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;

namespace Stride.Rendering.RayTracing;

/// <summary>Where the vertices and indices of a geometry are, as bindless buffer indices, byte offsets and strides.</summary>
/// <remarks>Each vertex stream has its own buffer, so non-interleaved and deformed vertices fit; a missing stream has buffer None.</remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct RayTracingGeometryData
{
    public const uint None = uint.MaxValue;

    public uint PositionBuffer, PositionBase, PositionStride;
    public uint NormalBuffer, NormalBase, NormalStride;
    public uint TexcoordBuffer, TexcoordBase, TexcoordStride;
    // A non-indexed geometry has IndexSize 0 and reads vertices 3 × primitive + 0, 1, 2
    public uint IndexBuffer, IndexBase, IndexSize;
}

/// <summary>The surface a hit shades with: a base color and an emission, each times an optional texture.</summary>
/// <remarks>Its size is three float4, so the shader reads it with three structured loads.</remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct RayTracingMaterialData
{
    public Color4 BaseColor;
    public Vector3 Emissive;
    public uint AlbedoTexture;
    public uint EmissiveTexture;
    // > 0 enables alpha-test hit rejection against Albedo.a
    public float AlphaCutoff;
    private readonly uint padding1, padding2;
}

/// <summary>The geometry, material and emissive sampling PDF of a top-level instance, found by its instance ID.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RayTracingInstanceData
{
    public uint Geometry;
    public uint Material;
    // Bit-cast float P(instance) / triangleCount for emissive NEE MIS, or 0 when not in the emissive table
    public uint EmissiveProbOverTris;
    private readonly uint padding;
}
