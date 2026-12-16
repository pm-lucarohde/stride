// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Buffers;
using Vortice.Vulkan;

namespace Stride.Graphics
{
    public partial class CommandList
    {
        private unsafe partial void BuildAccelerationStructuresImpl(ReadOnlySpan<AccelerationStructureBuildDescription> builds)
        {
            if (currentCommandList.Builder is null)
                ThrowCommandListClosed();

            var totalGeometryCount = 0;
            foreach (ref readonly var build in builds)
                totalGeometryCount += AccelerationStructure.NativeGeometryCount(in build.Inputs);

            const int StackLimit = 16;
            VkAccelerationStructureGeometryKHR[] rentedGeometries = null;
            uint[] rentedPrimitiveCounts = null;
            VkAccelerationStructureBuildRangeInfoKHR[] rentedRanges = null;
            VkAccelerationStructureBuildGeometryInfoKHR[] rentedBuildInfos = null;
            IntPtr[] rentedRangePointers = null;

            try
            {
                Span<VkAccelerationStructureGeometryKHR> geometries = totalGeometryCount <= StackLimit
                    ? stackalloc VkAccelerationStructureGeometryKHR[totalGeometryCount]
                    : (rentedGeometries = ArrayPool<VkAccelerationStructureGeometryKHR>.Shared.Rent(totalGeometryCount)).AsSpan(0, totalGeometryCount);
                Span<uint> primitiveCounts = totalGeometryCount <= StackLimit
                    ? stackalloc uint[totalGeometryCount]
                    : (rentedPrimitiveCounts = ArrayPool<uint>.Shared.Rent(totalGeometryCount)).AsSpan(0, totalGeometryCount);
                Span<VkAccelerationStructureBuildRangeInfoKHR> ranges = totalGeometryCount <= StackLimit
                    ? stackalloc VkAccelerationStructureBuildRangeInfoKHR[totalGeometryCount]
                    : (rentedRanges = ArrayPool<VkAccelerationStructureBuildRangeInfoKHR>.Shared.Rent(totalGeometryCount)).AsSpan(0, totalGeometryCount);
                Span<VkAccelerationStructureBuildGeometryInfoKHR> buildInfos = builds.Length <= StackLimit
                    ? stackalloc VkAccelerationStructureBuildGeometryInfoKHR[builds.Length]
                    : (rentedBuildInfos = ArrayPool<VkAccelerationStructureBuildGeometryInfoKHR>.Shared.Rent(builds.Length)).AsSpan(0, builds.Length);
                Span<IntPtr> rangePointers = builds.Length <= StackLimit
                    ? stackalloc IntPtr[builds.Length]
                    : (rentedRangePointers = ArrayPool<IntPtr>.Shared.Rent(builds.Length)).AsSpan(0, builds.Length);

                var scratchAlignment = GraphicsDevice.MinAccelerationStructureScratchOffsetAlignment;
                fixed (VkAccelerationStructureGeometryKHR* geometriesPointer = geometries)
                fixed (VkAccelerationStructureBuildRangeInfoKHR* rangesPointer = ranges)
                fixed (VkAccelerationStructureBuildGeometryInfoKHR* buildInfosPointer = buildInfos)
                fixed (IntPtr* rangePointersPointer = rangePointers)
                {
                    var firstGeometry = 0;
                    for (int i = 0; i < builds.Length; i++)
                    {
                        ref readonly var build = ref builds[i];
                        var geometryCount = AccelerationStructure.NativeGeometryCount(in build.Inputs);
                        AccelerationStructure.ToNative(in build.Inputs, withAddresses: true,
                                                       geometries.Slice(firstGeometry, geometryCount), primitiveCounts.Slice(firstGeometry, geometryCount));
                        for (int j = firstGeometry; j < firstGeometry + geometryCount; j++)
                            ranges[j] = new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = primitiveCounts[j] };

                        var scratchAddress = build.ScratchBuffer.GetDeviceAddress() + (ulong) build.ScratchOffset;
                        if (scratchAlignment != 0 && scratchAddress % scratchAlignment != 0)
                            throw new InvalidOperationException($"The scratch memory of an acceleration structure build must be aligned to {scratchAlignment} bytes on this device.");

                        buildInfos[i] = new VkAccelerationStructureBuildGeometryInfoKHR
                        {
                            sType = VkStructureType.AccelerationStructureBuildGeometryInfoKHR,
                            type = AccelerationStructure.ToNative(build.Inputs.Level),
                            flags = AccelerationStructure.ToNative(build.Inputs.Flags),
                            mode = build.UpdateSource is null ? VkBuildAccelerationStructureModeKHR.Build : VkBuildAccelerationStructureModeKHR.Update,
                            srcAccelerationStructure = build.UpdateSource?.NativeAccelerationStructure ?? VkAccelerationStructureKHR.Null,
                            dstAccelerationStructure = build.Destination.NativeAccelerationStructure,
                            geometryCount = (uint) geometryCount,
                            pGeometries = geometriesPointer + firstGeometry,
                        };
                        buildInfos[i].scratchData.deviceAddress = scratchAddress;
                        rangePointers[i] = (IntPtr) (rangesPointer + firstGeometry);
                        firstGeometry += geometryCount;
                    }

                    BeginAccelerationStructureCommand();
                    GraphicsDevice.NativeDeviceApi.vkCmdBuildAccelerationStructuresKHR(NativeCommandBuffer, (uint) builds.Length, buildInfosPointer,
                                                                                       (VkAccelerationStructureBuildRangeInfoKHR**) rangePointersPointer);
                }
            }
            finally
            {
                if (rentedGeometries != null) ArrayPool<VkAccelerationStructureGeometryKHR>.Shared.Return(rentedGeometries);
                if (rentedPrimitiveCounts != null) ArrayPool<uint>.Shared.Return(rentedPrimitiveCounts);
                if (rentedRanges != null) ArrayPool<VkAccelerationStructureBuildRangeInfoKHR>.Shared.Return(rentedRanges);
                if (rentedBuildInfos != null) ArrayPool<VkAccelerationStructureBuildGeometryInfoKHR>.Shared.Return(rentedBuildInfos);
                if (rentedRangePointers != null) ArrayPool<IntPtr>.Shared.Return(rentedRangePointers);
            }
        }

        private unsafe partial void CopyAccelerationStructureImpl(AccelerationStructure destination, AccelerationStructure source, AccelerationStructureCopyMode mode)
        {
            if (currentCommandList.Builder is null)
                ThrowCommandListClosed();

            var copyInfo = new VkCopyAccelerationStructureInfoKHR
            {
                sType = VkStructureType.CopyAccelerationStructureInfoKHR,
                src = source.NativeAccelerationStructure,
                dst = destination.NativeAccelerationStructure,
                mode = mode == AccelerationStructureCopyMode.Compact ? VkCopyAccelerationStructureModeKHR.Compact : VkCopyAccelerationStructureModeKHR.Clone,
            };

            BeginAccelerationStructureCommand();
            GraphicsDevice.NativeDeviceApi.vkCmdCopyAccelerationStructureKHR(NativeCommandBuffer, &copyInfo);
        }

        private unsafe partial void WriteAccelerationStructureCompactedSizesImpl(ReadOnlySpan<AccelerationStructure> structures, Buffer destination, int destinationOffset)
        {
            if (currentCommandList.Builder is null)
                ThrowCommandListClosed();

            var device = GraphicsDevice;
            var count = (uint) structures.Length;

            // A pool per call, destroyed once the frame that runs this command list completes
            var poolCreateInfo = new VkQueryPoolCreateInfo
            {
                sType = VkStructureType.QueryPoolCreateInfo,
                queryType = VkQueryType.AccelerationStructureCompactedSizeKHR,
                queryCount = count,
            };
            device.CheckResult(device.NativeDeviceApi.vkCreateQueryPool(device.NativeDevice, &poolCreateInfo, null, out var queryPool));
            OpenCommandList.TransientQueryPools.Add(queryPool);

            Span<VkAccelerationStructureKHR> handles = count <= 64 ? stackalloc VkAccelerationStructureKHR[(int) count] : new VkAccelerationStructureKHR[count];
            for (int i = 0; i < structures.Length; i++)
                handles[i] = structures[i].NativeAccelerationStructure;

            var offset = (ulong) destinationOffset;
            var size = (ulong) count * sizeof(ulong);
            BeginBufferTransfer(destination.NativeBuffer, destination.NativePipelineStageMask, destination.NativeAccessMask, VkAccessFlags.TransferWrite, offset, size);
            BeginAccelerationStructureCommand();

            device.NativeDeviceApi.vkCmdResetQueryPool(NativeCommandBuffer, queryPool, 0, count);
            fixed (VkAccelerationStructureKHR* handlesPointer = handles)
                device.NativeDeviceApi.vkCmdWriteAccelerationStructuresPropertiesKHR(NativeCommandBuffer, count, handlesPointer, VkQueryType.AccelerationStructureCompactedSizeKHR, queryPool, 0);

            // The results are copied by a transfer once the size writes are done
            pendingMemoryBarriers.Add(PipelineBarriers.MemoryBarrier(VkPipelineStageFlags.AccelerationStructureBuildKHR, VkAccessFlags.None, VkPipelineStageFlags.Transfer, VkAccessFlags.None));
            FlushBarriers();
            device.NativeDeviceApi.vkCmdCopyQueryPoolResults(NativeCommandBuffer, queryPool, 0, count, destination.NativeBuffer, offset, sizeof(ulong),
                                                             VkQueryResultFlags.Bit64 | VkQueryResultFlags.Wait);

            if (destination.Usage == GraphicsResourceUsage.Staging)
            {
                // VkFence for host access
                destination.CommandListFenceValue = null;
                destination.UpdatingCommandList = this;
                OpenCommandList.StagingResources.Add(destination);
            }

            EndBufferTransfer(destination.NativeBuffer, destination.NativePipelineStageMask, destination.NativeAccessMask, VkAccessFlags.TransferWrite, offset, size);
        }

        private unsafe partial void GlobalBarrierImpl(BarrierSync syncBefore, BarrierAccess accessBefore, BarrierSync syncAfter, BarrierAccess accessAfter)
        {
            if (currentCommandList.Builder is null)
                ThrowCommandListClosed();

            RecordDebugCounter(DebugCounterKind.Barrier);
            var shaderStages = GraphicsDevice.ShaderStages;
            var hasAs = GraphicsDevice.HasAccelerationStructures;
            var hasPipeline = (GraphicsDevice.GpuRayTracing.Support & RayTracingSupport.Pipeline) != 0;
            var srcStages = BarrierMapping.ToVkPipelineStageFlags(syncBefore, accessBefore, shaderStages, hasAs, hasPipeline);
            var dstStages = BarrierMapping.ToVkPipelineStageFlags(syncAfter, accessAfter, shaderStages, hasAs, hasPipeline);
            var srcAccess = srcStages == VkPipelineStageFlags.None ? VkAccessFlags.None : BarrierMapping.ToVkAccessFlags(accessBefore, hasAs);
            var dstAccess = dstStages == VkPipelineStageFlags.None ? VkAccessFlags.None : BarrierMapping.ToVkAccessFlags(accessAfter, hasAs);
            pendingMemoryBarriers.Add(PipelineBarriers.MemoryBarrier(srcStages, srcAccess, dstStages, dstAccess));
        }

        /// <summary>
        ///   Ends the render pass and orders an acceleration structure command after earlier builds, copies and traces, then flushes the barriers.
        /// </summary>
        private void BeginAccelerationStructureCommand()
        {
            const VkPipelineStageFlags Stage = VkPipelineStageFlags.AccelerationStructureBuildKHR;
            pendingMemoryBarriers.Add(PipelineBarriers.MemoryBarrier(Stage | GraphicsDevice.ShaderStages, VkAccessFlags.AccelerationStructureWriteKHR,
                                                                     Stage, VkAccessFlags.AccelerationStructureReadKHR | VkAccessFlags.AccelerationStructureWriteKHR));
            BeginCommandOutsideRenderPass();
        }

        private RayTracingPipelineState activeRayTracingPipeline;
        private bool rayTracingPipelineDirty;

        private partial void SetRayTracingPipelineStateImpl(RayTracingPipelineState pipelineState)
        {
            if (pipelineState == activeRayTracingPipeline)
                return;
            activeRayTracingPipeline = pipelineState;
            rayTracingPipelineDirty = true;
        }

        private unsafe partial void DispatchRaysImpl(ShaderBindingTable shaderBindingTable, int width, int height, int depth)
        {
            PrepareDispatchRays(shaderBindingTable);
            RecordDebugCounter(DebugCounterKind.Dispatch);
            var rayGen = shaderBindingTable.RayGenRegion;
            var miss = shaderBindingTable.MissRegion;
            var hit = shaderBindingTable.HitRegion;
            var callable = shaderBindingTable.CallableRegion;
            GraphicsDevice.NativeDeviceApi.vkCmdTraceRaysKHR(NativeCommandBuffer, &rayGen, &miss, &hit, &callable, (uint)width, (uint)height, (uint)depth);
        }

        private unsafe partial void DispatchRaysIndirectImpl(ShaderBindingTable shaderBindingTable, Buffer indirectArgumentsBuffer, int offsetInBytes)
        {
            if (!GraphicsDevice.HasIndirectDispatchRays)
                throw new NotSupportedException("Indirect DispatchRays (rayTracingPipelineTraceRaysIndirect) is not supported on this device.");

            PrepareDispatchRays(shaderBindingTable);
            RecordDebugCounter(DebugCounterKind.Dispatch);
            var rayGen = shaderBindingTable.RayGenRegion;
            var miss = shaderBindingTable.MissRegion;
            var hit = shaderBindingTable.HitRegion;
            var callable = shaderBindingTable.CallableRegion;
            var indirectAddress = indirectArgumentsBuffer.GetDeviceAddress() + (ulong)offsetInBytes;
            GraphicsDevice.NativeDeviceApi.vkCmdTraceRaysIndirectKHR(NativeCommandBuffer, &rayGen, &miss, &hit, &callable, indirectAddress);
        }

        private void PrepareDispatchRays(ShaderBindingTable shaderBindingTable)
        {
            if (currentCommandList.Builder is null)
                ThrowCommandListClosed();
            if (activeRayTracingPipeline is null)
                throw new InvalidOperationException("DispatchRays requires a bound RayTracingPipelineState.");
            ObjectDisposedException.ThrowIf(activeRayTracingPipeline.LifetimeState == GraphicsResourceLifetimeState.Destroyed || activeRayTracingPipeline.NativePipeline == VkPipeline.Null, activeRayTracingPipeline);
            if (shaderBindingTable.PipelineState != activeRayTracingPipeline)
                throw new ArgumentException("The ShaderBindingTable was created for a different RayTracingPipelineState.", nameof(shaderBindingTable));

            BeginCommandOutsideRenderPass();
            if (rayTracingPipelineDirty)
            {
                GraphicsDevice.NativeDeviceApi.vkCmdBindPipeline(NativeCommandBuffer, VkPipelineBindPoint.RayTracingKHR, activeRayTracingPipeline.NativePipeline);
                rayTracingPipelineDirty = false;
            }
            BindDescriptorSetsCore(
                VkPipelineBindPoint.RayTracingKHR,
                activeRayTracingPipeline.NativeLayout,
                activeRayTracingPipeline.NativeDescriptorSetLayout,
                activeRayTracingPipeline.DescriptorTypeCounts,
                activeRayTracingPipeline.DescriptorBindingMapping,
                activeRayTracingPipeline.UsesBindlessResources);
        }
    }
}

#endif
