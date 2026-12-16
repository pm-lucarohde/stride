// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests
{
    /// <summary>
    ///   Vulkan and Direct3D 12 report the GPU level and texture table capacity; other backends report <see cref="BindlessTier.None"/>.
    /// </summary>
    public class TestBindlessTier : GameTestBase
    {
        [SkippableFact]
        public void BackendReportsWhatShadersCanUse()
        {
            PerformTest(
                game =>
                {
                    var features = game.GraphicsDevice.Features;
                    var gpu = features.GpuBindless;
                    Assert.Equal(gpu.Tier == BindlessTier.None, gpu.MaxSampledTextureCount == 0);
                    if (GraphicsDevice.Platform is GraphicsPlatform.Vulkan or GraphicsPlatform.Direct3D12)
                    {
                        Assert.Equal(gpu.Tier, features.BindlessTier);
                        Assert.Equal(BindlessResources.GetTableCapacity(gpu.MaxSampledTextureCount), features.MaxBindlessSampledTextureCount);
                    }
                    else
                    {
                        Assert.Equal(BindlessTier.None, features.BindlessTier);
                        Assert.Equal(0, features.MaxBindlessSampledTextureCount);
                    }

                    if (GraphicsDevice.Platform == GraphicsPlatform.Direct3D11)
                        Assert.Equal(default, gpu);
                    if (GraphicsDevice.Platform == GraphicsPlatform.Direct3D12)
                        Assert.StartsWith("resource binding tier ", gpu.Detail);

                    Assert.Contains($"BindlessTier: {features.BindlessTier} (GPU: {gpu.Tier}", features.ToString());
                    Assert.Contains($"MaxBindlessSampledTextureCount: {features.MaxBindlessSampledTextureCount} (GPU: {gpu.MaxSampledTextureCount})", features.ToString());
                });
        }
    }

    /// <summary>
    ///   The GPU bindless level from Vulkan feature bits and limits, and from the D3D12 resource binding tier.
    /// </summary>
    public class TestBindlessTierMapping
    {
        private static readonly VulkanDescriptorIndexingSupport AllVulkanFeatures = new(
            ShaderSampledImageArrayDynamicIndexing: true,
            ShaderStorageBufferArrayDynamicIndexing: true,
            RuntimeDescriptorArray: true,
            DescriptorBindingPartiallyBound: true,
            DescriptorBindingVariableDescriptorCount: true,
            DescriptorBindingSampledImageUpdateAfterBind: true,
            DescriptorBindingStorageBufferUpdateAfterBind: true,
            DescriptorBindingUpdateUnusedWhilePending: true,
            ShaderSampledImageArrayNonUniformIndexing: true,
            ShaderStorageBufferArrayNonUniformIndexing: true,
            MaxPerStageDescriptorUpdateAfterBindSampledImages: 1_048_576,
            MaxDescriptorSetUpdateAfterBindSampledImages: 2_097_152,
            MaxPerStageDescriptorUpdateAfterBindStorageBuffers: 1_200_000,
            MaxDescriptorSetUpdateAfterBindStorageBuffers: 1_300_000,
            MaxPerStageUpdateAfterBindResources: 1_500_000);

        [Fact]
        public void VulkanAllFeaturesIsNonUniform()
        {
            var support = GraphicsDeviceFeatures.GetVulkanBindlessSupport(AllVulkanFeatures);
            Assert.Equal(new BindlessSupport(BindlessTier.NonUniform, 1_048_576, 1_200_000, null), support);
        }

        [Fact]
        public void VulkanWithoutNonUniformIndexingIsUniform()
        {
            var support = GraphicsDeviceFeatures.GetVulkanBindlessSupport(AllVulkanFeatures with { ShaderSampledImageArrayNonUniformIndexing = false });
            Assert.Equal(new BindlessSupport(BindlessTier.Uniform, 1_048_576, 1_200_000, "missing shaderSampledImageArrayNonUniformIndexing"), support);

            support = GraphicsDeviceFeatures.GetVulkanBindlessSupport(AllVulkanFeatures with { ShaderStorageBufferArrayNonUniformIndexing = false });
            Assert.Equal(new BindlessSupport(BindlessTier.Uniform, 1_048_576, 1_200_000, "missing shaderStorageBufferArrayNonUniformIndexing"), support);
        }

        [Theory]
        [InlineData("shaderSampledImageArrayDynamicIndexing")]
        [InlineData("shaderStorageBufferArrayDynamicIndexing")]
        [InlineData("runtimeDescriptorArray")]
        [InlineData("descriptorBindingPartiallyBound")]
        [InlineData("descriptorBindingVariableDescriptorCount")]
        [InlineData("descriptorBindingSampledImageUpdateAfterBind")]
        [InlineData("descriptorBindingStorageBufferUpdateAfterBind")]
        [InlineData("descriptorBindingUpdateUnusedWhilePending")]
        public void VulkanWithoutAUniformFeatureIsNone(string feature)
        {
            var input = feature switch
            {
                "shaderSampledImageArrayDynamicIndexing" => AllVulkanFeatures with { ShaderSampledImageArrayDynamicIndexing = false },
                "shaderStorageBufferArrayDynamicIndexing" => AllVulkanFeatures with { ShaderStorageBufferArrayDynamicIndexing = false },
                "runtimeDescriptorArray" => AllVulkanFeatures with { RuntimeDescriptorArray = false },
                "descriptorBindingPartiallyBound" => AllVulkanFeatures with { DescriptorBindingPartiallyBound = false },
                "descriptorBindingVariableDescriptorCount" => AllVulkanFeatures with { DescriptorBindingVariableDescriptorCount = false },
                "descriptorBindingSampledImageUpdateAfterBind" => AllVulkanFeatures with { DescriptorBindingSampledImageUpdateAfterBind = false },
                "descriptorBindingStorageBufferUpdateAfterBind" => AllVulkanFeatures with { DescriptorBindingStorageBufferUpdateAfterBind = false },
                _ => AllVulkanFeatures with { DescriptorBindingUpdateUnusedWhilePending = false },
            };

            Assert.Equal(new BindlessSupport(BindlessTier.None, 0, 0, $"missing {feature}"), GraphicsDeviceFeatures.GetVulkanBindlessSupport(input));

            // Every missing feature is named
            var withoutNonUniform = GraphicsDeviceFeatures.GetVulkanBindlessSupport(input with { ShaderSampledImageArrayNonUniformIndexing = false });
            Assert.Equal(new BindlessSupport(BindlessTier.None, 0, 0, $"missing {feature}, shaderSampledImageArrayNonUniformIndexing"), withoutNonUniform);
        }

        [Fact]
        public void VulkanCountIsTheLowestLimit()
        {
            Assert.Equal(1_000, GraphicsDeviceFeatures.GetVulkanBindlessSupport(AllVulkanFeatures with { MaxDescriptorSetUpdateAfterBindSampledImages = 1_000 }).MaxSampledTextureCount);
            Assert.Equal(2_000, GraphicsDeviceFeatures.GetVulkanBindlessSupport(AllVulkanFeatures with { MaxPerStageUpdateAfterBindResources = 2_000 }).MaxSampledTextureCount);
            Assert.Equal(3_000, GraphicsDeviceFeatures.GetVulkanBindlessSupport(AllVulkanFeatures with { MaxDescriptorSetUpdateAfterBindStorageBuffers = 3_000 }).MaxBufferCount);
            Assert.Equal(2_000, GraphicsDeviceFeatures.GetVulkanBindlessSupport(AllVulkanFeatures with { MaxPerStageUpdateAfterBindResources = 2_000 }).MaxBufferCount);
        }

        [Fact]
        public void VulkanUnlimitedCountIsClamped()
        {
            var support = GraphicsDeviceFeatures.GetVulkanBindlessSupport(AllVulkanFeatures with
            {
                MaxPerStageDescriptorUpdateAfterBindSampledImages = uint.MaxValue,
                MaxDescriptorSetUpdateAfterBindSampledImages = uint.MaxValue,
                MaxPerStageDescriptorUpdateAfterBindStorageBuffers = uint.MaxValue,
                MaxDescriptorSetUpdateAfterBindStorageBuffers = uint.MaxValue,
                MaxPerStageUpdateAfterBindResources = uint.MaxValue,
            });

            Assert.Equal(int.MaxValue, support.MaxSampledTextureCount);
            Assert.Equal(int.MaxValue, support.MaxBufferCount);
        }

        // A quarter of the GPU limit, so both tables and the effect's own resources fit in one pipeline layout
        [Theory]
        [InlineData(1_048_576, 65_536)]
        [InlineData(200_000, 50_000)]
        [InlineData(1_000, 250)]
        [InlineData(0, 0)]
        public void TableCapacityIsAQuarterOfTheLimitAtMost65536(int gpuLimit, int capacity)
        {
            Assert.Equal(capacity, BindlessResources.GetTableCapacity(gpuLimit));
        }

        [Theory]
        [InlineData(1, BindlessTier.None, 0)]
        [InlineData(2, BindlessTier.NonUniform, 1_000_000)]
        [InlineData(3, BindlessTier.NonUniform, 1_000_000)]
        public void D3D12FromResourceBindingTier(int resourceBindingTier, BindlessTier tier, int count)
        {
            var support = GraphicsDeviceFeatures.GetD3D12BindlessSupport(resourceBindingTier);
            Assert.Equal(new BindlessSupport(tier, count, count, $"resource binding tier {resourceBindingTier}"), support);
        }
    }
}
