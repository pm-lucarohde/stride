// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Lights a white floor past a small blocker, with ray-traced shadows on, and reads the floor in and out of its shadow.</summary>
public class RayTracedShadowTest : RayTracingGameTestBase
{
    // Light from +X+Z: the blocker at (0.5, 0, 0.5) shadows the floor at the center of the view, the corner stays lit
    private static readonly Vector3 BlockerPosition = new(0.5f, 0, 0.5f);
    private const int ShadowedPixel = Size / 2;
    private const int LitPixel = Size / 5;

    private readonly Mode mode;

    public RayTracedShadowTest() : this(Mode.Directional)
    {
    }

    private RayTracedShadowTest(Mode mode)
    {
        this.mode = mode;
    }

    private enum Mode
    {
        Directional,
        DirectionalWithoutShadow,
        AlphaTestedBlocker,
        BlockerOutOfRayTracing,
        Point,
        Spot,
        ProjectedSpot,
        GrowingScene,
    }

    protected override void SetUpScene()
    {
        Renderer.GlobalIllumination.Enabled = false;
        Renderer.Shadows.Enabled = true;
        AddPlane(Vector3.Zero, 2, new ComputeColor(Color4.White));
        if (mode == Mode.AlphaTestedBlocker)
            AddAlphaTestedBlocker();
        else
        {
            var blocker = AddPlane(BlockerPosition, 0.4f, new ComputeColor(Color4.White));
            if (mode == Mode.BlockerOutOfRayTracing)
                blocker.Add(new RayTracingModelSettings { Enabled = false });
        }

        ILight light = mode switch
        {
            Mode.Point => new LightPoint { Radius = 10, Shadow = { Enabled = true } },
            Mode.Spot => new LightSpot { Range = 10, AngleInner = 80, AngleOuter = 90, Shadow = { Enabled = true } },
            Mode.ProjectedSpot => new LightSpot
            {
                Range = 10, AngleInner = 80, AngleOuter = 90, Shadow = { Enabled = true },
                ProjectiveTexture = Texture.New2D(GraphicsDevice, 1, 1, PixelFormat.R8G8B8A8_UNorm, [Color.White]),
            },
            _ => new LightDirectional { Shadow = { Enabled = mode != Mode.DirectionalWithoutShadow } },
        };
        // Lights shine along -Z of their entity: turned 45 degrees about Y, toward -X-Z; local lights sit up that way
        var lightEntity = new Entity { Transform = { Rotation = Quaternion.RotationY(MathUtil.PiOverFour) } };
        if (mode is Mode.Point or Mode.Spot or Mode.ProjectedSpot)
            lightEntity.Transform.Position = new Vector3(1, 0, 1);
        lightEntity.Add(new LightComponent { Type = light, Intensity = 1 });
        TestScene.Entities.Add(lightEntity);
    }

    private void AddAlphaTestedBlocker()
    {
        var clear = Texture.New2D(GraphicsDevice, 1, 1, PixelFormat.R8G8B8A8_UNorm, [new Color(255, 255, 255, 0)]);
        var material = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(new ComputeTextureColor(clear)), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        });
        var plane = new PlaneProceduralModel { Size = new Vector2(0.4f, 0.4f), Normal = NormalDirection.UpZ, MaterialInstance = { Material = material } };
        TestScene.Entities.Add(new Entity(position: BlockerPosition)
        {
            new ModelComponent(new ProceduralModelDescriptor(plane).GenerateModel(Services)),
            new RayTracingModelSettings { AlphaTested = true, AlphaCutoff = 0.5f },
        });
    }

    // Models added after the first frames make the scene grow its top level and tables
    protected override void Update(Games.GameTime gameTime)
    {
        base.Update(gameTime);
        if (mode != Mode.GrowingScene || Renderer is null || FrameGameSystem.CurrentFrame != 5)
            return;
        for (int i = 0; i < 100; i++)
            AddPlane(new Vector3(-0.9f + i % 10 * 0.02f, -0.9f + i / 10 * 0.02f, -1), 0.01f, new ComputeColor(Color4.White));
    }

    private static (float Shadowed, float Lit) Run(Mode mode)
    {
        var game = new RayTracedShadowTest(mode);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");
        return (game.Pixel(ShadowedPixel, ShadowedPixel).R, game.Pixel(LitPixel, LitPixel).R);
    }

    [SkippableFact]
    public void DirectionalLightIsShadowedByTheBlocker()
    {
        var (shadowed, lit) = Run(Mode.Directional);
        Assert.True(lit > 0.3f, $"The floor out of the shadow is lit: {lit}");
        Assert.True(shadowed < 0.05f * lit, $"The floor behind the blocker is in its shadow: {shadowed} against {lit}");
    }

    [SkippableFact]
    public void LightWithoutShadowIsNotShadowed()
    {
        var (shadowed, lit) = Run(Mode.DirectionalWithoutShadow);
        Assert.True(lit > 0.3f, $"The floor is lit: {lit}");
        Assert.Equal(lit, shadowed, 0.02f);
    }

    [SkippableFact]
    public void AlphaTestedBlockerLetsLightThroughWhereItIsCut()
    {
        var (shadowed, lit) = Run(Mode.AlphaTestedBlocker);
        Assert.True(lit > 0.3f, $"The floor is lit: {lit}");
        Assert.Equal(lit, shadowed, 0.02f);
    }

    // Proves the shadow comes from rays: the view draws no shadow map, which would hold the blocker
    [SkippableFact]
    public void BlockerOutOfTheRayTracingSceneCastsNoShadow()
    {
        var (shadowed, lit) = Run(Mode.BlockerOutOfRayTracing);
        Assert.True(lit > 0.3f, $"The floor is lit: {lit}");
        Assert.Equal(lit, shadowed, 0.02f);
    }

    [SkippableFact]
    public void PointLightIsShadowedByTheBlocker()
    {
        var (shadowed, lit) = Run(Mode.Point);
        Assert.True(lit > 0.02f, $"The floor out of the shadow is lit: {lit}");
        Assert.True(shadowed < 0.05f * lit, $"The floor behind the blocker is in its shadow: {shadowed} against {lit}");
    }

    [SkippableFact]
    public void SpotLightIsShadowedByTheBlocker()
    {
        var (shadowed, lit) = Run(Mode.Spot);
        Assert.True(lit > 0.02f, $"The floor out of the shadow is lit: {lit}");
        Assert.True(shadowed < 0.05f * lit, $"The floor behind the blocker is in its shadow: {shadowed} against {lit}");
    }

    // A spot light with a projected texture cannot trace: the view keeps its shadow maps for it
    [SkippableFact]
    public void ProjectedSpotLightKeepsItsShadowMap()
    {
        var (shadowed, lit) = Run(Mode.ProjectedSpot);
        Assert.True(lit > 0.02f, $"The floor out of the shadow is lit: {lit}");
        Assert.True(shadowed < 0.2f * lit, $"The floor behind the blocker is in its shadow map: {shadowed} against {lit}");
    }

    [SkippableFact]
    public void ShadowsStayWhenTheSceneGrows()
    {
        var (shadowed, lit) = Run(Mode.GrowingScene);
        Assert.True(lit > 0.3f, $"The floor out of the shadow is lit: {lit}");
        Assert.True(shadowed < 0.05f * lit, $"The floor behind the blocker is in its shadow: {shadowed} against {lit}");
    }
}
