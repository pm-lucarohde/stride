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
using Stride.Graphics.Regression;
using Stride.Input;
using Stride.Rendering.Images;
using Stride.Rendering.Lights;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Shows the realistic scene with surfel GI; in the interactive mode of the test runner it stays open with a free camera.</summary>
/// <remarks>Keys: right mouse + WASD/QE to fly (Shift faster), G toggles GI, P the surfels (probes only), R ray-traced shadows,
/// X auto exposure, V and B step through the debug views, Space pauses, F12 saves the image to STRIDE_RT_VIEWER_CAPTURE_DIR or the working folder.</remarks>
public class RayTracingViewerTest : RayTracingGameTestBase
{
    // Without the interactive mode: the frames at which each image is taken once the GI has converged
    private const int FirstCaptureFrame = 40;
    private const int FramesPerCapture = 12;
    private static readonly RayTracingDebugView[] Views = Enum.GetValues<RayTracingDebugView>();

    private readonly List<(string Name, Color4[] Pixels)> captures = [];
    private readonly string? captureDirectory = Environment.GetEnvironmentVariable("STRIDE_RT_VIEWER_CAPTURE_DIR");
    private RealisticScene? content;
    private Entity? cameraEntity;
    private float yaw;
    private float pitch = -0.1f;
    private float animationTime;
    // Fixed by default: auto exposure follows the moving objects, which makes still surfaces brighten and darken
    private const float FixedExposure = -1.5f;
    private bool paused;
    private ToneMap? toneMap;
    private int viewIndex;

    public RayTracingViewerTest()
    {
        GraphicsDeviceManager.PreferredBackBufferWidth = ForceInteractiveMode ? 1920 : 1280;
        GraphicsDeviceManager.PreferredBackBufferHeight = ForceInteractiveMode ? 1080 : 720;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    // GI off, GI on with every debug view, GI from the probes alone, then ray-traced shadows
    private static int ProbesOnlyCapture => Views.Length + 1;
    private static int RayTracedShadowsCapture => Views.Length + 2;
    private static int CaptureCount => Views.Length + 3;

    protected override bool UsesPostEffects => true;

    protected override int CheckedFrame => FirstCaptureFrame + CaptureCount * FramesPerCapture;

    protected override void SetUpScene()
    {
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        Renderer.ProfilingEnabled = true;
        Renderer.MSAALevel = MultisampleCount.X4;
        Renderer.Clear.Color = new Color4(0.38f, 0.52f, 0.72f, 1);
        content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
        toneMap = (Renderer.PostEffects as PostProcessingEffects)?.ColorTransforms.Transforms.Get<ToneMap>();
        SetAutoExposure(false);

        cameraEntity = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
        var camera = cameraEntity.Get<CameraComponent>();
        camera.Projection = CameraProjectionMode.Perspective;
        camera.VerticalFieldOfView = 60;
        camera.NearClipPlane = 0.1f;
        camera.FarClipPlane = 120;
        cameraEntity.Transform.Position = new Vector3(0, 2.8f, 14.5f);
        ApplyCameraRotation();
    }

    protected override void Update(GameTime gameTime)
    {
        base.Update(gameTime);
        if (Renderer is null)
            return;

        var dt = (float)gameTime.Elapsed.TotalSeconds;
        if (ForceInteractiveMode)
            HandleInput(dt);
        else
            ScheduleCaptureState();

        if (!paused)
            animationTime += ForceInteractiveMode ? dt : 1 / 60.0f;
        content?.Animate(animationTime);
        ShowStatus();
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (Renderer is null || ForceInteractiveMode)
            return;

        var frame = FrameGameSystem.CurrentFrame - FirstCaptureFrame;
        if (frame >= 0 && frame % FramesPerCapture == FramesPerCapture - 1 && frame / FramesPerCapture < CaptureCount)
            Capture(CaptureName(frame / FramesPerCapture));
    }

    private void HandleInput(float dt)
    {
        if (Input.IsKeyPressed(Keys.G))
            Renderer.GlobalIllumination.Enabled = !Renderer.GlobalIllumination.Enabled;
        if (Input.IsKeyPressed(Keys.P))
            Renderer.GlobalIllumination.SurfelsEnabled = !Renderer.GlobalIllumination.SurfelsEnabled;
        if (Input.IsKeyPressed(Keys.R))
            Renderer.Shadows.Enabled = !Renderer.Shadows.Enabled;
        if (Input.IsKeyPressed(Keys.X) && toneMap is not null)
            SetAutoExposure(!toneMap.AutoExposure);
        if (Input.IsKeyPressed(Keys.V))
            viewIndex = (viewIndex + 1) % Views.Length;
        if (Input.IsKeyPressed(Keys.B))
            viewIndex = (viewIndex + Views.Length - 1) % Views.Length;
        if (Input.IsKeyPressed(Keys.Space))
            paused = !paused;
        if (Input.IsKeyPressed(Keys.F12))
            Capture($"view-{DateTime.Now:yyyyMMdd-HHmmss}");
        if (Input.IsKeyPressed(Keys.Escape))
            Exit();
        Renderer.DebugView = Views[viewIndex];

        if (Input.IsMouseButtonDown(MouseButton.Right))
        {
            yaw -= Input.MouseDelta.X * 3.0f;
            pitch = Math.Clamp(pitch - Input.MouseDelta.Y * 3.0f, -1.5f, 1.5f);
            ApplyCameraRotation();
        }

        var move = Vector3.Zero;
        if (Input.IsKeyDown(Keys.W)) move -= Vector3.UnitZ;
        if (Input.IsKeyDown(Keys.S)) move += Vector3.UnitZ;
        if (Input.IsKeyDown(Keys.A)) move -= Vector3.UnitX;
        if (Input.IsKeyDown(Keys.D)) move += Vector3.UnitX;
        if (Input.IsKeyDown(Keys.E)) move += Vector3.UnitY;
        if (Input.IsKeyDown(Keys.Q)) move -= Vector3.UnitY;
        if (move != Vector3.Zero && cameraEntity is not null)
        {
            var speed = Input.IsKeyDown(Keys.LeftShift) ? 12.0f : 4.0f;
            cameraEntity.Transform.Position += Vector3.Transform(Vector3.Normalize(move), cameraEntity.Transform.Rotation) * speed * dt;
        }
    }

    private void SetAutoExposure(bool enabled)
    {
        if (toneMap is null)
            return;
        toneMap.AutoExposure = enabled;
        toneMap.AutoKeyValue = enabled;
        toneMap.Exposure = enabled ? 0 : FixedExposure;
    }

    private void ApplyCameraRotation()
    {
        if (cameraEntity is not null)
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(yaw, pitch, 0);
    }

    // One state per capture: GI off, then GI on with each view, the first of which is the plain image
    private void ScheduleCaptureState()
    {
        var index = Math.Clamp((FrameGameSystem.CurrentFrame - FirstCaptureFrame) / FramesPerCapture, 0, CaptureCount - 1);
        var debugView = index > 0 && index < ProbesOnlyCapture;
        Renderer.GlobalIllumination.Enabled = FrameGameSystem.CurrentFrame >= FirstCaptureFrame && index > 0;
        Renderer.GlobalIllumination.SurfelsEnabled = index != ProbesOnlyCapture;
        Renderer.Shadows.Enabled = index == RayTracedShadowsCapture;
        Renderer.DebugView = debugView ? Views[index - 1] : RayTracingDebugView.None;
    }

    private static string CaptureName(int index)
        => index == 0 ? "GIOff" : index == 1 ? "GIOn" : index == ProbesOnlyCapture ? "ProbesOnly"
            : index == RayTracedShadowsCapture ? "RayTracedShadows" : Views[index - 1].ToString();

    private void ShowStatus()
    {
        var timings = Renderer.LastTimings;
        var status = $"GI {(Renderer.GlobalIllumination.Enabled ? Renderer.GlobalIllumination.SurfelsEnabled ? "on" : "probes only" : "off")} {timings.TotalGIMs:F2} ms"
            + $" | shadows {(Renderer.Shadows.Enabled ? "ray-traced" : "maps")} | view {Renderer.DebugView}"
            + $" | exposure {(toneMap?.AutoExposure == true ? "auto" : "fixed")}"
            + $" | {DrawTime.FramePerSecond:F0} fps{(paused ? " | paused" : "")}";
        DebugTextSystem.Print(status, new Int2(12, 12));
        Window.Title = $"Ray tracing viewer: {status}";
    }

    private void Capture(string name)
    {
        using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
        var format = image.Description.Format;
        var swap = format is PixelFormat.B8G8R8A8_UNorm or PixelFormat.B8G8R8A8_UNorm_SRgb;
        captures.Add((name, image.PixelBuffer[0].GetPixels<Color>().Select(c => (swap ? new Color(c.B, c.G, c.R, c.A) : c).ToColor4()).ToArray()));
        if (captureDirectory is null && !ForceInteractiveMode)
            return;

        var directory = captureDirectory ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(directory);
        using var stream = File.Create(Path.Combine(directory, name + ".png"));
        image.Save(stream, ImageFileType.Png);
    }

    private static float MeanLuminance(Color4[] pixels) => pixels.Average(c => 0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B);

    [SkippableFact]
    public void ViewerShowsTheSceneInEveryView()
    {
        Skip.If(!ForceInteractiveMode && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "The realistic scene runs only when STRIDE_TESTS_GPU is set.");
        var game = new RayTracingViewerTest();
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");
        if (ForceInteractiveMode)
            return;

        Assert.Equal(CaptureCount, game.captures.Count);
        foreach (var (name, pixels) in game.captures)
            Assert.True(MeanLuminance(pixels) > 0.02f, $"The {name} image is black.");
        var giOff = MeanLuminance(game.captures[0].Pixels);
        var giOn = MeanLuminance(game.captures[1].Pixels);
        Assert.True(giOn > giOff * 1.02f, $"GI adds no light: {giOff:F3} without, {giOn:F3} with.");
    }

    internal static void Main()
    {
        ForceInteractiveMode = true;
        using var game = new RayTracingViewerTest();
        game.Run();
    }
}
