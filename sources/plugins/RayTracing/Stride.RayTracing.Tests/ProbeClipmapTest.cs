// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Updates every probe of a small clipmap under an ambient sky and reads their irradiance tiles back.</summary>
public class ProbeClipmapTest : RayTracingGameTestBase
{
    private const int Tile = 6;
    private static readonly Color3 Sky = new(0.5f, 0.25f, 1);
    // Light colors are sRGB and the game renders in linear space
    private static readonly Color3 LinearSky = Sky.ToLinear();

    private readonly bool withFloor;
    private Int4[] states;
    private Vector4[] irradiance;
    private int atlasWidth;

    public ProbeClipmapTest() : this(false)
    {
    }

    private ProbeClipmapTest(bool withFloor)
    {
        this.withFloor = withFloor;
    }

    protected override void SetUpScene()
    {
        // 64 probes, all updated each frame and replaced by their new rays
        var settings = Renderer.GlobalIllumination;
        settings.ProbeGridSize = new Int3(4, 4, 4);
        settings.ProbeLevels = 1;
        settings.ProbesPerFrame = 64;
        settings.ProbeHysteresis = 0;
        AddAmbientLight(Sky);
        // A black floor below every probe, which sits between y = -2 and 1
        if (withFloor)
            AddPlane(new Vector3(0, -2.5f, 0), 1000, new ComputeColor(new Color4(0, 0, 0, 1)), Graphics.GeometricPrimitives.NormalDirection.UpY);
    }

    protected override void OnCheckedFrame()
    {
        var clipmap = Renderer.Clipmap;
        states = clipmap.States.GetData<Int4>(GraphicsContext.CommandList);
        using var image = clipmap.Irradiance.GetDataAsImage(GraphicsContext.CommandList);
        atlasWidth = image.Description.Width;
        irradiance = Array.ConvertAll(image.PixelBuffer[0].GetPixels<Half4>(), h => (Vector4)h);
    }

    [SkippableFact]
    public void ProbesUnderAnOpenSkyGatherItsRadiance()
    {
        var game = new ProbeClipmapTest();
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.All(game.states, state => Assert.Equal(1, state.W));
        for (int probe = 0; probe < 64; probe++)
        {
            for (int y = 1; y < Tile - 1; y++)
            {
                for (int x = 1; x < Tile - 1; x++)
                {
                    var texel = game.Texel(probe, x, y);
                    Assert.Equal(LinearSky.R, texel.X, 0.01f);
                    Assert.Equal(LinearSky.G, texel.Y, 0.01f);
                    Assert.Equal(LinearSky.B, texel.Z, 0.01f);
                }
            }
        }
    }

    [SkippableFact]
    public void ProbesAboveABlackFloorSeeTheSkyOnlyAboveThem()
    {
        var game = new ProbeClipmapTest(withFloor: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        // Interior texel (2, 3) looks mostly up (+Y), texel (2, 0) mostly down
        for (int probe = 0; probe < 64; probe++)
        {
            Assert.InRange(game.Texel(probe, 1 + 2, 1 + 3).Z, 0.6f, 1.01f);
            Assert.InRange(game.Texel(probe, 1 + 2, 1 + 0).Z, 0, 0.1f);
        }
    }

    // Probe tiles go 128 to a row; x and y count the border
    private Vector4 Texel(int probe, int x, int y)
        => irradiance[((probe / 128) * Tile + y) * atlasWidth + (probe % 128) * Tile + x];
}
