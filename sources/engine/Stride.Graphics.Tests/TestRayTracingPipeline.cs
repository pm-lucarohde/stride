// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>Validation and error paths of <see cref="RayTracingPipelineState"/>, <see cref="ShaderBindingTable"/> and <see cref="CommandList.DispatchRays(ShaderBindingTable, int, int, int)"/>.</summary>
public class TestRayTracingPipeline : GameTestBase
{
    [SkippableFact]
    public void InvalidPipelineDescriptionsThrow()
    {
        PerformTest(
            game =>
            {
                var device = game.GraphicsDevice;
                Skip.IfNot(device.Features.RayTracing.HasFlag(RayTracingSupport.Pipeline), "The device has no ray tracing pipelines.");

                var empty = new RayTracingPipelineStateDescription();
                Assert.Throws<ArgumentException>(() => RayTracingPipelineState.New(device, in empty));
                Assert.Throws<ArgumentNullException>(() => ShaderBindingTable.New(device, null, new ShaderBindingTableDescription()));
                Assert.Throws<ArgumentNullException>(() => game.GraphicsContext.CommandList.SetRayTracingPipelineState(null));
                Assert.Throws<ArgumentNullException>(() => game.GraphicsContext.CommandList.DispatchRays(null, 1));
            });
    }

    [Fact]
    public void ShaderBindingTableRecordCopiesStructBytes()
    {
        var tint = new Vector4(1, 2, 3, 4);
        var record = ShaderBindingTableRecord.From(3, in tint);
        Assert.Equal(3, record.GroupIndex);
        Assert.Equal(16, record.InlineData.Length);
        Assert.Equal(tint, System.Runtime.InteropServices.MemoryMarshal.Read<Vector4>(record.InlineData.Span));
    }

    [SkippableFact]
    public void DevicesWithoutRayTracingPipelineThrowNotSupported()
    {
        PerformTest(
            game =>
            {
                var device = game.GraphicsDevice;
                Skip.If(device.Features.RayTracing.HasFlag(RayTracingSupport.Pipeline), "The device has ray tracing pipelines.");

                var desc = new RayTracingPipelineStateDescription();
                Assert.Throws<NotSupportedException>(() => RayTracingPipelineState.New(device, in desc));
                Assert.Throws<NotSupportedException>(() => ShaderBindingTable.New(device, null, new ShaderBindingTableDescription()));
                Assert.Throws<NotSupportedException>(() => game.GraphicsContext.CommandList.SetRayTracingPipelineState(null));
                Assert.Throws<NotSupportedException>(() => game.GraphicsContext.CommandList.DispatchRays(null, 1));
                Assert.Throws<NotSupportedException>(() => game.GraphicsContext.CommandList.DispatchRays(null, (Buffer)null));
            });
    }
}
