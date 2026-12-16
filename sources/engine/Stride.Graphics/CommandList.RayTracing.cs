// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

public partial class CommandList
{
    /// <summary>
    ///   Builds or updates an acceleration structure; see <see cref="BuildAccelerationStructures"/>.
    /// </summary>
    public void BuildAccelerationStructure(in AccelerationStructureBuildDescription build)
    {
        BuildAccelerationStructures(new ReadOnlySpan<AccelerationStructureBuildDescription>(in build));
    }

    /// <summary>Builds or updates acceleration structures in parallel, each with its own scratch memory, after earlier builds and copies.</summary>
    /// <remarks>Shader writes of the inputs and traces of the results need a <see cref="GlobalBarrier"/> before and after.</remarks>
    /// <exception cref="NotSupportedException">The device has no hardware ray tracing.</exception>
    public void BuildAccelerationStructures(ReadOnlySpan<AccelerationStructureBuildDescription> builds)
    {
        GraphicsDevice.CheckAccelerationStructureSupport();
        AccelerationStructureValidation.CheckBuilds(GraphicsDevice, builds);

        if (builds.Length > 0)
            BuildAccelerationStructuresImpl(builds);
        foreach (ref readonly var build in builds)
            build.Destination.BuildFlags = build.Inputs.Flags;
    }

    /// <summary>Copies an acceleration structure, after earlier builds and copies, into one as large as the source or its compacted size.</summary>
    /// <remarks>The compacted size comes from <see cref="WriteAccelerationStructureCompactedSizes"/>; compaction also changes the address.</remarks>
    /// <exception cref="NotSupportedException">The device has no hardware ray tracing.</exception>
    public void CopyAccelerationStructure(AccelerationStructure destination, AccelerationStructure source, AccelerationStructureCopyMode mode)
    {
        GraphicsDevice.CheckAccelerationStructureSupport();
        AccelerationStructureValidation.CheckStructure(destination, GraphicsDevice, nameof(destination));
        AccelerationStructureValidation.CheckStructure(source, GraphicsDevice, nameof(source));
        if (destination == source)
            throw new ArgumentException("The destination and source cannot be the same acceleration structure.", nameof(destination));
        if (destination.Level != source.Level)
            throw new ArgumentException($"The destination is a {destination.Level}-level structure, the source is {source.Level}-level.", nameof(destination));
        if (source.BuildFlags is not { } sourceFlags)
            throw new ArgumentException("The source was never built.", nameof(source));
        if (mode == AccelerationStructureCopyMode.Clone && destination.SizeInBytes < source.SizeInBytes)
            throw new ArgumentException($"A clone needs a destination as large as the source ({source.SizeInBytes} bytes; it has {destination.SizeInBytes}).", nameof(destination));
        else if (mode == AccelerationStructureCopyMode.Compact && !sourceFlags.HasFlag(AccelerationStructureBuildFlags.AllowCompaction))
            throw new ArgumentException($"Compaction needs a source built with {nameof(AccelerationStructureBuildFlags.AllowCompaction)}.", nameof(source));
        else if (mode is not (AccelerationStructureCopyMode.Clone or AccelerationStructureCopyMode.Compact))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Use AccelerationStructureCopyMode.Clone or Compact.");

        CopyAccelerationStructureImpl(destination, source, mode);
        destination.BuildFlags = sourceFlags;
    }

    /// <summary>Writes the compacted size of each structure, as a 64-bit value, to a Buffer, after earlier builds and copies.</summary>
    /// <remarks>The structures need <see cref="AccelerationStructureBuildFlags.AllowCompaction"/>; read a Staging Buffer back after the frame.</remarks>
    /// <exception cref="NotSupportedException">The device has no hardware ray tracing.</exception>
    public void WriteAccelerationStructureCompactedSizes(ReadOnlySpan<AccelerationStructure> structures, Buffer destination, int destinationOffset = 0)
    {
        GraphicsDevice.CheckAccelerationStructureSupport();
        AccelerationStructureValidation.CheckResource(destination, GraphicsDevice, nameof(destination));
        if (destination.Usage is GraphicsResourceUsage.Dynamic or GraphicsResourceUsage.Immutable)
            throw new ArgumentException($"The destination can't be a {destination.Usage} Buffer.", nameof(destination));
        var byteLength = (long)structures.Length * sizeof(ulong);
        if (destinationOffset < 0 || destinationOffset % sizeof(ulong) != 0 || (long)destinationOffset + byteLength > destination.SizeInBytes)
            throw new ArgumentOutOfRangeException(nameof(destinationOffset), $"The sizes need {byteLength} bytes at an offset that is a multiple of 8, inside the {destination.SizeInBytes}-byte Buffer.");
        foreach (var structure in structures)
        {
            AccelerationStructureValidation.CheckStructure(structure, GraphicsDevice, nameof(structures));
            if (structure.BuildFlags is not { } flags || !flags.HasFlag(AccelerationStructureBuildFlags.AllowCompaction))
                throw new ArgumentException($"'{structure.Name}' was not built with {nameof(AccelerationStructureBuildFlags.AllowCompaction)}.", nameof(structures));
        }

        if (structures.Length > 0)
            WriteAccelerationStructureCompactedSizesImpl(structures, destination, destinationOffset);
    }

    /// <summary>Makes the accesses of the stages before visible to the accesses of the stages after, for all resources.</summary>
    /// <remarks>Ray tracing needs it where resources have no layout to transition: around acceleration structure builds.</remarks>
    public void GlobalBarrier(BarrierSync syncBefore, BarrierAccess accessBefore, BarrierSync syncAfter, BarrierAccess accessAfter)
    {
        GlobalBarrierImpl(syncBefore, accessBefore, syncAfter, accessAfter);
    }

    /// <summary>Binds a ray tracing pipeline for subsequent <see cref="DispatchRays(ShaderBindingTable, int, int, int)"/> calls.</summary>
    /// <exception cref="NotSupportedException">The device has no ray tracing pipeline support.</exception>
    public void SetRayTracingPipelineState(RayTracingPipelineState pipelineState)
    {
        GraphicsDevice.CheckRayTracingPipelineSupport();
        AccelerationStructureValidation.CheckResource(pipelineState, GraphicsDevice, nameof(pipelineState));
        SetRayTracingPipelineStateImpl(pipelineState);
    }

    /// <summary>Launches a grid of ray generation shader threads using the bound ray tracing pipeline and <paramref name="shaderBindingTable"/>.</summary>
    /// <exception cref="NotSupportedException">The device has no ray tracing pipeline support.</exception>
    public void DispatchRays(ShaderBindingTable shaderBindingTable, int width, int height = 1, int depth = 1)
    {
        GraphicsDevice.CheckRayTracingPipelineSupport();
        AccelerationStructureValidation.CheckResource(shaderBindingTable, GraphicsDevice, nameof(shaderBindingTable));
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        ArgumentOutOfRangeException.ThrowIfNegative(depth);
        if (width == 0 || height == 0 || depth == 0)
            return;

        DispatchRaysImpl(shaderBindingTable, width, height, depth);
    }

    /// <summary>Launches ray generation threads whose (width, height, depth) uint3 dimensions are read from <paramref name="indirectArgumentsBuffer"/>.</summary>
    /// <exception cref="NotSupportedException">The device has no ray tracing pipeline or indirect dispatch support.</exception>
    public void DispatchRays(ShaderBindingTable shaderBindingTable, Buffer indirectArgumentsBuffer, int offsetInBytes = 0)
    {
        GraphicsDevice.CheckRayTracingPipelineSupport();
        AccelerationStructureValidation.CheckResource(shaderBindingTable, GraphicsDevice, nameof(shaderBindingTable));
        AccelerationStructureValidation.CheckResource(indirectArgumentsBuffer, GraphicsDevice, nameof(indirectArgumentsBuffer));
        if ((indirectArgumentsBuffer.ViewFlags & BufferFlags.ArgumentBuffer) == 0)
            throw new ArgumentException("The indirect arguments buffer must be created with BufferFlags.ArgumentBuffer.", nameof(indirectArgumentsBuffer));
        if (indirectArgumentsBuffer.Usage is GraphicsResourceUsage.Dynamic or GraphicsResourceUsage.Staging)
            throw new ArgumentException("The indirect arguments buffer cannot be Dynamic or Staging.", nameof(indirectArgumentsBuffer));
        if (offsetInBytes < 0 || offsetInBytes % sizeof(uint) != 0 || (long)offsetInBytes + 3 * sizeof(uint) > indirectArgumentsBuffer.SizeInBytes)
            throw new ArgumentOutOfRangeException(nameof(offsetInBytes), $"Indirect DispatchRays needs 12 bytes at a 4-byte aligned offset inside the {indirectArgumentsBuffer.SizeInBytes}-byte buffer.");

        DispatchRaysIndirectImpl(shaderBindingTable, indirectArgumentsBuffer, offsetInBytes);
    }

    private unsafe partial void BuildAccelerationStructuresImpl(ReadOnlySpan<AccelerationStructureBuildDescription> builds);

    private unsafe partial void CopyAccelerationStructureImpl(AccelerationStructure destination, AccelerationStructure source, AccelerationStructureCopyMode mode);

    private unsafe partial void WriteAccelerationStructureCompactedSizesImpl(ReadOnlySpan<AccelerationStructure> structures, Buffer destination, int destinationOffset);

    private unsafe partial void GlobalBarrierImpl(BarrierSync syncBefore, BarrierAccess accessBefore, BarrierSync syncAfter, BarrierAccess accessAfter);

    private partial void SetRayTracingPipelineStateImpl(RayTracingPipelineState pipelineState);

    private unsafe partial void DispatchRaysImpl(ShaderBindingTable shaderBindingTable, int width, int height, int depth);

    private unsafe partial void DispatchRaysIndirectImpl(ShaderBindingTable shaderBindingTable, Buffer indirectArgumentsBuffer, int offsetInBytes);
}
