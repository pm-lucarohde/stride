// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Games;
using Stride.Graphics;
using Stride.Rendering.Lights;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Renders the realistic scene for several frames in a row and measures how much each pixel changes between them.</summary>
/// <remarks>STRIDE_RT_FLICKER_DIR receives the last two frames and a heat map of the largest change of each configuration.</remarks>
public class TemporalStabilityTest : RayTracingGameTestBase
{
    private const int SettleFrames = 90;
    private const int MeasuredFrames = 16;
    // A change of 4 of 255 display levels is visible on a smooth surface
    private const float VisibleChange = 4 / 255.0f;

    private static readonly (string Name, bool GI, bool Surfels, bool TracedShadows)[] Configurations =
    [
        ("GIOff", false, true, false),
        ("GIOn", true, true, false),
        ("ProbesOnly", true, false, false),
        ("GIOnTracedShadows", true, true, true),
        ("GIOffTracedShadows", false, true, true),
    ];

    private readonly string? outputDirectory = Environment.GetEnvironmentVariable("STRIDE_RT_FLICKER_DIR");
    private readonly bool moving;
    private readonly List<float[]> frames = [];
    private readonly List<Vector4[]> surfelStates = [];
    private RealisticScene? content;
    private Entity? cameraEntity;
    private int width;
    private int height;

    public TemporalStabilityTest() : this(false)
    {
    }

    private TemporalStabilityTest(bool moving)
    {
        this.moving = moving;
        GraphicsDeviceManager.PreferredBackBufferWidth = 1280;
        GraphicsDeviceManager.PreferredBackBufferHeight = 720;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    private static int FramesPerConfiguration => SettleFrames + MeasuredFrames;

    protected override int CheckedFrame => Configurations.Length * FramesPerConfiguration + 1;

    /// <summary>Gets, per configuration, the mean change between frames, the share of pixels that change visibly, and the mean second difference.</summary>
    public Dictionary<string, (float MeanChange, float VisiblyChanging, float MeanSecondDifference)> Results { get; } = [];

    /// <summary>Gets, per frame pair with surfel GI on, the surfels alive in both and those whose irradiance moved by more than 5 %.</summary>
    public List<(int Kept, int Jumped, int Replaced)> SurfelChanges { get; } = [];

    protected override void SetUpScene()
    {
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
        content.Animate(0);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });

        cameraEntity = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
        var camera = cameraEntity.Get<CameraComponent>();
        camera.Projection = CameraProjectionMode.Perspective;
        camera.VerticalFieldOfView = 60;
        camera.NearClipPlane = 0.1f;
        camera.FarClipPlane = 120;
        cameraEntity.Transform.Position = new Vector3(0, 2.8f, 14.5f);
        cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0, -0.1f, 0);
    }

    protected override void Update(GameTime gameTime)
    {
        base.Update(gameTime);
        if (Renderer is null)
            return;

        var configuration = Configurations[Math.Min(FrameGameSystem.CurrentFrame / FramesPerConfiguration, Configurations.Length - 1)];
        Renderer.GlobalIllumination.Enabled = configuration.GI;
        Renderer.GlobalIllumination.SurfelsEnabled = configuration.Surfels;
        Renderer.Shadows.Enabled = configuration.TracedShadows;
        if (!moving || cameraEntity is null)
            return;

        // Each configuration takes the same path, sideways and forward at about 1.5 m/s, with the animation running
        var local = FrameGameSystem.CurrentFrame % FramesPerConfiguration;
        cameraEntity.Transform.Position = new Vector3(-2.0f + local * 0.02f, 2.8f, 14.5f - local * 0.015f);
        cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(local * 0.002f, -0.1f, 0);
        content?.Animate(local / 60.0f);
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (Renderer is null)
            return;

        var index = FrameGameSystem.CurrentFrame / FramesPerConfiguration;
        var local = FrameGameSystem.CurrentFrame % FramesPerConfiguration;
        if (index >= Configurations.Length || local < SettleFrames)
            return;

        var name = (moving ? "Moving" : "") + Configurations[index].Name;
        using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
        var swap = image.Description.Format is PixelFormat.B8G8R8A8_UNorm or PixelFormat.B8G8R8A8_UNorm_SRgb;
        width = image.Description.Width;
        height = image.Description.Height;
        // Luminance of the displayed values, which is what the eye sees flicker in
        frames.Add(image.PixelBuffer[0].GetPixels<Color>().Select(c =>
        {
            var color = swap ? new Color(c.B, c.G, c.R, c.A) : c;
            return (0.2126f * color.R + 0.7152f * color.G + 0.0722f * color.B) / 255.0f;
        }).ToArray());

        if (outputDirectory is not null && local >= FramesPerConfiguration - 2)
        {
            Directory.CreateDirectory(outputDirectory);
            using var stream = File.Create(Path.Combine(outputDirectory, $"{name}-{local - SettleFrames}.png"));
            image.Save(stream, ImageFileType.Png);
        }

        if (!moving && Configurations[index] is { GI: true, Surfels: true, TracedShadows: false } && Renderer.SurfelGI is { } surfelGI)
            surfelStates.Add(surfelGI.States.GetData<Vector4>(GraphicsContext.CommandList));
        if (local == FramesPerConfiguration - 1)
        {
            Evaluate(name);
            CompareSurfels();
        }
    }

    private void Evaluate(string name)
    {
        var pixels = width * height;
        var largestChange = new float[pixels];
        double change = 0;
        double secondDifference = 0;
        for (var f = 1; f < frames.Count; f++)
        {
            for (var p = 0; p < pixels; p++)
            {
                var delta = Math.Abs(frames[f][p] - frames[f - 1][p]);
                change += delta;
                largestChange[p] = Math.Max(largestChange[p], delta);
                // Steady motion cancels out of the second difference; flicker does not
                if (f >= 2)
                    secondDifference += Math.Abs(frames[f][p] - 2 * frames[f - 1][p] + frames[f - 2][p]);
            }
        }

        var visiblyChanging = largestChange.Count(d => d > VisibleChange) / (float)pixels;
        Results[name] = ((float)(change / ((frames.Count - 1) * (double)pixels)), visiblyChanging, (float)(secondDifference / ((frames.Count - 2) * (double)pixels)));
        if (outputDirectory is not null)
            SaveHeatMap(Path.Combine(outputDirectory, $"{name}-flicker.png"), largestChange);
        frames.Clear();
    }

    // Surfel states are four float4 each: position, normal and transform, irradiance and sample count, bookkeeping
    private void CompareSurfels()
    {
        for (var f = 1; f < surfelStates.Count; f++)
        {
            var (before, after) = (surfelStates[f - 1], surfelStates[f]);
            int kept = 0, jumped = 0, replaced = 0;
            for (var i = 0; i < before.Length / 4; i++)
            {
                var wasAlive = BitConverter.SingleToUInt32Bits(before[i * 4 + 1].W) != 0;
                var isAlive = BitConverter.SingleToUInt32Bits(after[i * 4 + 1].W) != 0;
                if (wasAlive != isAlive || (isAlive && after[i * 4 + 2].W < before[i * 4 + 2].W))
                {
                    replaced++;
                    continue;
                }
                if (!isAlive)
                    continue;

                kept++;
                var a = before[i * 4 + 2].XYZ();
                var b = after[i * 4 + 2].XYZ();
                if ((b - a).Length() > 0.05f * Math.Max(Math.Max(a.Length(), b.Length()), 0.05f))
                    jumped++;
            }
            SurfelChanges.Add((kept, jumped, replaced));
        }
        surfelStates.Clear();
    }

    // Eight times the largest change, so that one display level reads as a dark grey
    private void SaveHeatMap(string path, float[] largestChange)
    {
        using var image = Image.New2D(width, height, 1, PixelFormat.R8G8B8A8_UNorm);
        var target = image.PixelBuffer[0];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var v = (byte)Math.Clamp(largestChange[y * width + x] * 255 * 8, 0, 255);
                target.SetPixel(x, y, new Color(v, v, v, (byte)255));
            }
        }
        using var stream = File.Create(path);
        image.Save(stream, ImageFileType.Png);
    }

    [SkippableFact]
    public void StillSceneDoesNotFlicker()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "The realistic scene runs only when STRIDE_TESTS_GPU is set.");
        var game = new TemporalStabilityTest();
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(Configurations.Length, game.Results.Count);
        foreach (var (name, (meanChange, visiblyChanging, _)) in game.Results)
        {
            Console.WriteLine($"{name}: mean change {meanChange * 255:F3} of 255, visibly changing pixels {visiblyChanging:P2}");
            Assert.True(visiblyChanging < 0.005f, $"{name}: {visiblyChanging:P2} of the pixels of a still image change visibly from frame to frame.");
        }

        Assert.NotEmpty(game.SurfelChanges);
        foreach (var (kept, jumped, replaced) in game.SurfelChanges)
        {
            Console.WriteLine($"Surfels: {kept} kept, {jumped} with a jump over 5 %, {replaced} replaced");
            Assert.True(kept > 0, "Expected live surfels to be tracked across frames in a still scene.");
            Assert.True(jumped < kept / 100 + 1, $"{jumped} of {kept} surfels changed their irradiance by more than 5 % in one frame of a still scene.");
            Assert.True(replaced < kept / 100 + 1, $"{replaced} surfels were replaced in one frame of a still scene.");
        }
    }

    [SkippableFact]
    public void MovingCameraFlickersNoMoreWithGI()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "The realistic scene runs only when STRIDE_TESTS_GPU is set.");
        var game = new TemporalStabilityTest(moving: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(Configurations.Length, game.Results.Count);
        foreach (var (name, (_, _, secondDifference)) in game.Results)
            Console.WriteLine($"{name}: mean second difference {secondDifference * 255:F3} of 255");
        // The edges and shadows of a moving view change anyway: GI may only add to that a little
        var withoutGI = game.Results["MovingGIOff"].MeanSecondDifference;
        foreach (var name in new[] { "MovingGIOn", "MovingProbesOnly" })
            Assert.True(game.Results[name].MeanSecondDifference < withoutGI * 1.15f, $"{name} flickers more than the same view without GI.");
        var withoutGITraced = game.Results["MovingGIOffTracedShadows"].MeanSecondDifference;
        Assert.True(game.Results["MovingGIOnTracedShadows"].MeanSecondDifference < withoutGITraced * 1.15f,
            "MovingGIOnTracedShadows flickers more than the same view without GI.");
    }
}
