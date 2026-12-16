// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.CompilerServices;

namespace Stride.Graphics;

/// <summary>
///   Checks the descriptions of acceleration structure builds against the rules shared by every backend.
/// </summary>
internal static class AccelerationStructureValidation
{
    /// <summary>
    ///   Checks the inputs of a build; <paramref name="checkBuffers"/> is false for a size query, where buffers can be null.
    /// </summary>
    public static void CheckInputs(in AccelerationStructureInputs inputs, bool checkBuffers, GraphicsDevice device = null)
    {
        if (inputs.Level is not (AccelerationStructureLevel.Bottom or AccelerationStructureLevel.Top))
            throw new ArgumentOutOfRangeException("inputs.Level", inputs.Level, "Use AccelerationStructureLevel.Bottom or Top.");

        const AccelerationStructureBuildFlags preferBoth = AccelerationStructureBuildFlags.PreferFastTrace | AccelerationStructureBuildFlags.PreferFastBuild;
        if ((inputs.Flags & preferBoth) == preferBoth)
            throw new ArgumentException($"Use {nameof(AccelerationStructureBuildFlags.PreferFastTrace)} or {nameof(AccelerationStructureBuildFlags.PreferFastBuild)}, not both.", "inputs.Flags");

        if (inputs.Level == AccelerationStructureLevel.Top)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(inputs.InstanceCount, "inputs.InstanceCount");
            if (checkBuffers && (inputs.InstanceCount > 0 || inputs.InstanceBuffer is not null))
            {
                CheckInputBuffer(inputs.InstanceBuffer, device, "inputs.InstanceBuffer");
                CheckOffset(inputs.InstanceOffset, 16, "inputs.InstanceOffset");
                CheckRange(inputs.InstanceBuffer, inputs.InstanceOffset, (long)inputs.InstanceCount * Unsafe.SizeOf<RayTracingInstance>(), "inputs.InstanceOffset");
            }
            return;
        }

        if (inputs.Geometries is not { Length: > 0 } geometries)
            throw new ArgumentException("A bottom-level acceleration structure needs at least one geometry.", "inputs.Geometries");

        foreach (ref readonly var geometry in geometries.AsSpan())
        {
            if (geometry.Type != geometries[0].Type)
                throw new ArgumentException("The geometries of a bottom-level structure must be all triangles or all boxes.", "inputs.Geometries");
            if (geometry.Type == RayTracingGeometryType.Triangles)
                CheckTriangles(in geometry.Triangles, checkBuffers, device);
            else if (geometry.Type == RayTracingGeometryType.Aabbs)
                CheckAabbs(in geometry.Aabbs, checkBuffers, device);
            else
                throw new ArgumentOutOfRangeException("inputs.Geometries", geometry.Type, "Use RayTracingGeometryType.Triangles or Aabbs.");
        }
    }

    /// <summary>Checks builds recorded together: each one, and that they share no destination and no scratch memory.</summary>
    public static void CheckBuilds(GraphicsDevice device, ReadOnlySpan<AccelerationStructureBuildDescription> builds)
    {
        Span<long> scratchSizes = builds.Length <= 64 ? stackalloc long[builds.Length] : new long[builds.Length];
        for (int i = 0; i < builds.Length; i++)
            scratchSizes[i] = CheckBuild(device, in builds[i]);

        for (int i = 0; i < builds.Length; i++)
        {
            ref readonly var build = ref builds[i];
            for (int j = i + 1; j < builds.Length; j++)
            {
                ref readonly var other = ref builds[j];
                if (build.Destination == other.Destination || build.Destination == other.UpdateSource || other.Destination == build.UpdateSource)
                    throw new ArgumentException($"Builds {i} and {j} write the same structure, or one reads what the other writes: record them in separate calls.", nameof(builds));
                if (build.ScratchBuffer == other.ScratchBuffer
                    && build.ScratchOffset < other.ScratchOffset + scratchSizes[j] && other.ScratchOffset < build.ScratchOffset + scratchSizes[i])
                    throw new ArgumentException($"Builds {i} and {j} use overlapping scratch memory, which they would overwrite as they run in parallel.", nameof(builds));
            }
        }
    }

    /// <summary>Checks a build: its inputs, its destination and update source, and its scratch memory, whose size it returns.</summary>
    public static long CheckBuild(GraphicsDevice device, in AccelerationStructureBuildDescription build)
    {
        CheckInputs(in build.Inputs, checkBuffers: true, device);

        CheckStructure(build.Destination, device, "build.Destination");
        if (build.Destination.Level != build.Inputs.Level)
            throw new ArgumentException($"The destination is a {build.Destination.Level}-level structure, the inputs are {build.Inputs.Level}-level.", "build.Destination");

        var sizes = device.GetAccelerationStructureBuildSizes(in build.Inputs);
        if (build.Destination.SizeInBytes < sizes.AccelerationStructureSize)
            throw new ArgumentException($"The destination has {build.Destination.SizeInBytes} bytes; these inputs need {sizes.AccelerationStructureSize}.", "build.Destination");
        long scratchSize;
        if (build.UpdateSource is { } source)
        {
            CheckStructure(source, device, "build.UpdateSource");
            if (!build.Inputs.Flags.HasFlag(AccelerationStructureBuildFlags.AllowUpdate) || source.BuildFlags is not { } sourceFlags || !sourceFlags.HasFlag(AccelerationStructureBuildFlags.AllowUpdate))
                throw new ArgumentException($"An update needs a source built with {nameof(AccelerationStructureBuildFlags.AllowUpdate)}, and the same flag in its inputs.", "build.UpdateSource");
            if (source.Level != build.Inputs.Level)
                throw new ArgumentException($"The update source is a {source.Level}-level structure, the inputs are {build.Inputs.Level}-level.", "build.UpdateSource");
            scratchSize = sizes.UpdateScratchSize;
        }
        else
        {
            scratchSize = sizes.BuildScratchSize;
        }

        CheckResource(build.ScratchBuffer, device, "build.ScratchBuffer");
        if (!build.ScratchBuffer.ViewFlags.HasFlag(BufferFlags.UnorderedAccess) || build.ScratchBuffer.Usage != GraphicsResourceUsage.Default)
            throw new ArgumentException($"The scratch Buffer must be a Default Buffer with {nameof(BufferFlags.UnorderedAccess)}.", "build.ScratchBuffer");
        if (build.ScratchOffset < 0 || build.ScratchOffset % AccelerationStructure.ScratchAlignment != 0)
            throw new ArgumentException($"The scratch offset must be a multiple of {AccelerationStructure.ScratchAlignment} (it is {build.ScratchOffset}).", "build.ScratchOffset");
        if (build.ScratchOffset > build.ScratchBuffer.SizeInBytes || scratchSize > build.ScratchBuffer.SizeInBytes - build.ScratchOffset)
            throw new ArgumentOutOfRangeException("build.ScratchOffset", build.ScratchOffset, $"The build needs {scratchSize} scratch bytes at offset {build.ScratchOffset}, which exceeds the {build.ScratchBuffer.SizeInBytes}-byte Buffer.");
        return scratchSize;
    }

    internal static void CheckStructure(AccelerationStructure structure, GraphicsDevice device, string name)
        => CheckResource(structure, device, name);

    internal static void CheckResource(GraphicsResourceBase resource, GraphicsDevice device, string name)
    {
        ArgumentNullException.ThrowIfNull(resource, name);
        ObjectDisposedException.ThrowIf(resource.LifetimeState == GraphicsResourceLifetimeState.Destroyed, resource);
        if (device is not null && resource.GraphicsDevice != device)
            throw new ArgumentException($"'{resource.Name}' belongs to another graphics device.", name);
    }

    private static void CheckTriangles(in RayTracingTriangles triangles, bool checkBuffers, GraphicsDevice device)
    {
        var (componentSize, elementSize) = triangles.VertexFormat switch
        {
            PixelFormat.R32G32B32_Float => (4, 12),
            PixelFormat.R32G32_Float => (4, 8),
            PixelFormat.R16G16B16A16_Float or PixelFormat.R16G16B16A16_SNorm => (2, 8),
            PixelFormat.R16G16_Float or PixelFormat.R16G16_SNorm => (2, 4),
            _ => throw new ArgumentException($"{triangles.VertexFormat} can't be a ray tracing vertex format: use R32G32B32_Float, R32G32_Float, or a 16-bit float or SNorm format.", "triangles.VertexFormat"),
        };
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(triangles.VertexCount, "triangles.VertexCount");
        if (triangles.VertexStride <= 0 || triangles.VertexStride % componentSize != 0)
            throw new ArgumentException($"The vertex stride must be a positive multiple of {componentSize} for {triangles.VertexFormat} (it is {triangles.VertexStride}).", "triangles.VertexStride");

        ArgumentOutOfRangeException.ThrowIfNegative(triangles.IndexCount, "triangles.IndexCount");
        var hasIndices = triangles.IndexCount > 0;
        if (hasIndices && triangles.IndexFormat is not (IndexElementSize.Int16 or IndexElementSize.Int32))
            throw new ArgumentException($"Invalid index format {triangles.IndexFormat}: use Int16 or Int32.", "triangles.IndexFormat");

        var primitiveVertexCount = hasIndices ? triangles.IndexCount : triangles.VertexCount;
        if (primitiveVertexCount % 3 != 0)
            throw new ArgumentException($"Triangles need a multiple of 3 {(hasIndices ? "indices" : "vertices")} (there are {primitiveVertexCount}).", "triangles");

        if (!checkBuffers)
            return;

        CheckInputBuffer(triangles.VertexBuffer, device, "triangles.VertexBuffer");
        CheckOffset(triangles.VertexOffset, componentSize, "triangles.VertexOffset");
        var vertexBytes = (long)(triangles.VertexCount - 1) * triangles.VertexStride + elementSize;
        CheckRange(triangles.VertexBuffer, triangles.VertexOffset, vertexBytes, "triangles.VertexOffset");

        if (hasIndices)
        {
            CheckInputBuffer(triangles.IndexBuffer, device, "triangles.IndexBuffer");
            CheckOffset(triangles.IndexOffset, (int)triangles.IndexFormat, "triangles.IndexOffset");
            CheckRange(triangles.IndexBuffer, triangles.IndexOffset, (long)triangles.IndexCount * (int)triangles.IndexFormat, "triangles.IndexOffset");
        }
        if (triangles.TransformBuffer is not null)
        {
            CheckInputBuffer(triangles.TransformBuffer, device, "triangles.TransformBuffer");
            CheckOffset(triangles.TransformOffset, 16, "triangles.TransformOffset");
            CheckRange(triangles.TransformBuffer, triangles.TransformOffset, 12 * sizeof(float), "triangles.TransformOffset");
        }
    }

    private static void CheckAabbs(in RayTracingAabbs aabbs, bool checkBuffers, GraphicsDevice device)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(aabbs.Count, "aabbs.Count");
        if (aabbs.Stride < 24 || aabbs.Stride % 8 != 0)
            throw new ArgumentException($"The box stride must be a multiple of 8, at least 24 (it is {aabbs.Stride}).", "aabbs.Stride");

        if (checkBuffers && (aabbs.Count > 0 || aabbs.Buffer is not null))
        {
            CheckInputBuffer(aabbs.Buffer, device, "aabbs.Buffer");
            CheckOffset(aabbs.Offset, 8, "aabbs.Offset");
            if (aabbs.Count > 0)
                CheckRange(aabbs.Buffer, aabbs.Offset, (long)(aabbs.Count - 1) * aabbs.Stride + 24, "aabbs.Offset");
        }
    }

    private static void CheckInputBuffer(Buffer buffer, GraphicsDevice device, string name)
    {
        CheckResource(buffer, device, name);
        if ((buffer.ViewFlags & (BufferFlags.AccelerationStructureInput | BufferFlags.VertexBuffer | BufferFlags.IndexBuffer)) == 0
            || buffer.Usage is GraphicsResourceUsage.Dynamic or GraphicsResourceUsage.Staging)
            throw new ArgumentException($"A build reads only non-Dynamic vertex or index Buffers and Buffers with {nameof(BufferFlags.AccelerationStructureInput)}.", name);
    }

    private static void CheckOffset(int offset, int alignment, string name)
    {
        if (offset < 0 || offset % alignment != 0)
            throw new ArgumentException($"The offset must be a multiple of {alignment} (it is {offset}).", name);
    }

    private static void CheckRange(Buffer buffer, int offset, long byteLength, string name)
    {
        if ((long)offset + byteLength > buffer.SizeInBytes)
            throw new ArgumentOutOfRangeException(name, offset, $"The input needs {byteLength} bytes at offset {offset}, which exceeds the {buffer.SizeInBytes}-byte Buffer.");
    }
}
