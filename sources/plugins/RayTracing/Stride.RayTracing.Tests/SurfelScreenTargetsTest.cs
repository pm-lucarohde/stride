// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Mathematics;
using Stride.Rendering.Materials.ComputeColors;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks that views of different sizes drawn by one renderer each get quarter-rate indirect textures for their own size.</summary>
public class SurfelScreenTargetsTest : RayTracingGameTestBase
{
    private (int Width, int Height) large;
    private (int Width, int Height) small;
    private (int Width, int Height) largeAgain;
    private bool smallReleased;
    private bool eyeSharesItsLightingView;

    protected override void SetUpScene()
    {
        AddPlane(Vector3.Zero, 1, new ComputeColor(Color4.White));
    }

    protected override void OnCheckedFrame()
    {
        var pipeline = Renderer.SurfelGI;
        var viewA = new RenderView();
        var viewB = new RenderView();
        pipeline.EnsureScreenTargets(viewA, 96, 64, 100);
        pipeline.EnsureScreenTargets(viewB, 32, 16, 100);
        large = Size(pipeline.IndirectDiffuse(viewA));
        small = Size(pipeline.IndirectDiffuse(viewB));
        largeAgain = Size(pipeline.IndirectDiffuse(viewA));
        // A stereo eye takes the textures of the view it is lit from
        var eye = new RenderView { LightingView = viewA };
        eyeSharesItsLightingView = pipeline.IndirectDiffuse(eye) == pipeline.IndirectDiffuse(viewA);

        // View B stops drawing: its textures go a few frames later
        for (var frame = 101; frame < 105; frame++)
            pipeline.EnsureScreenTargets(viewA, 96, 64, frame);
        smallReleased = pipeline.IndirectDiffuse(viewB) is null;
    }

    private static (int, int) Size(Graphics.Texture texture) => texture is null ? (0, 0) : (texture.Width, texture.Height);

    [SkippableFact]
    public void ViewsOfDifferentSizesKeepTheirOwnIndirectTextures()
    {
        var game = new SurfelScreenTargetsTest();
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal((48, 32), game.large);
        Assert.Equal((16, 8), game.small);
        Assert.Equal((48, 32), game.largeAgain);
        Assert.True(game.smallReleased, "The textures of a view that stopped drawing stay.");
        Assert.True(game.eyeSharesItsLightingView, "A stereo eye does not find the textures of its lighting view.");
    }
}
