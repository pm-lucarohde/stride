// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;

namespace Stride.Graphics;

/// <summary>The bindless access a GPU supports: its level, the most textures and buffers one array can hold (0 for None).</summary>
/// <param name="Detail">What limits the level (missing Vulkan features, D3D12 resource binding tier), or <see langword="null"/>.</param>
internal readonly record struct BindlessSupport(BindlessTier Tier, int MaxSampledTextureCount, int MaxBufferCount, string Detail);

/// <summary>The Vulkan features and limits that decide the bindless level, for sampled images and storage buffers.</summary>
internal readonly record struct VulkanDescriptorIndexingSupport(
    bool ShaderSampledImageArrayDynamicIndexing,
    bool ShaderStorageBufferArrayDynamicIndexing,
    bool RuntimeDescriptorArray,
    bool DescriptorBindingPartiallyBound,
    bool DescriptorBindingVariableDescriptorCount,
    bool DescriptorBindingSampledImageUpdateAfterBind,
    bool DescriptorBindingStorageBufferUpdateAfterBind,
    bool DescriptorBindingUpdateUnusedWhilePending,
    bool ShaderSampledImageArrayNonUniformIndexing,
    bool ShaderStorageBufferArrayNonUniformIndexing,
    uint MaxPerStageDescriptorUpdateAfterBindSampledImages,
    uint MaxDescriptorSetUpdateAfterBindSampledImages,
    uint MaxPerStageDescriptorUpdateAfterBindStorageBuffers,
    uint MaxDescriptorSetUpdateAfterBindStorageBuffers,
    uint MaxPerStageUpdateAfterBindResources);

public partial struct GraphicsDeviceFeatures
{
    /// <summary>
    ///   The number of descriptors in a shader-visible D3D12 CBV/SRV/UAV heap that every resource binding tier allows.
    /// </summary>
    internal const int D3D12MaxShaderVisibleDescriptorHeapSize = 1_000_000;

    internal static BindlessSupport GetVulkanBindlessSupport(in VulkanDescriptorIndexingSupport support)
    {
        var missing = new List<string>();
        if (!support.ShaderSampledImageArrayDynamicIndexing)
            missing.Add("shaderSampledImageArrayDynamicIndexing");
        if (!support.ShaderStorageBufferArrayDynamicIndexing)
            missing.Add("shaderStorageBufferArrayDynamicIndexing");
        if (!support.RuntimeDescriptorArray)
            missing.Add("runtimeDescriptorArray");
        if (!support.DescriptorBindingPartiallyBound)
            missing.Add("descriptorBindingPartiallyBound");
        if (!support.DescriptorBindingVariableDescriptorCount)
            missing.Add("descriptorBindingVariableDescriptorCount");
        if (!support.DescriptorBindingSampledImageUpdateAfterBind)
            missing.Add("descriptorBindingSampledImageUpdateAfterBind");
        if (!support.DescriptorBindingStorageBufferUpdateAfterBind)
            missing.Add("descriptorBindingStorageBufferUpdateAfterBind");
        if (!support.DescriptorBindingUpdateUnusedWhilePending)
            missing.Add("descriptorBindingUpdateUnusedWhilePending");

        var tier = missing.Count == 0 ? BindlessTier.Uniform : BindlessTier.None;
        var nonUniformMissing = missing.Count;
        if (!support.ShaderSampledImageArrayNonUniformIndexing)
            missing.Add("shaderSampledImageArrayNonUniformIndexing");
        if (!support.ShaderStorageBufferArrayNonUniformIndexing)
            missing.Add("shaderStorageBufferArrayNonUniformIndexing");
        if (tier == BindlessTier.Uniform && missing.Count == nonUniformMissing)
            tier = BindlessTier.NonUniform;

        var detail = missing.Count == 0 ? null : $"missing {string.Join(", ", missing)}";
        if (tier == BindlessTier.None)
            return new(BindlessTier.None, 0, 0, detail);

        // Some drivers report 0xFFFFFFFF
        var textures = Math.Min(Math.Min(support.MaxPerStageDescriptorUpdateAfterBindSampledImages, support.MaxDescriptorSetUpdateAfterBindSampledImages),
                                support.MaxPerStageUpdateAfterBindResources);
        var buffers = Math.Min(Math.Min(support.MaxPerStageDescriptorUpdateAfterBindStorageBuffers, support.MaxDescriptorSetUpdateAfterBindStorageBuffers),
                               support.MaxPerStageUpdateAfterBindResources);
        var maxTextures = (int)Math.Min(textures, int.MaxValue);
        var maxBuffers = (int)Math.Min(buffers, int.MaxValue);
        if (BindlessResources.GetTableCapacity(maxTextures) == 0 || BindlessResources.GetTableCapacity(maxBuffers) == 0)
            return new(BindlessTier.None, 0, 0, "descriptor limits too small for bindless tables");
        return new(tier, maxTextures, maxBuffers, detail);
    }

    internal static BindlessSupport GetD3D12BindlessSupport(int resourceBindingTier)
    {
        var detail = $"resource binding tier {resourceBindingTier}";

        // Tier 1 allows 128 SRVs per stage, and every descriptor of a bound table must be initialized
        return resourceBindingTier >= 2
            ? new(BindlessTier.NonUniform, D3D12MaxShaderVisibleDescriptorHeapSize, D3D12MaxShaderVisibleDescriptorHeapSize, detail)
            : new(BindlessTier.None, 0, 0, detail);
    }
}
