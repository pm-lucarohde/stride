// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>GPU memory breakdown of surfel GI buffers/textures and scene-dependent acceleration structures.</summary>
public readonly record struct SurfelGIMemoryReport(
    long ProbesBytes,
    long SurfelsBytes,
    long GridBytes,
    long RaysBytes,
    long PrepassBytes,
    long IndirectBytes,
    long AccelerationStructuresBytes,
    long ScratchAndTablesBytes)
{
    /// <summary>Gets the total fixed GI memory in bytes (excluding scene-dependent acceleration structures and scratch).</summary>
    public long TotalFixedBytes => ProbesBytes + SurfelsBytes + GridBytes + RaysBytes + PrepassBytes + IndirectBytes;
}
