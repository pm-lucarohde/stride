// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using Vortice.Vulkan;

namespace Stride.Graphics
{
    public partial class AccelerationStructure
    {
        internal VkAccelerationStructureKHR NativeAccelerationStructure;

        // The memory of the structure: a buffer of its own
        private VkBuffer nativeBuffer;
        private bool memoryUsageRegistered;

        private unsafe partial ulong InitializeImpl()
        {
            var device = GraphicsDevice;
            try
            {
                var bufferCreateInfo = new VkBufferCreateInfo
                {
                    sType = VkStructureType.BufferCreateInfo,
                    size = (ulong) SizeInBytes,
                    usage = VkBufferUsageFlags.AccelerationStructureStorageKHR | VkBufferUsageFlags.ShaderDeviceAddress,
                };
                device.CheckResult(device.NativeDeviceApi.vkCreateBuffer(device.NativeDevice, &bufferCreateInfo, null, out nativeBuffer));

                device.NativeDeviceApi.vkGetBufferMemoryRequirements(device.NativeDevice, nativeBuffer, out var memoryRequirements);
                AllocateMemory(VkMemoryPropertyFlags.DeviceLocal, memoryRequirements, deviceAddress: true);
                device.CheckResult(device.NativeDeviceApi.vkBindBufferMemory(device.NativeDevice, nativeBuffer, NativeMemory, 0));

                var createInfo = new VkAccelerationStructureCreateInfoKHR
                {
                    sType = VkStructureType.AccelerationStructureCreateInfoKHR,
                    buffer = nativeBuffer,
                    size = (ulong) SizeInBytes,
                    type = ToNative(Level),
                };
                VkAccelerationStructureKHR structure;
                device.CheckResult(device.NativeDeviceApi.vkCreateAccelerationStructureKHR(device.NativeDevice, &createInfo, &structure));
                NativeAccelerationStructure = structure;
                SetDebugName();

                device.RegisterBufferMemoryUsage(SizeInBytes);
                memoryUsageRegistered = true;

                var addressInfo = new VkAccelerationStructureDeviceAddressInfoKHR
                {
                    sType = VkStructureType.AccelerationStructureDeviceAddressInfoKHR,
                    accelerationStructure = structure,
                };
                return device.NativeDeviceApi.vkGetAccelerationStructureDeviceAddressKHR(device.NativeDevice, &addressInfo);
            }
            catch
            {
                Destroy();
                throw;
            }
        }

        /// <inheritdoc/>
        protected internal override void OnDestroyed(bool immediately = false)
        {
            // Destroyed in this order once the GPU is done with them: the structure lives in the buffer
            if (NativeAccelerationStructure != VkAccelerationStructureKHR.Null)
            {
                GraphicsDevice.Collect(NativeAccelerationStructure);
                NativeAccelerationStructure = VkAccelerationStructureKHR.Null;
            }
            if (nativeBuffer != VkBuffer.Null)
            {
                GraphicsDevice.Collect(nativeBuffer);
                nativeBuffer = VkBuffer.Null;
            }
            if (NativeMemory != VkDeviceMemory.Null)
            {
                GraphicsDevice.Collect(NativeMemory);
                NativeMemory = VkDeviceMemory.Null;
            }
            if (memoryUsageRegistered)
            {
                GraphicsDevice.RegisterBufferMemoryUsage(-SizeInBytes);
                memoryUsageRegistered = false;
            }

            base.OnDestroyed(immediately);
        }

        internal static VkAccelerationStructureTypeKHR ToNative(AccelerationStructureLevel level)
            => level == AccelerationStructureLevel.Bottom ? VkAccelerationStructureTypeKHR.BottomLevel : VkAccelerationStructureTypeKHR.TopLevel;

        internal static VkBuildAccelerationStructureFlagsKHR ToNative(AccelerationStructureBuildFlags flags)
        {
            var native = VkBuildAccelerationStructureFlagsKHR.None;
            if ((flags & AccelerationStructureBuildFlags.AllowUpdate) != 0)
                native |= VkBuildAccelerationStructureFlagsKHR.AllowUpdate;
            if ((flags & AccelerationStructureBuildFlags.AllowCompaction) != 0)
                native |= VkBuildAccelerationStructureFlagsKHR.AllowCompaction;
            if ((flags & AccelerationStructureBuildFlags.PreferFastTrace) != 0)
                native |= VkBuildAccelerationStructureFlagsKHR.PreferFastTrace;
            if ((flags & AccelerationStructureBuildFlags.PreferFastBuild) != 0)
                native |= VkBuildAccelerationStructureFlagsKHR.PreferFastBuild;
            if ((flags & AccelerationStructureBuildFlags.MinimizeMemory) != 0)
                native |= VkBuildAccelerationStructureFlagsKHR.LowMemory;
            return native;
        }

        /// <summary>
        ///   Gets the number of native geometries of build inputs: one per geometry, or one for the instances.
        /// </summary>
        internal static int NativeGeometryCount(in AccelerationStructureInputs inputs)
            => inputs.Level == AccelerationStructureLevel.Top ? 1 : inputs.Geometries.Length;

        /// <summary>
        ///   Fills the native geometries and primitive counts of build inputs; without addresses for a size query.
        /// </summary>
        internal static void ToNative(in AccelerationStructureInputs inputs, bool withAddresses,
                                      Span<VkAccelerationStructureGeometryKHR> geometries, Span<uint> primitiveCounts)
        {
            if (inputs.Level == AccelerationStructureLevel.Top)
            {
                var instances = new VkAccelerationStructureGeometryInstancesDataKHR { sType = VkStructureType.AccelerationStructureGeometryInstancesDataKHR };
                if (withAddresses && inputs.InstanceBuffer is not null)
                    instances.data.deviceAddress = inputs.InstanceBuffer.GetDeviceAddress() + (ulong) inputs.InstanceOffset;

                geometries[0] = new VkAccelerationStructureGeometryKHR
                {
                    sType = VkStructureType.AccelerationStructureGeometryKHR,
                    geometryType = VkGeometryTypeKHR.Instances,
                };
                geometries[0].geometry.instances = instances;
                primitiveCounts[0] = (uint) inputs.InstanceCount;
                return;
            }

            for (int i = 0; i < inputs.Geometries.Length; i++)
            {
                ref readonly var geometry = ref inputs.Geometries[i];
                var native = new VkAccelerationStructureGeometryKHR
                {
                    sType = VkStructureType.AccelerationStructureGeometryKHR,
                    flags = (VkGeometryFlagsKHR) geometry.Flags,
                };

                if (geometry.Type == RayTracingGeometryType.Triangles)
                {
                    ref readonly var triangles = ref geometry.Triangles;
                    var data = new VkAccelerationStructureGeometryTrianglesDataKHR
                    {
                        sType = VkStructureType.AccelerationStructureGeometryTrianglesDataKHR,
                        vertexFormat = VulkanConvertExtensions.ConvertPixelFormat(triangles.VertexFormat),
                        vertexStride = (ulong) triangles.VertexStride,
                        maxVertex = (uint) triangles.VertexCount - 1,
                        indexType = triangles.IndexCount == 0 ? VkIndexType.NoneKHR
                            : triangles.IndexFormat == IndexElementSize.Int16 ? VkIndexType.Uint16 : VkIndexType.Uint32,
                    };
                    if (withAddresses)
                    {
                        data.vertexData.deviceAddress = triangles.VertexBuffer.GetDeviceAddress() + (ulong) triangles.VertexOffset;
                        if (triangles.IndexCount > 0)
                            data.indexData.deviceAddress = triangles.IndexBuffer.GetDeviceAddress() + (ulong) triangles.IndexOffset;
                        if (triangles.TransformBuffer is not null)
                            data.transformData.deviceAddress = triangles.TransformBuffer.GetDeviceAddress() + (ulong) triangles.TransformOffset;
                    }

                    native.geometryType = VkGeometryTypeKHR.Triangles;
                    native.geometry.triangles = data;
                }
                else
                {
                    var data = new VkAccelerationStructureGeometryAabbsDataKHR
                    {
                        sType = VkStructureType.AccelerationStructureGeometryAabbsDataKHR,
                        stride = (ulong) geometry.Aabbs.Stride,
                    };
                    if (withAddresses && geometry.Aabbs.Buffer is not null)
                        data.data.deviceAddress = geometry.Aabbs.Buffer.GetDeviceAddress() + (ulong) geometry.Aabbs.Offset;

                    native.geometryType = VkGeometryTypeKHR.Aabbs;
                    native.geometry.aabbs = data;
                }

                geometries[i] = native;
                primitiveCounts[i] = (uint) geometry.PrimitiveCount;
            }
        }
    }

    public partial class GraphicsDevice
    {
        private unsafe partial AccelerationStructureBuildSizes GetAccelerationStructureBuildSizesImpl(in AccelerationStructureInputs inputs)
        {
            var geometryCount = AccelerationStructure.NativeGeometryCount(in inputs);
            Span<VkAccelerationStructureGeometryKHR> geometries = geometryCount <= 16 ? stackalloc VkAccelerationStructureGeometryKHR[geometryCount] : new VkAccelerationStructureGeometryKHR[geometryCount];
            Span<uint> primitiveCounts = geometryCount <= 16 ? stackalloc uint[geometryCount] : new uint[geometryCount];
            AccelerationStructure.ToNative(in inputs, withAddresses: false, geometries, primitiveCounts);

            fixed (VkAccelerationStructureGeometryKHR* geometriesPointer = geometries)
            fixed (uint* primitiveCountsPointer = primitiveCounts)
            {
                var buildInfo = new VkAccelerationStructureBuildGeometryInfoKHR
                {
                    sType = VkStructureType.AccelerationStructureBuildGeometryInfoKHR,
                    type = AccelerationStructure.ToNative(inputs.Level),
                    flags = AccelerationStructure.ToNative(inputs.Flags),
                    mode = VkBuildAccelerationStructureModeKHR.Build,
                    geometryCount = (uint) geometryCount,
                    pGeometries = geometriesPointer,
                };
                var sizes = new VkAccelerationStructureBuildSizesInfoKHR { sType = VkStructureType.AccelerationStructureBuildSizesInfoKHR };
                NativeDeviceApi.vkGetAccelerationStructureBuildSizesKHR(NativeDevice, VkAccelerationStructureBuildTypeKHR.Device, &buildInfo, primitiveCountsPointer, &sizes);

                return new AccelerationStructureBuildSizes
                {
                    AccelerationStructureSize = (long) sizes.accelerationStructureSize,
                    BuildScratchSize = (long) sizes.buildScratchSize,
                    UpdateScratchSize = (inputs.Flags & AccelerationStructureBuildFlags.AllowUpdate) != 0 ? (long) sizes.updateScratchSize : 0,
                };
            }
        }
    }
}

#endif
