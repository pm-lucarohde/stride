// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests
{
    /// <summary>
    ///   Vulkan and Direct3D 12 expose the hardware ray tracing models the GPU supports; the device log shows the GPU level next to the fields.
    /// </summary>
    public class TestRayTracingSupport : GameTestBase
    {
        [SkippableFact]
        public void BackendReportsWhatShadersCanUse()
        {
            PerformTest(
                game =>
                {
                    var features = game.GraphicsDevice.Features;
                    var gpu = features.GpuRayTracing;
                    var expected = GraphicsDevice.Platform is GraphicsPlatform.Vulkan or GraphicsPlatform.Direct3D12 ? gpu.Support : RayTracingSupport.None;
                    var expectedDepth = (expected & RayTracingSupport.Pipeline) != 0 ? gpu.MaxRecursionDepth : 0;
                    Assert.Equal(expected, features.RayTracing);
                    Assert.Equal(expectedDepth, features.MaxRayRecursionDepth);

                    Assert.Equal((gpu.Support & RayTracingSupport.Pipeline) == 0, gpu.MaxRecursionDepth == 0);
                    if (GraphicsDevice.Platform == GraphicsPlatform.Direct3D11)
                        Assert.Equal(default, gpu);
                    if (GraphicsDevice.Platform == GraphicsPlatform.Direct3D12)
                        Assert.StartsWith("raytracing tier ", gpu.Detail);

                    Assert.Contains($"RayTracing: {expected} (GPU: {gpu.Support}", features.ToString());
                    Assert.Contains($"MaxRayRecursionDepth: {expectedDepth} (GPU: {gpu.MaxRecursionDepth})", features.ToString());
                });
        }
    }

    /// <summary>
    ///   The GPU ray tracing level from Vulkan extensions, features and limits, and from the D3D12 raytracing tier.
    /// </summary>
    public class TestRayTracingSupportMapping
    {
        private static readonly VulkanRayTracingSupport AllVulkan = new(
            AccelerationStructureExtension: true,
            DeferredHostOperationsExtension: true,
            RayQueryExtension: true,
            RayTracingPipelineExtension: true,
            AccelerationStructure: true,
            BufferDeviceAddress: true,
            RayQuery: true,
            RayTracingPipeline: true,
            MaxRayRecursionDepth: 31);

        [Fact]
        public void VulkanWithEverythingHasBothModels()
        {
            var support = GraphicsDeviceFeatures.GetVulkanRayTracingSupport(AllVulkan);

            Assert.Equal(new RayTracingCapabilities(RayTracingSupport.Inline | RayTracingSupport.Pipeline, 31, null), support);
        }

        [Fact]
        public void VulkanRayQueryWithoutPipelineIsInline()
        {
            var support = GraphicsDeviceFeatures.GetVulkanRayTracingSupport(AllVulkan with { RayTracingPipelineExtension = false, RayTracingPipeline = false });

            Assert.Equal(new RayTracingCapabilities(RayTracingSupport.Inline, 0, "missing VK_KHR_ray_tracing_pipeline"), support);
        }

        [Fact]
        public void VulkanPipelineWithoutRayQueryIsPipeline()
        {
            var support = GraphicsDeviceFeatures.GetVulkanRayTracingSupport(AllVulkan with { RayQuery = false });

            Assert.Equal(new RayTracingCapabilities(RayTracingSupport.Pipeline, 31, "missing rayQuery"), support);
        }

        [Theory]
        [InlineData("VK_KHR_acceleration_structure")]
        [InlineData("VK_KHR_deferred_host_operations")]
        [InlineData("accelerationStructure")]
        [InlineData("bufferDeviceAddress")]
        public void VulkanWithoutAccelerationStructuresIsNone(string missing)
        {
            var input = missing switch
            {
                "VK_KHR_acceleration_structure" => AllVulkan with { AccelerationStructureExtension = false },
                "VK_KHR_deferred_host_operations" => AllVulkan with { DeferredHostOperationsExtension = false },
                "accelerationStructure" => AllVulkan with { AccelerationStructure = false },
                _ => AllVulkan with { BufferDeviceAddress = false },
            };

            Assert.Equal(new RayTracingCapabilities(RayTracingSupport.None, 0, $"missing {missing}"), GraphicsDeviceFeatures.GetVulkanRayTracingSupport(input));
        }

        [Fact]
        public void VulkanNamesEveryMissingPart()
        {
            var support = GraphicsDeviceFeatures.GetVulkanRayTracingSupport(default);

            Assert.Equal(RayTracingSupport.None, support.Support);
            Assert.Equal("missing VK_KHR_acceleration_structure, VK_KHR_deferred_host_operations, accelerationStructure, bufferDeviceAddress, VK_KHR_ray_query, VK_KHR_ray_tracing_pipeline", support.Detail);
        }

        [Fact]
        public void VulkanUnlimitedRecursionIsClamped()
        {
            Assert.Equal(int.MaxValue, GraphicsDeviceFeatures.GetVulkanRayTracingSupport(AllVulkan with { MaxRayRecursionDepth = uint.MaxValue }).MaxRecursionDepth);
        }

        [Theory]
        [InlineData(0, RayTracingSupport.None, 0, "raytracing tier not supported")]
        [InlineData(10, RayTracingSupport.Pipeline, 31, "raytracing tier 1.0")]
        [InlineData(11, RayTracingSupport.Inline | RayTracingSupport.Pipeline, 31, "raytracing tier 1.1")]
        [InlineData(12, RayTracingSupport.Inline | RayTracingSupport.Pipeline, 31, "raytracing tier 1.2")]
        public void D3D12FromRaytracingTier(int raytracingTier, RayTracingSupport expected, int recursion, string detail)
        {
            Assert.Equal(new RayTracingCapabilities(expected, recursion, detail), GraphicsDeviceFeatures.GetD3D12RayTracingSupport(raytracingTier));
        }
    }
}
