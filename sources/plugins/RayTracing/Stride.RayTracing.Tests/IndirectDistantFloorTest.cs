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

/// <summary>Checks that a distant floor with small shadows on it gets even light, although one surfel covers several shadows.</summary>
public class IndirectDistantFloorTest : RayTracingGameTestBase
{
    private const int SettleFrames = 300;
    private const float FloorY = 4.2f;

    private readonly ITestOutputHelper output;
    private readonly List<float> lights = [];
    private Entity cameraEntity;

    public IndirectDistantFloorTest(ITestOutputHelper output)
    {
        this.output = output;
        GraphicsDeviceManager.PreferredBackBufferWidth = 2560;
        GraphicsDeviceManager.PreferredBackBufferHeight = 1440;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    protected override int CheckedFrame => SettleFrames + 1;

    protected override void SetUpScene()
    {
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        Renderer.MSAALevel = MultisampleCount.X4;
        RealisticScene.Build(TestScene, GraphicsDevice, Services).Animate(0);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
        cameraEntity = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
        cameraEntity.Transform.Position = new Vector3(-2.1f, 9.65f, 36.25f);
        cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(-0.092f, -0.18f, 0);
        var camera = cameraEntity.Get<CameraComponent>();
        camera.Projection = CameraProjectionMode.Perspective;
        camera.VerticalFieldOfView = 60;
        camera.NearClipPlane = 0.1f;
        camera.FarClipPlane = 120;
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (FrameGameSystem.CurrentFrame != SettleFrames || Renderer?.SurfelGI?.LatestIndirectDiffuse is not { } texture)
            return;
        var camera = cameraEntity.Get<CameraComponent>();
        camera.Update((float)texture.Width / texture.Height);
        var pixels = texture.GetData<Half4>(GraphicsContext.CommandList);
        // The mezzanine floor in front of and between the rings, away from its darker ends
        for (float z = -10.6f; z <= -8.7f; z += 0.1f)
        for (float x = -3.6f; x <= 3.6f; x += 0.1f)
        {
            var clip = Vector4.Transform(new Vector4(x, FloorY, z, 1), camera.ViewProjectionMatrix);
            int px = (int)((clip.X / clip.W * 0.5f + 0.5f) * texture.Width), py = (int)((0.5f - clip.Y / clip.W * 0.5f) * texture.Height);
            if (px < 0 || py < 0 || px >= texture.Width || py >= texture.Height)
                continue;
            var c = pixels[py * texture.Width + px];
            // Something in front of the floor has another depth
            if (MathF.Abs(c.W - clip.W) < 0.25f)
                lights.Add(0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z);
        }
    }

    [SkippableFact]
    public void DistantFloorBelowRingsIsEvenlyLit()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "The 1440p view runs only when STRIDE_TESTS_GPU is set.");
        var game = new IndirectDistantFloorTest(output);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.True(game.lights.Count > 300, $"Only {game.lights.Count} floor points were visible.");
        var sorted = game.lights.Order().ToArray();
        var median = sorted[sorted.Length / 2];
        float bright = sorted[(int)(sorted.Length * 0.98f)] / median - 1, dark = 1 - sorted[(int)(sorted.Length * 0.02f)] / median;
        output.WriteLine($"Brightest +{bright:P1}, darkest -{dark:P1} around the median {median:F3} of {sorted.Length} points");
        Assert.True(bright < 0.20f, $"A part of the floor is {bright:P1} brighter than the rest.");
        Assert.True(dark < 0.20f, $"A part of the floor is {dark:P1} darker than the rest.");
    }
}
