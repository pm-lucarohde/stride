// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using Vortice.Vulkan;
using Stride.Core;

namespace Stride.Graphics;

public partial class ShaderBindingTable
{
    internal VkBuffer NativeBuffer;
    private int sizeInBytes;
    private bool memoryUsageRegistered;

    internal VkStridedDeviceAddressRegionKHR RayGenRegion;
    internal VkStridedDeviceAddressRegionKHR MissRegion;
    internal VkStridedDeviceAddressRegionKHR HitRegion;
    internal VkStridedDeviceAddressRegionKHR CallableRegion;

    private unsafe partial void InitializeImpl(in ShaderBindingTableDescription description)
    {
        var device = GraphicsDevice;
        try
        {
            ulong handleSize = device.ShaderGroupHandleSize;
            ulong handleAlign = Math.Max(device.ShaderGroupHandleAlignment, 1u);
            ulong baseAlign = Math.Max(device.ShaderGroupBaseAlignment, handleAlign);
            ulong maxStride = device.MaxShaderGroupStride;

            static ulong AlignUp(ulong value, ulong alignment) => checked((value + alignment - 1) & ~(alignment - 1));

            // RayGen region requires size == stride and base alignment
            var rayGenSize = AlignUp(checked(handleSize + (ulong)description.RayGeneration.InlineData.Length), baseAlign);
            var missStride = ComputeStride(description.MissRecords, handleSize, handleAlign, maxStride, nameof(description.MissRecords));
            var hitStride = ComputeStride(description.HitGroupRecords, handleSize, handleAlign, maxStride, nameof(description.HitGroupRecords));
            var callableStride = ComputeStride(description.CallableRecords, handleSize, handleAlign, maxStride, nameof(description.CallableRecords));

            ulong cursor = 0;
            var rayGenOffset = cursor;
            cursor = checked(cursor + rayGenSize);

            var missOffset = AlignUp(cursor, baseAlign);
            var missSize = checked(missStride * (ulong)(description.MissRecords?.Length ?? 0));
            if (missSize > 0) cursor = checked(missOffset + missSize);

            var hitOffset = AlignUp(cursor, baseAlign);
            var hitSize = checked(hitStride * (ulong)(description.HitGroupRecords?.Length ?? 0));
            if (hitSize > 0) cursor = checked(hitOffset + hitSize);

            var callableOffset = AlignUp(cursor, baseAlign);
            var callableSize = checked(callableStride * (ulong)(description.CallableRecords?.Length ?? 0));
            if (callableSize > 0) cursor = checked(callableOffset + callableSize);

            if (cursor > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(description), "The ShaderBindingTable exceeds the maximum buffer size.");

            sizeInBytes = (int)cursor;
            var hostData = new byte[sizeInBytes];
            WriteRecord(hostData, (int)rayGenOffset, in description.RayGeneration, (int)handleSize);
            WriteSection(hostData, (int)missOffset, (int)missStride, description.MissRecords, (int)handleSize);
            WriteSection(hostData, (int)hitOffset, (int)hitStride, description.HitGroupRecords, (int)handleSize);
            WriteSection(hostData, (int)callableOffset, (int)callableStride, description.CallableRecords, (int)handleSize);

            var bufferCreateInfo = new VkBufferCreateInfo
            {
                sType = VkStructureType.BufferCreateInfo,
                size = (ulong)sizeInBytes,
                usage = VkBufferUsageFlags.ShaderBindingTableKHR | VkBufferUsageFlags.ShaderDeviceAddress | VkBufferUsageFlags.TransferDst,
            };
            device.CheckResult(device.NativeDeviceApi.vkCreateBuffer(device.NativeDevice, &bufferCreateInfo, null, out NativeBuffer));
            SetDebugName();

            device.NativeDeviceApi.vkGetBufferMemoryRequirements(device.NativeDevice, NativeBuffer, out var memReq);
            AllocateMemory(VkMemoryPropertyFlags.DeviceLocal, memReq, deviceAddress: true);
            device.CheckResult(device.NativeDeviceApi.vkBindBufferMemory(device.NativeDevice, NativeBuffer, NativeMemory, 0));
            device.RegisterBufferMemoryUsage(sizeInBytes);
            memoryUsageRegistered = true;

            UploadToBuffer(hostData);

            var addressInfo = new VkBufferDeviceAddressInfo { sType = VkStructureType.BufferDeviceAddressInfo, buffer = NativeBuffer };
            var baseAddress = device.NativeDeviceApi.vkGetBufferDeviceAddress(device.NativeDevice, &addressInfo);

            RayGenRegion = new VkStridedDeviceAddressRegionKHR { deviceAddress = baseAddress + rayGenOffset, stride = rayGenSize, size = rayGenSize };
            MissRegion = missSize > 0 ? new VkStridedDeviceAddressRegionKHR { deviceAddress = baseAddress + missOffset, stride = missStride, size = missSize } : default;
            HitRegion = hitSize > 0 ? new VkStridedDeviceAddressRegionKHR { deviceAddress = baseAddress + hitOffset, stride = hitStride, size = hitSize } : default;
            CallableRegion = callableSize > 0 ? new VkStridedDeviceAddressRegionKHR { deviceAddress = baseAddress + callableOffset, stride = callableStride, size = callableSize } : default;
        }
        catch
        {
            Destroy();
            throw;
        }
    }

    private static ulong ComputeStride(ShaderBindingTableRecord[] records, ulong handleSize, ulong handleAlign, ulong maxStride, string section)
    {
        if (records is null || records.Length == 0)
            return 0;
        ulong maxInline = 0;
        for (int i = 0; i < records.Length; i++)
            maxInline = Math.Max(maxInline, (ulong)records[i].InlineData.Length);
        var stride = checked((handleSize + maxInline + handleAlign - 1) & ~(handleAlign - 1));
        if (maxStride > 0 && stride > maxStride)
            throw new ArgumentOutOfRangeException(section, $"Record stride ({stride} bytes) exceeds device maxShaderGroupStride ({maxStride} bytes).");
        return stride;
    }

    private void WriteSection(byte[] destination, int sectionOffset, int stride, ShaderBindingTableRecord[] records, int handleSize)
    {
        if (records is null)
            return;
        for (int i = 0; i < records.Length; i++)
            WriteRecord(destination, sectionOffset + i * stride, in records[i], handleSize);
    }

    private void WriteRecord(byte[] destination, int recordOffset, in ShaderBindingTableRecord record, int handleSize)
    {
        System.Buffer.BlockCopy(PipelineState.ShaderGroupHandles, record.GroupIndex * handleSize, destination, recordOffset, handleSize);
        if (!record.InlineData.IsEmpty)
            record.InlineData.Span.CopyTo(destination.AsSpan(recordOffset + handleSize));
    }

    private unsafe void UploadToBuffer(byte[] hostData)
    {
        var device = GraphicsDevice;
        var commandBuffer = device.NativeCopyCommandPools.Value.GetObject(device.CopyFence.GetCompletedValue());
        var submitted = false;
        try
        {
            var beginInfo = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            device.CheckResult(device.NativeDeviceApi.vkBeginCommandBuffer(commandBuffer, &beginInfo));

            var uploadMemory = device.AllocateUploadBuffer(hostData.Length, out var uploadResource, out var uploadOffset, out var uploadLease);
            try
            {
                fixed (byte* src = hostData)
                    MemoryUtilities.CopyWithAlignmentFallback((void*)uploadMemory, src, (uint)hostData.Length);

                PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, bufferBarriers: [
                    PipelineBarriers.BufferBarrier(uploadResource, VkPipelineStageFlags.Host, VkAccessFlags.HostWrite, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferRead, (ulong)uploadOffset, (ulong)hostData.Length)]);

                var bufferCopy = new VkBufferCopy { srcOffset = (uint)uploadOffset, dstOffset = 0, size = (uint)hostData.Length };
                device.NativeDeviceApi.vkCmdCopyBuffer(commandBuffer, uploadResource, NativeBuffer, 1, &bufferCopy);

                PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, bufferBarriers: [
                    PipelineBarriers.BufferBarrier(NativeBuffer, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, VkPipelineStageFlags.RayTracingShaderKHR, VkAccessFlags.ShaderRead)]);

                device.CheckResult(device.NativeDeviceApi.vkEndCommandBuffer(commandBuffer));
                submitted = true;
                var copyFenceValue = device.ExecuteAndWaitCopyQueueGPU(commandBuffer);
                device.NativeCopyCommandPools.Value.RecycleObject(copyFenceValue, commandBuffer);
            }
            finally
            {
                if (uploadLease != null)
                    device.ReleaseUploadBuffer(uploadLease);
            }
        }
        finally
        {
            if (!submitted)
                device.NativeCopyCommandPools.Value.RecycleObject(0, commandBuffer);
        }
    }

    /// <inheritdoc/>
    protected internal override void OnDestroyed(bool immediately = false)
    {
        if (NativeBuffer != VkBuffer.Null)
        {
            GraphicsDevice.Collect(NativeBuffer);
            NativeBuffer = VkBuffer.Null;
        }
        if (NativeMemory != VkDeviceMemory.Null)
        {
            GraphicsDevice.Collect(NativeMemory);
            NativeMemory = VkDeviceMemory.Null;
        }
        if (memoryUsageRegistered)
        {
            GraphicsDevice.RegisterBufferMemoryUsage(-sizeInBytes);
            memoryUsageRegistered = false;
        }
        RayGenRegion = default;
        MissRegion = default;
        HitRegion = default;
        CallableRegion = default;

        base.OnDestroyed(immediately);
    }
}

#endif
