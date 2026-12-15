// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using Vortice.Vulkan;
using Stride.Core;

namespace Stride.Graphics;

public partial class ShaderBindingTable
{
    private VkBuffer nativeBuffer;
    private int sizeInBytes;

    internal VkStridedDeviceAddressRegionKHR RayGenRegion;
    internal VkStridedDeviceAddressRegionKHR MissRegion;
    internal VkStridedDeviceAddressRegionKHR HitRegion;
    internal VkStridedDeviceAddressRegionKHR CallableRegion;

    private unsafe partial void InitializeImpl(in ShaderBindingTableDescription description)
    {
        var device = GraphicsDevice;
        var handleSize = device.ShaderGroupHandleSize;
        var handleAlign = Math.Max(device.ShaderGroupHandleAlignment, 1u);
        var baseAlign = Math.Max(device.ShaderGroupBaseAlignment, handleAlign);

        static uint AlignUp(uint value, uint alignment) => (value + alignment - 1) & ~(alignment - 1);

        // RayGen region requires size == stride and base alignment
        var rayGenSize = AlignUp(handleSize + (uint)description.RayGeneration.InlineData.Length, baseAlign);
        var missStride = ComputeStride(description.MissRecords, handleSize, handleAlign);
        var hitStride = ComputeStride(description.HitGroupRecords, handleSize, handleAlign);
        var callableStride = ComputeStride(description.CallableRecords, handleSize, handleAlign);

        uint cursor = 0;
        var rayGenOffset = cursor;
        cursor += rayGenSize;

        var missOffset = AlignUp(cursor, baseAlign);
        var missSize = missStride * (uint)(description.MissRecords?.Length ?? 0);
        if (missSize > 0) cursor = missOffset + missSize;

        var hitOffset = AlignUp(cursor, baseAlign);
        var hitSize = hitStride * (uint)(description.HitGroupRecords?.Length ?? 0);
        if (hitSize > 0) cursor = hitOffset + hitSize;

        var callableOffset = AlignUp(cursor, baseAlign);
        var callableSize = callableStride * (uint)(description.CallableRecords?.Length ?? 0);
        if (callableSize > 0) cursor = callableOffset + callableSize;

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
        device.CheckResult(device.NativeDeviceApi.vkCreateBuffer(device.NativeDevice, &bufferCreateInfo, null, out nativeBuffer));
        device.NativeDeviceApi.vkGetBufferMemoryRequirements(device.NativeDevice, nativeBuffer, out var memReq);
        AllocateMemory(VkMemoryPropertyFlags.DeviceLocal, memReq, deviceAddress: true);
        device.CheckResult(device.NativeDeviceApi.vkBindBufferMemory(device.NativeDevice, nativeBuffer, NativeMemory, 0));
        device.RegisterBufferMemoryUsage(sizeInBytes);

        UploadToBuffer(hostData);

        var addressInfo = new VkBufferDeviceAddressInfo { sType = VkStructureType.BufferDeviceAddressInfo, buffer = nativeBuffer };
        var baseAddress = device.NativeDeviceApi.vkGetBufferDeviceAddress(device.NativeDevice, &addressInfo);

        RayGenRegion = new VkStridedDeviceAddressRegionKHR { deviceAddress = baseAddress + rayGenOffset, stride = rayGenSize, size = rayGenSize };
        MissRegion = missSize > 0 ? new VkStridedDeviceAddressRegionKHR { deviceAddress = baseAddress + missOffset, stride = missStride, size = missSize } : default;
        HitRegion = hitSize > 0 ? new VkStridedDeviceAddressRegionKHR { deviceAddress = baseAddress + hitOffset, stride = hitStride, size = hitSize } : default;
        CallableRegion = callableSize > 0 ? new VkStridedDeviceAddressRegionKHR { deviceAddress = baseAddress + callableOffset, stride = callableStride, size = callableSize } : default;
    }

    private static uint ComputeStride(ShaderBindingTableRecord[] records, uint handleSize, uint handleAlign)
    {
        if (records is null || records.Length == 0)
            return 0;
        uint maxInline = 0;
        for (int i = 0; i < records.Length; i++)
            maxInline = Math.Max(maxInline, (uint)records[i].InlineData.Length);
        return (handleSize + maxInline + handleAlign - 1) & ~(handleAlign - 1);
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
        var beginInfo = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        device.NativeDeviceApi.vkBeginCommandBuffer(commandBuffer, &beginInfo);

        var uploadMemory = device.AllocateUploadBuffer(hostData.Length, out var uploadResource, out var uploadOffset, out var uploadLease);
        fixed (byte* src = hostData)
            MemoryUtilities.CopyWithAlignmentFallback((void*)uploadMemory, src, (uint)hostData.Length);

        PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, bufferBarriers: [
            PipelineBarriers.BufferBarrier(uploadResource, VkPipelineStageFlags.Host, VkAccessFlags.HostWrite, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferRead, (ulong)uploadOffset, (ulong)hostData.Length)]);

        var bufferCopy = new VkBufferCopy { srcOffset = (uint)uploadOffset, dstOffset = 0, size = (uint)hostData.Length };
        device.NativeDeviceApi.vkCmdCopyBuffer(commandBuffer, uploadResource, nativeBuffer, 1, &bufferCopy);

        PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, bufferBarriers: [
            PipelineBarriers.BufferBarrier(nativeBuffer, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, VkPipelineStageFlags.RayTracingShaderKHR, VkAccessFlags.ShaderRead)]);

        device.CheckResult(device.NativeDeviceApi.vkEndCommandBuffer(commandBuffer));
        device.ExecuteAndWaitCopyQueueGPU(commandBuffer);
        device.NativeCopyCommandPools.Value.RecycleObject(device.CopyFence.NextFenceValue, commandBuffer);
        if (uploadLease != null)
            device.ReleaseUploadBuffer(uploadLease);
    }

    /// <inheritdoc/>
    protected internal override void OnDestroyed(bool immediately = false)
    {
        if (nativeBuffer != VkBuffer.Null)
        {
            GraphicsDevice.Collect(nativeBuffer);
            GraphicsDevice.Collect(NativeMemory);
            GraphicsDevice.RegisterBufferMemoryUsage(-sizeInBytes);
            nativeBuffer = VkBuffer.Null;
            NativeMemory = VkDeviceMemory.Null;
        }

        base.OnDestroyed(immediately);
    }
}

#endif
