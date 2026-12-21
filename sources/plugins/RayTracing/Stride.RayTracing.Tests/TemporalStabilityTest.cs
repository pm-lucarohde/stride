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
using Stride.Rendering.Images;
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

    [SkippableFact]
    public void LampHalosDoNotFlickerInStillScene()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "Lamp halo stability test runs only when STRIDE_TESTS_GPU is set.");
        var game = new LampHaloFlickerGame();
        RunGameTest(game);
        Skip.If(!game.HasRenderer, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(2, game.PoseResults.Count);
        foreach (var (name, maxStep, p99Step, peakHalo) in game.PoseResults)
        {
            Console.WriteLine($"{name}: maxStep={maxStep:F2}, p99Step={p99Step:F2}, peakHalo={peakHalo:F1}");
            Assert.True(peakHalo > 90f, $"{name}: expected a bright emissive halo in view, got peak={peakHalo:F1}.");
            Assert.True(maxStep < 5.0f, $"{name}: emissive halo flickered (maxStep={maxStep:F2}, p99Step={p99Step:F2}).");
            Assert.True(p99Step < 2.0f, $"{name}: emissive halo P99 frame-to-frame step too high ({p99Step:F2}).");
        }
    }

    [SkippableFact]
    public void BackAndForthFlightSettlesWithoutFlickerOrLostHalos()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "Flight stability test runs only when STRIDE_TESTS_GPU is set.");
        var game = new BackAndForthFlightGame();
        RunGameTest(game);
        Skip.If(!game.HasRenderer, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(2, game.StopResults.Count);
        foreach (var (name, worstVisible, worstStrong, maxBfKills, leftSconceSurfels, rightSconceSurfels) in game.StopResults)
        {
            Console.WriteLine($"{name}: worstVisible={worstVisible:P3}, worstStrong={worstStrong:P4}, maxBfKills={maxBfKills}, sconceSurfels=({leftSconceSurfels}, {rightSconceSurfels})");
            Assert.True(worstVisible < 0.001f, $"{name}: post-stop flicker too high ({worstVisible:P3} pixels >= 4/255).");
            Assert.True(worstStrong < 0.0003f, $"{name}: strong post-stop flicker spikes ({worstStrong:P4} pixels >= 8/255).");
            Assert.True(maxBfKills <= 4, $"{name}: surfels recycled by false backface hits ({maxBfKills} in one frame).");
            Assert.True(leftSconceSurfels >= 1, $"{name}: left wall sconce lost its bright wall surfels after retreat.");
            Assert.True(rightSconceSurfels >= 1, $"{name}: right wall sconce lost its bright wall surfels after retreat.");
        }
    }

    // Flies repeatedly into the atrium and back with traced shadows and 4x MSAA to catch scatter, thinning and backface flicker
    private sealed class BackAndForthFlightGame : RayTracingGameTestBase
    {
        private const int TotalFrames = 320;
        private RealisticScene? content;
        private Entity? cameraEntity;
        private Color[]? prevPixels;
        private Vector4[]? prevStates;
        private float stopWorstVisible;
        private float stopWorstStrong;
        private int stopMaxBfKills;

        public BackAndForthFlightGame()
        {
            GraphicsDeviceManager.PreferredBackBufferWidth = 1280;
            GraphicsDeviceManager.PreferredBackBufferHeight = 720;
            GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
        }

        protected override bool UsesPostEffects => true;

        protected override int CheckedFrame => TotalFrames;

        public bool HasRenderer => Renderer is not null;

        public List<(string Name, float WorstVisible, float WorstStrong, int MaxBfKills, int LeftSconceSurfels, int RightSconceSurfels)> StopResults { get; } = [];

        private static float CameraZ(int f)
        {
            if (f < 50) return 28.0f;
            if (f < 110) return MathUtil.Lerp(28.0f, 4.5f, (f - 50) / 60.0f);
            if (f < 125) return 4.5f;
            if (f < 185) return MathUtil.Lerp(4.5f, 31.0f, (f - 125) / 60.0f);
            if (f < 210) return 31.0f;
            if (f < 260) return MathUtil.Lerp(31.0f, 4.5f, (f - 210) / 50.0f);
            if (f < 295) return MathUtil.Lerp(4.5f, 24.5f, (f - 260) / 35.0f);
            return 24.5f;
        }

        protected override void SetUpScene()
        {
            Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
            Renderer.MSAALevel = MultisampleCount.X4;
            Renderer.Shadows.Enabled = true;
            Renderer.Clear.Color = new Color4(0.38f, 0.52f, 0.72f, 1);
            content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
            content.Animate(0);
            TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
            if ((Renderer.PostEffects as PostProcessingEffects)?.ColorTransforms.Transforms.Get<ToneMap>() is { } toneMap)
            {
                toneMap.AutoExposure = false;
                toneMap.AutoKeyValue = false;
                toneMap.Exposure = -1.5f;
            }
            cameraEntity = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
            var camera = cameraEntity.Get<CameraComponent>();
            camera.Projection = CameraProjectionMode.Perspective;
            camera.VerticalFieldOfView = 60;
            camera.NearClipPlane = 0.1f;
            camera.FarClipPlane = 120;
            cameraEntity.Transform.Position = new Vector3(0, 3.6f, CameraZ(0));
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0, -0.06f, 0);
        }

        protected override void Update(GameTime gameTime)
        {
            base.Update(gameTime);
            if (Renderer is null || cameraEntity is null)
                return;
            cameraEntity.Transform.Position = new Vector3(0, 3.6f, CameraZ(FrameGameSystem.CurrentFrame));
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0, -0.06f, 0);
            content?.Animate(0);
        }

        protected override void Draw(GameTime gameTime)
        {
            base.Draw(gameTime);
            if (Renderer is null)
                return;
            int f = FrameGameSystem.CurrentFrame;
            bool inStop1 = f >= 190 && f <= 208;
            bool inStop2 = f >= 300 && f <= 318;
            if (!inStop1 && !inStop2)
            {
                prevPixels = null;
                prevStates = null;
                stopWorstVisible = 0f;
                stopWorstStrong = 0f;
                stopMaxBfKills = 0;
                return;
            }

            using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
            var pixels = image.PixelBuffer[0].GetPixels<Color>();
            var states = Renderer.SurfelGI?.States.GetData<Vector4>(GraphicsContext.CommandList);

            if (prevPixels is not null && prevStates is not null && states is not null)
            {
                int c4 = 0, c8 = 0;
                for (int i = 0; i < pixels.Length; i++)
                {
                    int d = Math.Max(Math.Abs(prevPixels[i].R - pixels[i].R),
                        Math.Max(Math.Abs(prevPixels[i].G - pixels[i].G), Math.Abs(prevPixels[i].B - pixels[i].B)));
                    if (d >= 4) c4++;
                    if (d >= 8) c8++;
                }
                stopWorstVisible = MathF.Max(stopWorstVisible, (float)c4 / pixels.Length);
                stopWorstStrong = MathF.Max(stopWorstStrong, (float)c8 / pixels.Length);

                int bfKills = 0;
                for (int i = 0; i + 3 < states.Length; i += 4)
                {
                    bool aAlive = BitConverter.SingleToUInt32Bits(prevStates[i + 1].W) != 0u && prevStates[i].W > 0f;
                    bool bDeadBf = BitConverter.SingleToUInt32Bits(states[i + 1].W) != 0u && states[i].W == 0f;
                    if (aAlive && bDeadBf)
                        bfKills++;
                }
                stopMaxBfKills = Math.Max(stopMaxBfKills, bfKills);
            }
            prevPixels = pixels;
            prevStates = states;

            if (f is 208 or 318 && states is not null)
            {
                var leftSconcePos = new Vector3(-13.4f, 3.2f, 3.0f);
                var rightSconcePos = new Vector3(13.4f, 3.2f, 3.0f);
                int leftSconceSurfels = 0;
                int rightSconceSurfels = 0;
                for (int i = 0; i + 3 < states.Length; i += 4)
                {
                    var w0 = states[i]; var w1 = states[i + 1]; var w2 = states[i + 2];
                    if (BitConverter.SingleToUInt32Bits(w1.W) == 0u || w0.W <= 0f || w2.Y <= 0.8f)
                        continue;
                    var pos = new Vector3(w0.X, w0.Y, w0.Z);
                    if (w0.X < -13.35f && w1.X > 0.5f && Vector3.Distance(pos, leftSconcePos) < 1.2f)
                        leftSconceSurfels++;
                    else if (w0.X > 13.35f && w1.X < -0.5f && Vector3.Distance(pos, rightSconcePos) < 1.2f)
                        rightSconceSurfels++;
                }
                StopResults.Add((f == 208 ? "Far31" : "Back24", stopWorstVisible, stopWorstStrong, stopMaxBfKills, leftSconceSurfels, rightSconceSurfels));
            }
        }
    }

    // Measures frame-to-frame luminance steps on settled wall-sconce and ceiling-strip halos under 4x MSAA
    private sealed class LampHaloFlickerGame : RayTracingGameTestBase
    {
        private const int PoseSettle = 80;
        private const int PoseMeasure = 16;
        private static readonly (string Name, Vector3 Pos, float Yaw, float Pitch)[] Poses =
        [
            ("WallSconce", new Vector3(-10.5f, 3.3f, -1.2f), 0.95f, -0.02f),
            ("CeilingLamps", new Vector3(-1.5f, 5.2f, -5.8f), -0.25f, 0.45f),
        ];

        private RealisticScene? content;
        private Entity? cameraEntity;
        private readonly float[][] frames = new float[PoseMeasure][];

        public LampHaloFlickerGame()
        {
            GraphicsDeviceManager.PreferredBackBufferWidth = 1280;
            GraphicsDeviceManager.PreferredBackBufferHeight = 720;
            GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
        }

        protected override bool UsesPostEffects => true;

        protected override int CheckedFrame => Poses.Length * (PoseSettle + PoseMeasure) + 1;

        public bool HasRenderer => Renderer is not null;

        public List<(string Name, float MaxStep, float P99Step, float PeakHalo)> PoseResults { get; } = [];

        protected override void SetUpScene()
        {
            Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
            Renderer.MSAALevel = MultisampleCount.X4;
            Renderer.Clear.Color = new Color4(0.38f, 0.52f, 0.72f, 1);
            content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
            content.Animate(0);
            TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
            if ((Renderer.PostEffects as PostProcessingEffects)?.ColorTransforms.Transforms.Get<ToneMap>() is { } toneMap)
            {
                toneMap.AutoExposure = false;
                toneMap.AutoKeyValue = false;
                toneMap.Exposure = -1.5f;
            }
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
            if (Renderer is null || cameraEntity is null)
                return;
            int poseIdx = Math.Min(FrameGameSystem.CurrentFrame / (PoseSettle + PoseMeasure), Poses.Length - 1);
            var pose = Poses[poseIdx];
            cameraEntity.Transform.Position = pose.Pos;
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(pose.Yaw, pose.Pitch, 0);
            Renderer.DebugView = RayTracingDebugView.None;
        }

        protected override void Draw(GameTime gameTime)
        {
            base.Draw(gameTime);
            if (Renderer is null)
                return;
            int stride = PoseSettle + PoseMeasure;
            int poseIdx = FrameGameSystem.CurrentFrame / stride;
            int local = FrameGameSystem.CurrentFrame % stride;
            if (poseIdx >= Poses.Length || local < PoseSettle)
                return;

            using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
            var swap = image.Description.Format is PixelFormat.B8G8R8A8_UNorm or PixelFormat.B8G8R8A8_UNorm_SRgb;
            var pixels = image.PixelBuffer[0].GetPixels<Color>().Select(c => (swap ? new Color(c.B, c.G, c.R, c.A) : c).ToColor4()).ToArray();
            int w = image.Description.Width, h = image.Description.Height;
            int x0 = w * 25 / 100, x1 = w * 75 / 100, y0 = h * 20 / 100, y1 = h * 80 / 100;
            int rw = (x1 - x0) / 2, rh = (y1 - y0) / 2;
            var luma = new float[rw * rh];
            for (int y = 0; y < rh; y++)
                for (int x = 0; x < rw; x++)
                {
                    var c = pixels[(y0 + y * 2) * w + (x0 + x * 2)];
                    luma[y * rw + x] = (0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B) * 255f;
                }
            int slot = local - PoseSettle;
            frames[slot] = luma;
            if (slot != PoseMeasure - 1)
                return;

            float maxStep = 0f, peakHalo = 0f;
            var perPix = new List<float>(luma.Length);
            for (int i = 0; i < luma.Length; i++)
            {
                float m = 0f;
                bool anyUnclipped = false;
                for (int t = 1; t < PoseMeasure; t++)
                {
                    float a = frames[t][i], b = frames[t - 1][i];
                    if (a > 235f || b > 235f)
                        continue;
                    anyUnclipped = true;
                    if (a > peakHalo) peakHalo = a;
                    m = MathF.Max(m, MathF.Abs(a - b));
                }
                if (!anyUnclipped)
                    continue;
                perPix.Add(m);
                if (m > maxStep) maxStep = m;
            }
            perPix.Sort();
            float p99 = perPix.Count > 0 ? perPix[(int)(perPix.Count * 0.99)] : 99f;
            PoseResults.Add((Poses[poseIdx].Name, maxStep, p99, peakHalo));
        }
    }
}
