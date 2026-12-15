// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   Checks the descriptions of acceleration structure builds against the rules shared by every backend.
/// </summary>
internal static class AccelerationStructureValidation
{
    /// <summary>
    ///   Checks the inputs of a build; <paramref name="checkBuffers"/> is false for a size query, where buffers can be null.
    /// </summary>
    public static void CheckInputs(in AccelerationStructureInputs inputs, bool checkBuffers)
    {
        if (inputs.Level == AccelerationStructureLevel.Top)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(inputs.InstanceCount, "inputs.InstanceCount");
            if (checkBuffers)
            {
                CheckInputBuffer(inputs.InstanceBuffer, "inputs.InstanceBuffer");
                CheckOffset(inputs.InstanceOffset, 16, "inputs.InstanceOffset");
            }
            return;
        }

        if (inputs.Geometries is not { Length: > 0 } geometries)
            throw new ArgumentException("A bottom-level acceleration structure needs at least one geometry.", "inputs.Geometries");

        foreach (ref readonly var geometry in geometries.AsSpan())
        {
            if (geometry.Type == RayTracingGeometryType.Triangles)
                CheckTriangles(in geometry.Triangles, checkBuffers);
            else
                CheckAabbs(in geometry.Aabbs, checkBuffers);
        }
    }

    /// <summary>
    ///   Checks a build: its inputs, its destination and update source, and its scratch memory.
    /// </summary>
    public static void CheckBuild(in AccelerationStructureBuildDescription build)
    {
        CheckInputs(in build.Inputs, checkBuffers: true);

        ArgumentNullException.ThrowIfNull(build.Destination, "build.Destination");
        if (build.Destination.Level != build.Inputs.Level)
            throw new ArgumentException($"The destination is a {build.Destination.Level}-level structure, the inputs are {build.Inputs.Level}-level.", "build.Destination");

        if (build.UpdateSource is { } source)
        {
            if (!build.Inputs.Flags.HasFlag(AccelerationStructureBuildFlags.AllowUpdate))
                throw new ArgumentException($"An update needs inputs with {nameof(AccelerationStructureBuildFlags.AllowUpdate)}, as in the build of the source.", "build.UpdateSource");
            if (source.Level != build.Inputs.Level)
                throw new ArgumentException($"The update source is a {source.Level}-level structure, the inputs are {build.Inputs.Level}-level.", "build.UpdateSource");
        }

        ArgumentNullException.ThrowIfNull(build.ScratchBuffer, "build.ScratchBuffer");
        if (!build.ScratchBuffer.ViewFlags.HasFlag(BufferFlags.UnorderedAccess) || build.ScratchBuffer.Usage != GraphicsResourceUsage.Default)
            throw new ArgumentException($"The scratch Buffer must be a Default Buffer with {nameof(BufferFlags.UnorderedAccess)}.", "build.ScratchBuffer");
        if (build.ScratchOffset < 0 || build.ScratchOffset % AccelerationStructure.ScratchAlignment != 0)
            throw new ArgumentException($"The scratch offset must be a multiple of {AccelerationStructure.ScratchAlignment} (it is {build.ScratchOffset}).", "build.ScratchOffset");
    }

    private static void CheckTriangles(in RayTracingTriangles triangles, bool checkBuffers)
    {
        var componentSize = triangles.VertexFormat switch
        {
            PixelFormat.R32G32B32_Float or PixelFormat.R32G32_Float => 4,
            PixelFormat.R16G16B16A16_Float or PixelFormat.R16G16_Float or PixelFormat.R16G16B16A16_SNorm or PixelFormat.R16G16_SNorm => 2,
            _ => throw new ArgumentException($"{triangles.VertexFormat} can't be a ray tracing vertex format: use R32G32B32_Float, R32G32_Float, or a 16-bit float or SNorm format.", "triangles.VertexFormat"),
        };
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(triangles.VertexCount, "triangles.VertexCount");
        if (triangles.VertexStride <= 0 || triangles.VertexStride % componentSize != 0)
            throw new ArgumentException($"The vertex stride must be a positive multiple of {componentSize} for {triangles.VertexFormat} (it is {triangles.VertexStride}).", "triangles.VertexStride");

        ArgumentOutOfRangeException.ThrowIfNegative(triangles.IndexCount, "triangles.IndexCount");
        var hasIndices = triangles.IndexCount > 0;
        var primitiveVertexCount = hasIndices ? triangles.IndexCount : triangles.VertexCount;
        if (primitiveVertexCount % 3 != 0)
            throw new ArgumentException($"Triangles need a multiple of 3 {(hasIndices ? "indices" : "vertices")} (there are {primitiveVertexCount}).", "triangles");

        if (!checkBuffers)
            return;

        CheckInputBuffer(triangles.VertexBuffer, "triangles.VertexBuffer");
        CheckOffset(triangles.VertexOffset, componentSize, "triangles.VertexOffset");
        if (hasIndices)
        {
            CheckInputBuffer(triangles.IndexBuffer, "triangles.IndexBuffer");
            CheckOffset(triangles.IndexOffset, (int) triangles.IndexFormat, "triangles.IndexOffset");
        }
        if (triangles.TransformBuffer is not null)
        {
            CheckInputBuffer(triangles.TransformBuffer, "triangles.TransformBuffer");
            CheckOffset(triangles.TransformOffset, 16, "triangles.TransformOffset");
        }
    }

    private static void CheckAabbs(in RayTracingAabbs aabbs, bool checkBuffers)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(aabbs.Count, "aabbs.Count");
        if (aabbs.Stride < 24 || aabbs.Stride % 8 != 0)
            throw new ArgumentException($"The box stride must be a multiple of 8, at least 24 (it is {aabbs.Stride}).", "aabbs.Stride");

        if (checkBuffers)
        {
            CheckInputBuffer(aabbs.Buffer, "aabbs.Buffer");
            CheckOffset(aabbs.Offset, 8, "aabbs.Offset");
        }
    }

    private static void CheckInputBuffer(Buffer buffer, string name)
    {
        ArgumentNullException.ThrowIfNull(buffer, name);
        if ((buffer.ViewFlags & (BufferFlags.AccelerationStructureInput | BufferFlags.VertexBuffer | BufferFlags.IndexBuffer)) == 0
            || buffer.Usage is GraphicsResourceUsage.Dynamic or GraphicsResourceUsage.Staging)
            throw new ArgumentException($"A build reads only non-Dynamic vertex or index Buffers and Buffers with {nameof(BufferFlags.AccelerationStructureInput)}.", name);
    }

    private static void CheckOffset(int offset, int alignment, string name)
    {
        if (offset < 0 || offset % alignment != 0)
            throw new ArgumentException($"The offset must be a multiple of {alignment} (it is {offset}).", name);
    }
}
