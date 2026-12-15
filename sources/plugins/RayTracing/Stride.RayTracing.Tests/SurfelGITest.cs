// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Verifies surfel spawning, tracing, integration, MSAA prepass reading and transform tracking.</summary>
public class SurfelGITest : RayTracingGameTestBase
{
    private static readonly Color3 Sky = new(0.25f, 0.25f, 0.25f);

    private readonly MultisampleCount msaa;
    private readonly bool movePlane;
    private Entity planeEntity;
    private uint[] counters;

    public SurfelGITest() : this(MultisampleCount.None, movePlane: false)
    {
    }

    private SurfelGITest(MultisampleCount msaa, bool movePlane)
    {
        this.msaa = msaa;
        this.movePlane = movePlane;
    }

    protected override int CheckedFrame => 12;

    protected override void SetUpScene()
    {
        Renderer.MSAALevel = msaa;
        var settings = Renderer.GlobalIllumination;
        settings.SurfelsEnabled = true;
        settings.MaxSurfels = 1024;
        settings.SurfelRayBudget = 4096;
        settings.ProbeGridSize = new Int3(4, 4, 12);
        settings.ProbeLevels = 1;
        settings.ProbesPerFrame = 192;
        settings.ProbeHysteresis = 0;

        AddAmbientLight(Sky);
        planeEntity = AddPlane(Vector3.Zero, 1.8f, new ComputeColor(Color4.White));
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });
    }

    protected override void Draw(Games.GameTime gameTime)
    {
        if (movePlane && planeEntity is not null && FrameGameSystem.CurrentFrame is >= 6 and <= 10)
            planeEntity.Transform.Position = new Vector3(0.05f * (FrameGameSystem.CurrentFrame - 5), 0, 0);
        base.Draw(gameTime);
    }

    protected override void OnCheckedFrame()
    {
        counters = Renderer.SurfelGI.Counters.GetData<uint>(GraphicsContext.CommandList);
    }

    [SkippableFact]
    public void SurfelsSpawnTraceAndLightTheScene()
    {
        var game = new SurfelGITest(MultisampleCount.None, movePlane: false);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        // AliveCount > 0 and AllocatedRays > 0, and FreeTop + AliveCount == MaxSurfels
        Assert.NotNull(game.counters);
        var freeTop = game.counters[0];
        var alive = game.counters[1];
        var allocatedRays = game.counters[3];
        Assert.True(alive > 0, $"Expected surfels to spawn, got alive={alive}");
        Assert.True(allocatedRays > 0, $"Expected rays to be traced, got allocatedRays={allocatedRays}");
        Assert.Equal((uint)game.Renderer.SurfelGI.MaxSurfels, freeTop + alive);

        var center = game.Pixel(Size / 2, Size / 2);
        var expectedDirect = Sky.ToLinear().R;
        // Ambient + surfel GI under open sky should roughly double the white plane brightness
        Assert.InRange(center.R / expectedDirect, 1.5f, 2.5f);
    }

    [SkippableFact]
    public void SurfelsWorkWithMultisamplePrepassAndMovingGeometry()
    {
        var game = new SurfelGITest(MultisampleCount.X4, movePlane: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.NotNull(game.counters);
        var freeTop = game.counters[0];
        var alive = game.counters[1];
        Assert.True(alive > 0, $"Expected surfels alive under MSAA+motion, got alive={alive}");
        Assert.Equal((uint)game.Renderer.SurfelGI.MaxSurfels, freeTop + alive);

        var center = game.Pixel(Size / 2, Size / 2);
        var expectedDirect = Sky.ToLinear().R;
        Assert.InRange(center.R / expectedDirect, 1.5f, 2.5f);
    }
}
