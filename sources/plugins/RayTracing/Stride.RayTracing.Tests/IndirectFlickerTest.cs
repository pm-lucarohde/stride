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

/// <summary>Checks that the indirect light of a surface point stays steady while the camera flies through a static scene.</summary>
public class IndirectFlickerTest : RayTracingGameTestBase
{
    private const int SettleFrames = 90;
    private const int FlightFrames = 90;
    private const int Step = 2;
    // Pixels of the quarter-rate texture from which edges and creases are kept away
    private const int Reach = 3;
    // A quarter-rate pixel holds the light of the upper left of its four pixels
    private const float PixelCenter = 0.25f;

    private readonly List<(Half4[] Pixels, Matrix View, Matrix Projection)> frames = [];
    private readonly List<float> flicker = [];
    private Entity cameraEntity;
    private readonly ITestOutputHelper output;
    private int width, height;

    public IndirectFlickerTest(ITestOutputHelper output)
    {
        this.output = output;
        GraphicsDeviceManager.PreferredBackBufferWidth = 1280;
        GraphicsDeviceManager.PreferredBackBufferHeight = 720;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    protected override int CheckedFrame => SettleFrames + FlightFrames + 1;

    protected override void SetUpScene()
    {
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        Renderer.MSAALevel = MultisampleCount.X4;
        RealisticScene.Build(TestScene, GraphicsDevice, Services).Animate(0);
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
        var flown = Math.Clamp(FrameGameSystem.CurrentFrame - SettleFrames, 0, FlightFrames);
        cameraEntity.Transform.Position = new Vector3(0, 3, 18 - 0.14f * flown);
        cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0, 0.02f, 0);
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        // Three frames in a row, every tenth frame of the flight
        var flown = FrameGameSystem.CurrentFrame - SettleFrames;
        if (flown < 10 || flown >= FlightFrames || flown % 10 > 2 || Renderer?.SurfelGI?.LatestIndirectDiffuse is not { } texture)
            return;
        var camera = cameraEntity.Get<CameraComponent>();
        (width, height) = (texture.Width, texture.Height);
        camera.Update((float)width / height);
        frames.Add((texture.GetData<Half4>(GraphicsContext.CommandList), camera.ViewMatrix, camera.ProjectionMatrix));
        if (frames.Count < 3)
            return;
        Measure();
        frames.Clear();
    }

    // A jump away from both neighbor frames is flicker; a steady brightening or darkening is not
    private void Measure()
    {
        var (pixels, view, projection) = frames[1];
        Matrix.Invert(ref view, out var inverseView);
        for (int y = Reach + 1; y < height - Reach - 1; y += Step)
        for (int x = Reach + 1; x < width - Reach - 1; x += Step)
        {
            if (!IsSmooth(pixels, x, y))
                continue;
            float depth = pixels[y * width + x].W;
            var viewPosition = new Vector4(((x + PixelCenter) / width * 2 - 1 + projection.M31) * depth / projection.M11,
                                           (1 - (y + PixelCenter) / height * 2 + projection.M32) * depth / projection.M22, -depth, 1);
            var world = Vector4.Transform(viewPosition, inverseView);
            if (Sample(frames[0], world) is not { } before || Sample(frames[2], world) is not { } after)
                continue;
            float now = Luminance(pixels[y * width + x]);
            flicker.Add(MathF.Abs(now - (before + after) * 0.5f) / MathF.Max(now, 0.02f));
        }
    }

    private float? Sample((Half4[] Pixels, Matrix View, Matrix Projection) frame, Vector4 world)
    {
        var p = Vector4.Transform(world, frame.View);
        if (p.Z > -0.1f)
            return null;
        float fx = ((p.X * frame.Projection.M11 / -p.Z - frame.Projection.M31) * 0.5f + 0.5f) * width - PixelCenter;
        float fy = (0.5f - (p.Y * frame.Projection.M22 / -p.Z - frame.Projection.M32) * 0.5f) * height - PixelCenter;
        int x = (int)MathF.Floor(fx), y = (int)MathF.Floor(fy);
        if (x <= Reach || y <= Reach || x >= width - Reach - 1 || y >= height - Reach - 1 || !IsSmooth(frame.Pixels, x, y))
            return null;
        if (MathF.Abs(frame.Pixels[y * width + x].W + p.Z) > 0.01f - 0.01f * p.Z)
            return null;
        float L(int px, int py) => Luminance(frame.Pixels[py * width + px]);
        return MathUtil.Lerp(MathUtil.Lerp(L(x, y), L(x + 1, y), fx - x), MathUtil.Lerp(L(x, y + 1), L(x + 1, y + 1), fx - x), fy - y);
    }

    // The inverse depth of a plane is linear on screen, so its second difference finds creases and edges
    private bool IsSmooth(Half4[] pixels, int x, int y)
    {
        float Inverse(int px, int py) => pixels[py * width + px].W is var d && (float)d > 0 ? 1f / d : 10f;
        float center = Inverse(x, y);
        return center < 9f && MathF.Abs(Inverse(x - Reach, y) + Inverse(x + Reach, y) - 2 * center) < 0.01f * center
                           && MathF.Abs(Inverse(x, y - Reach) + Inverse(x, y + Reach) - 2 * center) < 0.01f * center;
    }

    private static float Luminance(Half4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    [SkippableFact]
    public void SurfacePointsStaySteadyDuringFlight()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "The flight runs only when STRIDE_TESTS_GPU is set.");
        var game = new IndirectFlickerTest(output);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.True(game.flicker.Count > 10000, $"Only {game.flicker.Count} points were measured.");
        var share = game.flicker.Count(f => f > 0.01f) / (float)game.flicker.Count;
        output.WriteLine($"Flicker above 1 %: {share:P3} of {game.flicker.Count} points, mean {game.flicker.Average():P3}");
        Assert.True(share < 0.005f, $"{share:P2} of the surface points flicker by more than 1 %.");
    }
}
