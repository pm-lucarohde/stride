// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Materials;
using Stride.Rendering.ProceduralModels;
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
    private readonly bool withCube;
    private Int4[] states;
    private Vector4[] irradiance;
    private int atlasWidth;

    public ProbeClipmapTest() : this(false)
    {
    }

    private ProbeClipmapTest(bool withFloor, bool withCube = false)
    {
        this.withFloor = withFloor;
        this.withCube = withCube;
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
        // A black floor below every probe, which sits between y = -1.5 and 1.5
        if (withFloor)
            AddPlane(new Vector3(0, -2.5f, 0), 1000, new ComputeColor(new Color4(0, 0, 0, 1)), Graphics.GeometricPrimitives.NormalDirection.UpY);
        // A closed cube around the probe of cell (0, 0, 5), at (0.5, 0.5, 5.5) in front of the camera, and no other
        if (withCube)
        {
            var material = Material.New(GraphicsDevice, new MaterialDescriptor
            {
                Attributes = { Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(Color4.White)), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
            });
            var cube = new CubeProceduralModel { Size = new Vector3(0.6f), MaterialInstance = { Material = material } };
            TestScene.Entities.Add(new Entity(position: new Vector3(0.5f, 0.5f, 5.5f)) { new ModelComponent(new ProceduralModelDescriptor(cube).GenerateModel(Services)) });
        }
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

        Assert.All(game.states, state => Assert.True(state.W >= 1));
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

    [SkippableFact]
    public void ProbesInsideGeometryAreLeftOut()
    {
        var game = new ProbeClipmapTest(withFloor: false, withCube: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(-1, game.states.Single(state => state.X == 0 && state.Y == 0 && state.Z == 5).W);
        Assert.All(game.states.Where(state => state.X != 0 || state.Y != 0 || state.Z != 5), state => Assert.True(state.W >= 1));
    }

    // Probe tiles go 128 to a row; x and y count the border
    private Vector4 Texel(int probe, int x, int y)
        => irradiance[((probe / 128) * Tile + y) * atlasWidth + (probe % 128) * Tile + x];
}
