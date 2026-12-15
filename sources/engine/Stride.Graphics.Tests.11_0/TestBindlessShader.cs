// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Threading.Tasks;

using Xunit;

using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Rendering;
using Stride.Rendering.ComputeEffect;

namespace Stride.Graphics.Tests;

/// <summary>A compute shader reads textures, vertex buffers and structured buffers through bindless indices.</summary>
public class TestBindlessShader : GraphicTestGameBase
{
    private ComputeEffectShader effect;

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(ComputeReadsTexturesAndBuffersThroughBindlessTables);
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        if (GraphicsDevice.Features.BindlessTier < BindlessTier.NonUniform)
            return;

        effect = new ComputeEffectShader(RenderContext.GetShared(Services))
        {
            ShaderSourceName = "BindlessTestShader",
            ThreadNumbers = new Int3(4, 1, 1),
            ThreadGroupCounts = new Int3(1, 1, 1),
        };
        effect.DisposeBy(this);
    }

    private void ComputeReadsTexturesAndBuffersThroughBindlessTables()
    {
        Skip.If(GraphicsDevice.Features.BindlessTier < BindlessTier.NonUniform, "The device has no non-uniform bindless access.");
        var device = GraphicsDevice;
        var commandList = GraphicsContext.CommandList;
        var bindless = device.BindlessResources;

        using var redTexture = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new[] { new Color(255, 0, 0, 255) });
        using var greenTexture = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new[] { new Color(0, 255, 0, 255) });
        using var vertexBuffer = Buffer.New(device, new float[] { 11f, 22f, 33f, 44f }, BufferFlags.VertexBuffer, GraphicsResourceUsage.Default);
        using var rawStructured = Buffer.Structured.New(device, new float[] { 55f, 66f, 77f, 88f });
        using var colorsA = Buffer.Structured.New(device, new Vector4[] { new(0.25f, 0, 0, 1), new(0.5f, 0, 0, 2), new(0.75f, 0, 0, 3), new(1f, 0, 0, 4) });
        using var colorsB = Buffer.Structured.New(device, new Vector4[] { new(0, 0.25f, 0, 5), new(0, 0.5f, 0, 6), new(0, 0.75f, 0, 7), new(0, 1f, 0, 8) });

        var redIndex = bindless.Add(redTexture);
        var greenIndex = bindless.Add(greenTexture);
        var vbIndex = bindless.Add(vertexBuffer);
        var rawIndex = bindless.Add(rawStructured);
        var colorsAIndex = bindless.Add(colorsA);
        var colorsBIndex = bindless.Add(colorsB);
        try
        {
            var indicesData = new[]
            {
                new UInt4((uint)redIndex, (uint)vbIndex, (uint)colorsAIndex, 0),
                new UInt4((uint)greenIndex, (uint)vbIndex, (uint)colorsBIndex, 4),
                new UInt4((uint)redIndex, (uint)rawIndex, (uint)colorsBIndex, 8),
                new UInt4((uint)greenIndex, (uint)rawIndex, (uint)colorsAIndex, 12),
            };
            using var indices = Buffer.Structured.New(device, indicesData);
            using var output = Buffer.Structured.New<Vector4>(device, 4, unorderedAccess: true);
            commandList.ResourceBarrierTransition(redTexture, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(greenTexture, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(output, BarrierLayout.UnorderedAccess);

            effect.Parameters.Set(BindlessTestShaderKeys.Linear, device.SamplerStates.PointClamp);
            effect.Parameters.Set(BindlessTestShaderKeys.Indices, indices);
            effect.Parameters.Set(BindlessTestShaderKeys.Output, output);
            ((RendererBase)effect).Draw(new RenderDrawContext(Services, RenderContext.GetShared(Services), GraphicsContext));

            var values = output.GetData<Vector4>(commandList);
            Assert.Equal(new Vector4(1.25f, 0f, 11f, 1f), values[0]);
            Assert.Equal(new Vector4(0f, 1.5f, 22f, 6f), values[1]);
            Assert.Equal(new Vector4(1f, 0.75f, 77f, 7f), values[2]);
            Assert.Equal(new Vector4(1f, 1f, 88f, 4f), values[3]);
        }
        finally
        {
            bindless.RemoveTexture(redIndex);
            bindless.RemoveTexture(greenIndex);
            bindless.RemoveBuffer(vbIndex);
            bindless.RemoveBuffer(rawIndex);
            bindless.RemoveBuffer(colorsAIndex);
            bindless.RemoveBuffer(colorsBIndex);
        }
    }

    [SkippableFact]
    public void BindlessShaderReadsTexturesAndBuffers()
    {
        RunGameTest(new TestBindlessShader());
    }
}
