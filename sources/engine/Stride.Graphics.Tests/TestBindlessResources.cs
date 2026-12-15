// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   The bindless tables of a device: capacities, what they accept, and indices reused only once their frame is done.
/// </summary>
public class TestBindlessResources : GameTestBase
{
    [SkippableFact]
    public void TablesHaveTheCapacitiesTheFeaturesReport()
    {
        PerformTest(
            game =>
            {
                var device = game.GraphicsDevice;
                Skip.If(device.Features.BindlessTier == BindlessTier.None, "The device has no bindless access.");

                var bindless = device.BindlessResources;
                Assert.Same(bindless, device.BindlessResources);
                Assert.Equal(device.Features.MaxBindlessSampledTextureCount, bindless.TextureCapacity);
                Assert.Equal(BindlessResources.GetTableCapacity(device.Features.GpuBindless.MaxBufferCount), bindless.BufferCapacity);
                Assert.True(bindless.TextureCapacity > 0 && bindless.BufferCapacity > 0);
            });
    }

    [SkippableFact]
    public void RemovedIndicesAreReusedOnceTheirFrameIsDone()
    {
        PerformTest(
            game =>
            {
                var device = game.GraphicsDevice;
                Skip.If(device.Features.BindlessTier == BindlessTier.None, "The device has no bindless access.");
                var bindless = device.BindlessResources;

                using var texture = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new byte[] { 1, 2, 3, 4 });
                using var buffer = Buffer.Raw.New(device, new uint[] { 1, 2 });
                var first = bindless.Add(texture);
                var second = bindless.Add(texture);
                Assert.NotEqual(first, second);

                // The frame being recorded can still read the removed entry
                bindless.RemoveTexture(first);
                var third = bindless.Add(texture);
                Assert.NotEqual(first, third);
                bindless.ReleaseRemovedIndices(ulong.MaxValue);
                Assert.Equal(first, bindless.Add(texture));

                var bufferIndex = bindless.Add(buffer);
                bindless.RemoveBuffer(bufferIndex);
                Assert.Throws<ArgumentOutOfRangeException>(() => bindless.RemoveBuffer(bufferIndex));
                Assert.Throws<ArgumentOutOfRangeException>(() => bindless.RemoveTexture(-1));

                foreach (var index in new[] { first, second, third })
                    bindless.RemoveTexture(index);
            });
    }

    [SkippableFact]
    public void TablesHoldReadOnlyResourcesOnly()
    {
        PerformTest(
            game =>
            {
                var device = game.GraphicsDevice;
                Skip.If(device.Features.BindlessTier == BindlessTier.None, "The device has no bindless access.");
                var bindless = device.BindlessResources;

                using var renderTargetOnly = Texture.New2D(device, 4, 4, PixelFormat.R8G8B8A8_UNorm, TextureFlags.RenderTarget);
                using var staging = Texture.New2D(device, 4, 4, PixelFormat.R8G8B8A8_UNorm, TextureFlags.None, usage: GraphicsResourceUsage.Staging);
                using var dynamicVertices = Buffer.Vertex.New(device, 64, GraphicsResourceUsage.Dynamic);
                using var constants = Buffer.Constant.New(device, 64);

                Assert.Throws<ArgumentNullException>(() => bindless.Add((Texture)null));
                Assert.Throws<ArgumentException>(() => bindless.Add(renderTargetOnly));
                Assert.Throws<ArgumentException>(() => bindless.Add(staging));
                Assert.Throws<ArgumentException>(() => bindless.Add(dynamicVertices));
                Assert.Throws<ArgumentException>(() => bindless.Add(constants));

                // Vertex and index buffers are storage buffers on these devices, so shaders can read meshes
                using var vertices = Buffer.Vertex.New(device, new float[] { 1, 2, 3 }, GraphicsResourceUsage.Default);
                bindless.RemoveBuffer(bindless.Add(vertices));
            });
    }

    [SkippableFact]
    public void DevicesWithoutBindlessThrowNotSupported()
    {
        PerformTest(
            game =>
            {
                var device = game.GraphicsDevice;
                Skip.IfNot(device.Features.BindlessTier == BindlessTier.None, "The device has bindless access.");

                Assert.Throws<NotSupportedException>(() => device.BindlessResources);
            });
    }
}
