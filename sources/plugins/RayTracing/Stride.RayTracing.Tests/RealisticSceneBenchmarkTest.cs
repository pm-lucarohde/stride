// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Graphics;
using Stride.Rendering.Colors;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;
using Xunit.Abstractions;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Realistic indoor/outdoor 1440p test scene measuring A/B frame times, GPU timestamps, memory and per-frame allocations.</summary>
public class RealisticSceneBenchmarkTest : RayTracingGameTestBase
{
    // Phase B replays the frames of phase A with the switched feature on, so both time the same stretch of the tour
    private const int PhaseAWarmupStart = 25;
    private const int PhaseAWarmupEnd = 45;
    private const int PhaseAEnd = 75;
    private const int PhaseBStart = PhaseAEnd + 1;
    private const int PhaseBWarmupEnd = PhaseBStart + (PhaseAWarmupEnd - PhaseAWarmupStart);
    private const int PhaseBEnd = PhaseBStart + (PhaseAEnd - PhaseAWarmupStart);

    private readonly ITestOutputHelper output;
    private readonly MultisampleCount msaa;
    private readonly AbSwitch ab;
    private Entity cameraEntity;
    private long lastFrameTimestamp;
    private long lastFrameAllocatedBytes;
    private double sumFrameMsOff;
    private int countFrameOff;
    private long sumAllocOff;
    private double sumFrameMsOn;
    private int countFrameOn;
    private long sumAllocOn;
    private float sumTotalGIMs;
    private int timingSamples;
    private SurfelGITimings bestTimings;
    private SurfelGITimings sumTimings;
    private SurfelGIMemoryReport memoryReport;
    private RealisticScene content;
    private uint aliveSurfels;
    private uint gridEntries;
    private int gridCapacity;

    public RealisticSceneBenchmarkTest(ITestOutputHelper output) : this(output, MultisampleCount.None, AbSwitch.GlobalIllumination)
    {
    }

    private RealisticSceneBenchmarkTest(ITestOutputHelper output, MultisampleCount msaa, AbSwitch ab)
    {
        this.output = output;
        this.msaa = msaa;
        this.ab = ab;
        GraphicsDeviceManager.PreferredBackBufferWidth = 2560;
        GraphicsDeviceManager.PreferredBackBufferHeight = 1440;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    /// <summary>What phase A turns off and phase B turns on; with GI switched, the shadows stay on shadow maps.</summary>
    private enum AbSwitch
    {
        None,
        GlobalIllumination,
        RayTracedShadows,
    }

    private bool runAbBenchmark => ab != AbSwitch.None;

    // The back buffer read-back of the checked frame stays out of the timed frames
    protected override int CheckedFrame => runAbBenchmark ? PhaseBEnd + 1 : 32;

    protected override void SetUpScene()
    {
        Renderer.MSAALevel = msaa;
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        Renderer.GlobalIllumination.SurfelsEnabled = true;
        Renderer.GlobalIllumination.Enabled = true;
        Renderer.ProfilingEnabled = true;

        foreach (var entity in TestScene.Entities)
        {
            if (entity.Get<CameraComponent>() is { } cam)
            {
                cameraEntity = entity;
                cam.Projection = CameraProjectionMode.Perspective;
                cam.VerticalFieldOfView = 60;
                cam.NearClipPlane = 0.1f;
                cam.FarClipPlane = 120;
                entity.Transform.Position = new Vector3(0, 3.0f, 15.0f);
            }
        }

        content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
    }

    protected override void Draw(Games.GameTime gameTime)
    {
        var f = FrameGameSystem.CurrentFrame;
        if (runAbBenchmark && Renderer is not null)
        {
            if (f == PhaseAWarmupStart || f == PhaseBStart)
            {
                var on = f == PhaseBStart;
                if (ab == AbSwitch.GlobalIllumination)
                    Renderer.GlobalIllumination.Enabled = on;
                else
                    Renderer.Shadows.Enabled = on;
            }
        }

        // Deterministic camera tour and animation repeated identically across both measured A/B phases
        var phaseFrame = runAbBenchmark
            ? (f < PhaseBStart ? Math.Max(0, f - PhaseAWarmupStart) : f - PhaseBStart)
            : f;
        var t = phaseFrame * 0.04f;
        if (cameraEntity is not null)
        {
            cameraEntity.Transform.Position = new Vector3(MathF.Sin(t * 0.7f) * 3.5f, 2.8f + MathF.Sin(t * 0.5f) * 0.5f, 14.5f - phaseFrame * 0.14f);
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(MathF.Sin(t * 0.5f) * 0.2f, -0.1f, 0);
        }
        content?.Animate(t);

        var startTs = Stopwatch.GetTimestamp();
        var startAlloc = GC.GetAllocatedBytesForCurrentThread();
        base.Draw(gameTime);
        var elapsedMs = (Stopwatch.GetTimestamp() - startTs) * 1000.0 / Stopwatch.Frequency;
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - startAlloc;
        lastFrameTimestamp = startTs;
        lastFrameAllocatedBytes = allocBytes;

        if (runAbBenchmark)
        {
            if (f > PhaseAWarmupEnd && f <= PhaseAEnd)
            {
                sumFrameMsOff += elapsedMs;
                sumAllocOff += allocBytes;
                countFrameOff++;
            }
            else if (f > PhaseBWarmupEnd && f <= PhaseBEnd)
            {
                sumFrameMsOn += elapsedMs;
                sumAllocOn += allocBytes;
                countFrameOn++;
                RecordTimingsSample();
            }
        }
        else if (f >= 16)
        {
            RecordTimingsSample();
        }
    }

    private void RecordTimingsSample()
    {
        if (Renderer is null)
            return;
        var tm = Renderer.LastTimings;
        if (tm.TotalGIMs <= 0)
            return;
        sumTotalGIMs += tm.TotalGIMs;
        sumTimings = new SurfelGITimings(
            sumTimings.SceneUpdateMs + tm.SceneUpdateMs,
            sumTimings.PrepassMs + tm.PrepassMs,
            sumTimings.ProbesMs + tm.ProbesMs,
            sumTimings.SurfelUpdateAndGridMs + tm.SurfelUpdateAndGridMs,
            sumTimings.SurfelTraceMs + tm.SurfelTraceMs,
            sumTimings.SurfelIntegrateAndShareMs + tm.SurfelIntegrateAndShareMs,
            sumTimings.SurfelApplyMs + tm.SurfelApplyMs);
        timingSamples++;
        if (bestTimings.TotalGIMs == 0 || tm.TotalGIMs < bestTimings.TotalGIMs)
            bestTimings = tm;
    }

    protected override void OnCheckedFrame()
    {
        memoryReport = Renderer.GetMemoryReport();

        // Counters 1 and 4 of SurfelCommon: the surfels alive and the grid entries the frame asked for
        var counters = Renderer.SurfelGI.Counters.GetData<uint>(GraphicsContext.CommandList);
        aliveSurfels = counters[1];
        gridEntries = counters[4];
        gridCapacity = Renderer.SurfelGI.MaxGridEntries;
    }

    [SkippableFact]
    public void Realistic1440pSceneMeetsGpuBudgetMemoryAndAllocations()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "1440p GPU benchmark runs only when STRIDE_TESTS_GPU is set.");
        var game = new RealisticSceneBenchmarkTest(output, MultisampleCount.None, AbSwitch.GlobalIllumination);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var m = game.memoryReport;
        var fixedMb = m.TotalFixedBytes / (1024.0 * 1024.0);
        var avgMsOff = game.sumFrameMsOff / Math.Max(1, game.countFrameOff);
        var avgMsOn = game.sumFrameMsOn / Math.Max(1, game.countFrameOn);
        var allocOff = game.sumAllocOff / Math.Max(1, game.countFrameOff);
        var allocOn = game.sumAllocOn / Math.Max(1, game.countFrameOn);
        var allocDelta = allocOn - allocOff;
        var n = Math.Max(1, game.timingSamples);
        var avgGiMs = game.sumTotalGIMs / n;
        var b = game.bestTimings;

        output.WriteLine($"Scene: {game.content.TotalInstances} instances, {game.content.TotalTriangles:N0} triangles, 4 skinned (2 off-screen), 24 alpha-cutout plants, 32 local lights + shadowed sun");
        output.WriteLine($"A/B CPU+GPU Frame (1440p Medium): GI OFF={avgMsOff:F3} ms ({allocOff:N0} B/frame), GI ON={avgMsOn:F3} ms ({allocOn:N0} B/frame), delta={avgMsOn - avgMsOff:+0.000;-0.000} ms, allocDelta={allocDelta:+#,0;-#,0;0} B/frame");
        output.WriteLine($"Memory (1440p Medium): Fixed={fixedMb:F2} MB (Probes={m.ProbesBytes / 1048576.0:F1}, Surfels={m.SurfelsBytes / 1048576.0:F1}, Grid={m.GridBytes / 1048576.0:F1}, Rays={m.RaysBytes / 1048576.0:F1}, Prepass={m.PrepassBytes / 1048576.0:F1}, Indirect={m.IndirectBytes / 1048576.0:F1}) | AS={m.AccelerationStructuresBytes / 1048576.0:F2} MB, Aux={m.ScratchAndTablesBytes / 1048576.0:F2} MB");
        output.WriteLine($"GPU Timings ({game.timingSamples} samples): avgGI={avgGiMs:F3} ms (Probes={game.sumTimings.ProbesMs / n:F3}, UpdateGrid={game.sumTimings.SurfelUpdateAndGridMs / n:F3}, Trace={game.sumTimings.SurfelTraceMs / n:F3}, IntegrateShare={game.sumTimings.SurfelIntegrateAndShareMs / n:F3}, Apply={game.sumTimings.SurfelApplyMs / n:F3}) | bestGI={b.TotalGIMs:F3} ms | Scene={game.sumTimings.SceneUpdateMs / n:F3} ms, Prepass+Shadow={game.sumTimings.PrepassMs / n:F3} ms");

        Assert.True(game.content.TotalTriangles >= 50_000, $"Expected realistic triangle count >= 50k, got {game.content.TotalTriangles}");
        Assert.True(m.TotalFixedBytes < 128L * 1024 * 1024, $"Expected fixed memory < 128 MB at 1440p, got {fixedMb:F2} MB");
        Assert.True(game.timingSamples > 0, "Expected GPU timestamp samples.");
        Assert.True(avgGiMs <= 2.8f, $"Expected realistic 1440p average Surfel GI <= 2.8 ms, got avg={avgGiMs:F3} ms, best={b.TotalGIMs:F3} ms");
        output.WriteLine($"Surfels: {game.aliveSurfels:N0} alive, grid entries {game.gridEntries:N0} of {game.gridCapacity:N0}");
        Assert.True(game.gridEntries <= game.gridCapacity, $"The surfel grid overflowed: {game.gridEntries:N0} entries for {game.gridCapacity:N0}");
        Assert.True(allocDelta <= 4096, $"Expected steady-state GI allocation delta <= 4 KB/frame, got {allocDelta:N0} B/frame");
    }

    [SkippableFact]
    public void Realistic1440pSceneRunsWithMsaaX4()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "1440p MSAA benchmark runs only when STRIDE_TESTS_GPU is set.");
        var game = new RealisticSceneBenchmarkTest(output, MultisampleCount.X4, AbSwitch.None);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var m = game.memoryReport;
        var n = Math.Max(1, game.timingSamples);
        var avgGiMs = game.sumTotalGIMs / n;
        output.WriteLine($"MSAA X4 (1440p Medium): Prepass={m.PrepassBytes / 1048576.0:F1} MB, Fixed={m.TotalFixedBytes / 1048576.0:F2} MB, avgGI={avgGiMs:F3} ms, bestGI={game.bestTimings.TotalGIMs:F3} ms");
        Assert.True(game.timingSamples > 0, "Expected GPU timestamp samples under MSAA X4.");
    }

    [SkippableFact]
    public void Realistic1440pRayTracedShadowsAgainstShadowMaps()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "1440p shadow benchmark runs only when STRIDE_TESTS_GPU is set.");
        var game = new RealisticSceneBenchmarkTest(output, MultisampleCount.None, AbSwitch.RayTracedShadows);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var avgMsMaps = game.sumFrameMsOff / Math.Max(1, game.countFrameOff);
        var avgMsTraced = game.sumFrameMsOn / Math.Max(1, game.countFrameOn);
        var allocDelta = game.sumAllocOn / Math.Max(1, game.countFrameOn) - game.sumAllocOff / Math.Max(1, game.countFrameOff);
        output.WriteLine($"A/B CPU+GPU Frame (1440p Medium, GI on): shadow maps={avgMsMaps:F3} ms, ray-traced shadows={avgMsTraced:F3} ms, delta={avgMsTraced - avgMsMaps:+0.000;-0.000} ms, allocDelta={allocDelta:+#,0;-#,0;0} B/frame");
        Assert.True(allocDelta <= 4096, $"Expected steady-state allocation delta <= 4 KB/frame, got {allocDelta:N0} B/frame");
    }
}
