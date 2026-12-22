// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Games;
using Stride.Graphics;
using Stride.Rendering.Lights;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks the GPU time of surfel GI at 1440p after a long flight, when most living surfels are out of view.</summary>
public class LongFlightBudgetTest : RayTracingGameTestBase
{
    // Longer than a surfel lives out of view, so the pool holds all that a flight can leave behind
    private const int FlightFrames = 700;
    private const int TimedFrames = 120;

    private readonly ITestOutputHelper output;
    private readonly List<SurfelGITimings> timings = [];
    private Entity cameraEntity;
    private RealisticScene content;
    private uint aliveSurfels;
    private uint tracedRays;

    public LongFlightBudgetTest(ITestOutputHelper output)
    {
        this.output = output;
        GraphicsDeviceManager.PreferredBackBufferWidth = 2560;
        GraphicsDeviceManager.PreferredBackBufferHeight = 1440;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    protected override int CheckedFrame => FlightFrames + TimedFrames + 1;

    protected override void SetUpScene()
    {
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        Renderer.ProfilingEnabled = true;
        content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
        cameraEntity = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
        var camera = cameraEntity.Get<CameraComponent>();
        camera.Projection = CameraProjectionMode.Perspective;
        camera.VerticalFieldOfView = 60;
        camera.NearClipPlane = 0.1f;
        camera.FarClipPlane = 120;
    }

    protected override void Update(GameTime gameTime)
    {
        base.Update(gameTime);
        if (cameraEntity is null)
            return;
        // Loops through the hall and the courtyard while it looks around, near walls and far from them
        var t = FrameGameSystem.CurrentFrame / 60f;
        cameraEntity.Transform.Position = new Vector3(5 * MathF.Sin(t * 0.9f), 3.5f + 2 * MathF.Sin(t * 0.7f), 5 - 13 * MathF.Cos(t * 0.6f));
        cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(t * 0.8f, 0.3f * MathF.Sin(t * 1.1f), 0);
        content.Animate(t);
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (FrameGameSystem.CurrentFrame > FlightFrames && Renderer?.LastTimings is { TotalGIMs: > 0 } timing)
            timings.Add(timing);
    }

    protected override void OnCheckedFrame()
    {
        var counters = Renderer.SurfelGI.Counters.GetData<uint>(GraphicsContext.CommandList);
        aliveSurfels = counters[1];
        tracedRays = counters[3];
    }

    [SkippableFact]
    public void SurfelGIStaysInBudgetAfterLongFlight()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "The 1440p flight runs only when STRIDE_TESTS_GPU is set.");
        var game = new LongFlightBudgetTest(output);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.True(game.timings.Count > 0, "Expected GPU timestamp samples.");
        float Mean(Func<SurfelGITimings, float> part) => game.timings.Average(part);
        output.WriteLine($"GPU Timings (long flight, {game.aliveSurfels:N0} surfels alive, {game.tracedRays:N0} rays, {game.timings.Count} samples): avgGI={Mean(t => t.TotalGIMs):F3} ms (Probes={Mean(t => t.ProbesMs):F3}, UpdateGrid={Mean(t => t.SurfelUpdateAndGridMs):F3}, Trace={Mean(t => t.SurfelTraceMs):F3}, IntegrateShare={Mean(t => t.SurfelIntegrateAndShareMs):F3}, Apply={Mean(t => t.SurfelApplyMs):F3})");
        Assert.True(Mean(t => t.TotalGIMs) <= 2.8f, $"Expected average surfel GI <= 2.8 ms after a long flight, got {Mean(t => t.TotalGIMs):F3} ms with {game.aliveSurfels:N0} surfels.");
    }
}
