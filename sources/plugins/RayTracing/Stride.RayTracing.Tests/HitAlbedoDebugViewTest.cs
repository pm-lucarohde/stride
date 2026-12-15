// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Traces camera rays through the ray tracing scene and reads the albedo of the hits back from the view.</summary>
public class HitAlbedoDebugViewTest : RayTracingGameTestBase
{
    private static readonly Color4 MissColor = new(0, 1, 0, 1);

    private readonly bool textured;
    private Texture checker;
    private int instanceCount;
    private (int Total, int Compacted, int Waiting) bottomLevelCount;

    public HitAlbedoDebugViewTest() : this(false)
    {
    }

    private HitAlbedoDebugViewTest(bool textured)
    {
        this.textured = textured;
    }

    protected override void SetUpScene()
    {
        Renderer.DebugView = RayTracingDebugView.HitAlbedo;
        Renderer.DebugMissColor = MissColor;
        Renderer.GlobalIllumination.Enabled = false;

        // A unit plane facing the camera covers the middle half of the view
        IComputeColor albedo = new ComputeColor(new Color4(1, 0, 0, 1));
        if (textured)
        {
            // Left half red, right half blue, wide enough that linear filtering keeps both away from the middle
            var texels = Enumerable.Range(0, 8).Select(i => i < 4 ? new Color(255, 0, 0, 255) : new Color(0, 0, 255, 255)).ToArray();
            checker = Texture.New2D(GraphicsDevice, texels.Length, 1, PixelFormat.R8G8B8A8_UNorm, texels);
            albedo = new ComputeTextureColor(checker);
        }
        // A second plane of the same model hides behind the first and shares its bottom level
        var front = AddPlane(Vector3.Zero, 1, albedo);
        TestScene.Entities.Add(new Entity(position: new Vector3(0, 0, -1)) { new ModelComponent(front.Get<ModelComponent>().Model) });
    }

    protected override void OnCheckedFrame()
    {
        // The checked frame is late enough for the compacted sizes to be read back
        instanceCount = Renderer.Scene.InstanceCount;
        bottomLevelCount = Renderer.Scene.BottomLevelCount;
    }

    protected override void Destroy()
    {
        checker?.Dispose();
        base.Destroy();
    }

    [SkippableFact]
    public void HitsShowTheMaterialColorAndMissesTheMissColor()
    {
        var game = new HitAlbedoDebugViewTest();
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(2, game.instanceCount);
        Assert.Equal(1, game.bottomLevelCount.Total);
        Assert.Equal(0, game.bottomLevelCount.Waiting);
        AssertDominant(game.Pixel(Size / 2, Size / 2), 0);
        AssertDominant(game.Pixel(2, 2), 1);
    }

    [SkippableFact]
    public void HitsSampleTheAlbedoTextureAtTheirTextureCoordinates()
    {
        var game = new HitAlbedoDebugViewTest(textured: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        AssertDominant(game.Pixel(Size / 2 - 8, Size / 2), 0);
        AssertDominant(game.Pixel(Size / 2 + 8, Size / 2), 2);
        AssertDominant(game.Pixel(Size - 3, Size / 2), 1);
    }

    private static void AssertDominant(Color4 color, int channel)
    {
        var values = new[] { color.R, color.G, color.B };
        Assert.True(values[channel] > 0.8f && values.Where((_, i) => i != channel).All(v => v < 0.05f), $"Expected channel {channel} to dominate in {color}.");
    }
}
