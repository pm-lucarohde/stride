// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;
using Xunit;

namespace Stride.Graphics.Tests;

public class TestVulkanShaderCapabilities : BackendTestGameBase
{
    /// <summary>A module declaring a capability whose feature the device left off is refused before vkCreateShaderModule.</summary>
    [SkippableFact]
    public void CapabilitiesWithoutTheirFeatureAreReported()
    {
        PerformTest(game =>
        {
            Skip.IfNot(GraphicsDevice.Platform == GraphicsPlatform.Vulkan, "SPIR-V capabilities are checked by the Vulkan backend.");

#if STRIDE_GRAPHICS_API_VULKAN
            var device = game.GraphicsDevice;
            Assert.Null(device.MissingShaderCapability(Module(1)));
            // Stride never enables non-uniform indexing of storage image arrays
            Assert.NotNull(device.MissingShaderCapability(Module(1, 5309)));
            Assert.Equal((device.Features.RayTracing & RayTracingSupport.Inline) == 0, device.MissingShaderCapability(Module(4472)) is not null);
            Assert.Equal(device.Features.GpuBindless.Tier != BindlessTier.NonUniform, device.MissingShaderCapability(Module(5307)) is not null);
#endif
        });
    }

    // A SPIR-V header, then one OpCapability per value
    private static byte[] Module(params uint[] capabilities)
    {
        var words = new uint[5 + 2 * capabilities.Length];
        words[0] = 0x07230203;
        for (int i = 0; i < capabilities.Length; i++)
        {
            words[5 + 2 * i] = (2u << 16) | 17;
            words[6 + 2 * i] = capabilities[i];
        }
        return MemoryMarshal.AsBytes(words.AsSpan()).ToArray();
    }
}
