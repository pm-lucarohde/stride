// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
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

/// <summary>Checks that a wall has no bright or dark spots after the camera flew from close to it to far away.</summary>
public class IndirectWallSpotTest : RayTracingGameTestBase
{
    private const int SettleFrames = 200;
    private const int FlightFrames = 150;
    private const int WaitFrames = 60;
    private const float WallZ = -13.7f;
    // Half the width of the spots to find: each point is compared with those this far to its left and right
    private const float SpotRadius = 1.5f;

    private readonly ITestOutputHelper output;
    private Entity cameraEntity;
    private float worstSpot;
    private int points;

    public IndirectWallSpotTest(ITestOutputHelper output)
    {
        this.output = output;
        GraphicsDeviceManager.PreferredBackBufferWidth = 1280;
        GraphicsDeviceManager.PreferredBackBufferHeight = 720;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    protected override int CheckedFrame => SettleFrames + FlightFrames + WaitFrames + 1;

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
        var flown = MathUtil.Clamp((FrameGameSystem.CurrentFrame - SettleFrames) / (float)FlightFrames, 0, 1);
        cameraEntity.Transform.Position = Vector3.Lerp(new Vector3(0, 6.2f, -6), new Vector3(-1.44f, 7.75f, 17.6f), flown);
        cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(-0.042f * flown, -0.114f * flown, 0);
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (FrameGameSystem.CurrentFrame != CheckedFrame - 1 || Renderer?.SurfelGI?.LatestIndirectDiffuse is not { } texture)
            return;
        var camera = cameraEntity.Get<CameraComponent>();
        camera.Update((float)texture.Width / texture.Height);
        var pixels = texture.GetData<Half4>(GraphicsContext.CommandList);

        float? Light(float x, float y)
        {
            var clip = Vector4.Transform(new Vector4(x, y, WallZ, 1), camera.ViewProjectionMatrix);
            int px = (int)((clip.X / clip.W * 0.5f + 0.5f) * texture.Width), py = (int)((0.5f - clip.Y / clip.W * 0.5f) * texture.Height);
            if (px < 0 || py < 0 || px >= texture.Width || py >= texture.Height)
                return null;
            var c = pixels[py * texture.Width + px];
            // Something in front of the wall has another depth
            return MathF.Abs(c.W - clip.W) < 0.4f ? 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z : null;
        }

        for (float y = 5.2f; y <= 7.0f; y += 0.1f)
        for (float x = -4.0f; x <= 4.0f; x += 0.1f)
        {
            if (Light(x, y) is not { } light || Light(x - SpotRadius, y) is not { } left || Light(x + SpotRadius, y) is not { } right)
                continue;
            points++;
            worstSpot = MathF.Max(worstSpot, MathF.Abs(2 * light / MathF.Max(left + right, 0.02f) - 1));
        }
    }

    [SkippableFact]
    public void WallHasNoSpotsAfterFlyingAway()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "The flight runs only when STRIDE_TESTS_GPU is set.");
        var game = new IndirectWallSpotTest(output);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        output.WriteLine($"Strongest spot: {game.worstSpot:P1} over {game.points} points");
        Assert.True(game.points > 1000, $"Only {game.points} wall points were visible.");
        Assert.True(game.worstSpot < 0.10f, $"A spot on the wall differs by {game.worstSpot:P1} from the wall beside it.");
    }
}
