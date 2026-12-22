// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Threading.Tasks;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Games;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using Stride.Graphics.Regression;
using Stride.Rendering.Colors;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.RayTracing.SurfelGI;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>A small game that renders a scene built in code through <see cref="ForwardRendererRayTracing"/> and reads one frame back.</summary>
/// <remarks>The orthographic camera at (0, 0, 5) looks down -Z and sees 2 × 2 world units.</remarks>
public abstract class RayTracingGameTestBase : GameTestBase
{
    protected const int Size = 64;

    protected RayTracingGameTestBase()
    {
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
        GraphicsDeviceManager.PreferredBackBufferWidth = Size;
        GraphicsDeviceManager.PreferredBackBufferHeight = Size;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
    }

    /// <summary>Gets the renderer, or null when the device cannot trace rays.</summary>
    protected ForwardRendererRayTracing Renderer { get; private set; }

    protected Scene TestScene { get; private set; }

    /// <summary>Gets the frame read back, by <see cref="OnCheckedFrame"/> and into <see cref="Pixels"/>.</summary>
    protected virtual int CheckedFrame => 8;

    /// <summary>Gets the back buffer of <see cref="CheckedFrame"/>, in linear colors.</summary>
    protected Color4[] Pixels { get; private set; }

    /// <summary>Gets whether the view tone maps and smooths edges as a game does; tests that read pixel values leave it off.</summary>
    protected virtual bool UsesPostEffects => false;

    protected override async Task LoadContent()
    {
        await base.LoadContent();
        if (!RayTracingScene.IsSupported(GraphicsDevice, out _))
            return;

        var camera = new CameraComponent { Projection = CameraProjectionMode.Orthographic, OrthographicSize = 2, NearClipPlane = 0.1f, FarClipPlane = 10 };
        var compositor = GraphicsCompositorHelper.CreateDefault(UsesPostEffects, camera: camera, clearColor: Color.Black);
        var original = (ForwardRenderer)compositor.SingleView;
        var gBufferStage = new RenderStage("GBuffer", "GBuffer");
        compositor.RenderStages.Add(gBufferStage);
        var meshFeature = compositor.RenderFeatures.OfType<MeshRenderFeature>().Single();

        Renderer = new ForwardRendererRayTracing
        {
            Clear = original.Clear,
            PostEffects = original.PostEffects,
            OpaqueRenderStage = original.OpaqueRenderStage,
            TransparentRenderStage = original.TransparentRenderStage,
            GBufferRenderStage = gBufferStage,
            LightProbes = false,
            GlobalIllumination = { MaxSurfels = 1024, SurfelRayBudget = 2048 },
        };
        foreach (var stage in original.ShadowMapRenderStages)
            Renderer.ShadowMapRenderStages.Add(stage);
        compositor.SingleView = Renderer;
        ((SceneCameraRenderer)compositor.Game).Child = Renderer;
        meshFeature.RenderFeatures.OfType<ForwardLightingRenderFeature>().Single()
            .LightRenderers.Add(new LightSurfelGIRenderer());
        SceneSystem.GraphicsCompositor = compositor;

        TestScene = new Scene();
        TestScene.Entities.Add(new Entity(position: new Vector3(0, 0, 5)) { camera });
        SetUpScene();
        SceneSystem.SceneInstance = new SceneInstance(Services, TestScene);
    }

    /// <summary>Adds the entities of the test to <see cref="TestScene"/> and sets up <see cref="Renderer"/>.</summary>
    protected abstract void SetUpScene();

    /// <summary>Reads what the test checks, after <see cref="CheckedFrame"/> is drawn.</summary>
    protected virtual void OnCheckedFrame()
    {
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();
        FrameGameSystem.Draw(CheckedFrame, () => { });
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (Renderer is null || FrameGameSystem.CurrentFrame != CheckedFrame)
            return;

        Pixels = ReadPixels(GraphicsDevice.Presenter.BackBuffer);
        OnCheckedFrame();
    }

    /// <summary>Reads an 8-bit color texture back, in linear colors.</summary>
    protected Color4[] ReadPixels(Texture texture)
    {
        using var image = texture.GetDataAsImage(GraphicsContext.CommandList);
        var format = image.Description.Format;
        var swap = format is PixelFormat.B8G8R8A8_UNorm or PixelFormat.B8G8R8A8_UNorm_SRgb;
        var srgb = format.IsSRgb;
        return image.PixelBuffer[0].GetPixels<Color>().Select(c =>
        {
            var color = swap ? new Color(c.B, c.G, c.R, c.A) : c;
            var value = color.ToColor4();
            return srgb ? value.ToLinear() : value;
        }).ToArray();
    }

    protected override void Destroy()
    {
        Renderer?.Dispose();
        base.Destroy();
    }

    protected Color4 Pixel(int x, int y) => Pixels[y * Size + x];

    /// <summary>Adds a plane of the given size and albedo, facing +Z unless another normal is given.</summary>
    protected Entity AddPlane(Vector3 position, float size, IComputeColor albedo, NormalDirection normal = NormalDirection.UpZ)
    {
        var material = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(albedo), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        });
        var plane = new PlaneProceduralModel { Size = new Vector2(size, size), Normal = normal, MaterialInstance = { Material = material } };
        var entity = new Entity(position: position) { new ModelComponent(new ProceduralModelDescriptor(plane).GenerateModel(Services)) };
        TestScene.Entities.Add(entity);
        return entity;
    }

    protected void AddAmbientLight(Color3 color)
    {
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightAmbient { Color = new ColorRgbProvider(color) }, Intensity = 1 } });
    }
}
