// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Threading;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Stride.Graphics;

public sealed unsafe partial class BindlessResources
{
    /// <summary>The descriptor sets of the tables in SPIR-V: the same numbers as <c>GetBindlessDescriptorSet</c> in the shader compiler.</summary>
    internal const int TextureSet = 1, BufferSet = 2;

    private VkDescriptorPool nativePool;
    internal VkDescriptorSetLayout NativeTextureLayout, NativeBufferLayout;
    internal VkDescriptorSet NativeTextureSet, NativeBufferSet;

    private partial void InitializeImpl()
    {
        try
        {
            var poolSizes = stackalloc VkDescriptorPoolSize[]
            {
                new() { type = VkDescriptorType.SampledImage, descriptorCount = (uint)TextureCapacity },
                new() { type = VkDescriptorType.StorageBuffer, descriptorCount = (uint)BufferCapacity },
            };
            var poolCreateInfo = new VkDescriptorPoolCreateInfo
            {
                sType = VkStructureType.DescriptorPoolCreateInfo,
                flags = VkDescriptorPoolCreateFlags.UpdateAfterBind,
                maxSets = 2,
                poolSizeCount = 2,
                pPoolSizes = poolSizes,
            };
            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateDescriptorPool(GraphicsDevice.NativeDevice, &poolCreateInfo, null, out nativePool));

            NativeTextureLayout = CreateLayout(VkDescriptorType.SampledImage, TextureCapacity);
            NativeBufferLayout = CreateLayout(VkDescriptorType.StorageBuffer, BufferCapacity);
            NativeTextureSet = AllocateSet(NativeTextureLayout, TextureCapacity);
            NativeBufferSet = AllocateSet(NativeBufferLayout, BufferCapacity);
        }
        catch
        {
            DestroyImpl();
            throw;
        }
    }

    // One binding per set: a variable count is only allowed on the last binding of a set
    private VkDescriptorSetLayout CreateLayout(VkDescriptorType type, int capacity)
    {
        var bindingFlags = VkDescriptorBindingFlags.PartiallyBound | VkDescriptorBindingFlags.UpdateAfterBind
            | VkDescriptorBindingFlags.UpdateUnusedWhilePending | VkDescriptorBindingFlags.VariableDescriptorCount;
        var bindingFlagsInfo = new VkDescriptorSetLayoutBindingFlagsCreateInfo
        {
            sType = VkStructureType.DescriptorSetLayoutBindingFlagsCreateInfo,
            bindingCount = 1,
            pBindingFlags = &bindingFlags,
        };
        var binding = new VkDescriptorSetLayoutBinding
        {
            binding = 0,
            descriptorType = type,
            descriptorCount = (uint)capacity,
            stageFlags = VkShaderStageFlags.All,
        };
        var createInfo = new VkDescriptorSetLayoutCreateInfo
        {
            sType = VkStructureType.DescriptorSetLayoutCreateInfo,
            pNext = &bindingFlagsInfo,
            flags = VkDescriptorSetLayoutCreateFlags.UpdateAfterBindPool,
            bindingCount = 1,
            pBindings = &binding,
        };
        GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateDescriptorSetLayout(GraphicsDevice.NativeDevice, &createInfo, null, out var layout));
        return layout;
    }

    private VkDescriptorSet AllocateSet(VkDescriptorSetLayout layout, int capacity)
    {
        var count = (uint)capacity;
        var variableCountInfo = new VkDescriptorSetVariableDescriptorCountAllocateInfo
        {
            sType = VkStructureType.DescriptorSetVariableDescriptorCountAllocateInfo,
            descriptorSetCount = 1,
            pDescriptorCounts = &count,
        };
        var allocateInfo = new VkDescriptorSetAllocateInfo
        {
            sType = VkStructureType.DescriptorSetAllocateInfo,
            pNext = &variableCountInfo,
            descriptorPool = nativePool,
            descriptorSetCount = 1,
            pSetLayouts = &layout,
        };
        VkDescriptorSet set;
        GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkAllocateDescriptorSets(GraphicsDevice.NativeDevice, &allocateInfo, &set));
        return set;
    }

    private partial void WriteTextureImpl(int index, Texture texture)
    {
        var imageInfo = new VkDescriptorImageInfo { imageView = texture.NativeImageView, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
        var write = new VkWriteDescriptorSet
        {
            sType = VkStructureType.WriteDescriptorSet,
            dstSet = NativeTextureSet,
            dstBinding = 0,
            dstArrayElement = (uint)index,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.SampledImage,
            pImageInfo = &imageInfo,
        };
        GraphicsDevice.NativeDeviceApi.vkUpdateDescriptorSets(GraphicsDevice.NativeDevice, 1, &write, 0, null);
    }

    partial void CheckBufferSize(Buffer buffer)
    {
        if ((ulong)buffer.SizeInBytes > GraphicsDevice.MaxStorageBufferRange)
            throw new ArgumentException($"Buffer '{buffer.Name}' has {buffer.SizeInBytes} bytes; a table entry reaches at most {GraphicsDevice.MaxStorageBufferRange} on this device.", nameof(buffer));
    }

    private partial void WriteBufferImpl(int index, Buffer buffer)
    {
        var bufferInfo = new VkDescriptorBufferInfo { buffer = buffer.NativeBuffer, offset = 0, range = VK_WHOLE_SIZE };
        var write = new VkWriteDescriptorSet
        {
            sType = VkStructureType.WriteDescriptorSet,
            dstSet = NativeBufferSet,
            dstBinding = 0,
            dstArrayElement = (uint)index,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.StorageBuffer,
            pBufferInfo = &bufferInfo,
        };
        GraphicsDevice.NativeDeviceApi.vkUpdateDescriptorSets(GraphicsDevice.NativeDevice, 1, &write, 0, null);
    }

    private partial ulong GetNextFrameFenceImpl() => Volatile.Read(ref GraphicsDevice.FrameFence.NextFenceValue);

    private partial void DestroyImpl()
    {
        NativeTextureSet = VkDescriptorSet.Null;
        NativeBufferSet = VkDescriptorSet.Null;
        if (nativePool != VkDescriptorPool.Null)
        {
            GraphicsDevice.NativeDeviceApi.vkDestroyDescriptorPool(GraphicsDevice.NativeDevice, nativePool, null);
            nativePool = VkDescriptorPool.Null;
        }
        if (NativeTextureLayout != VkDescriptorSetLayout.Null)
        {
            GraphicsDevice.NativeDeviceApi.vkDestroyDescriptorSetLayout(GraphicsDevice.NativeDevice, NativeTextureLayout, null);
            NativeTextureLayout = VkDescriptorSetLayout.Null;
        }
        if (NativeBufferLayout != VkDescriptorSetLayout.Null)
        {
            GraphicsDevice.NativeDeviceApi.vkDestroyDescriptorSetLayout(GraphicsDevice.NativeDevice, NativeBufferLayout, null);
            NativeBufferLayout = VkDescriptorSetLayout.Null;
        }
    }
}

#endif
