// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using System.Threading.Tasks;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Games;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using Stride.Graphics.Regression;
using Stride.Rendering.Compositing;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Traces camera rays through the ray tracing scene and reads the albedo of the hits back from the view.</summary>
public class HitAlbedoDebugViewTest : GameTestBase
{
    private const int Size = 64;
    // Late enough for the compacted sizes to be read back
    private const int CheckedFrame = 8;
    private static readonly Color4 MissColor = new(0, 1, 0, 1);

    private readonly bool textured;
    private ForwardRendererRayTracing renderer;
    private Texture checker;
    private Color[] pixels;
    private int instanceCount;
    private (int Total, int Compacted, int Waiting) bottomLevelCount;

    public HitAlbedoDebugViewTest() : this(false)
    {
    }

    private HitAlbedoDebugViewTest(bool textured)
    {
        this.textured = textured;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
        GraphicsDeviceManager.PreferredBackBufferWidth = Size;
        GraphicsDeviceManager.PreferredBackBufferHeight = Size;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();
        if (!RayTracingScene.IsSupported(GraphicsDevice, out _))
            return;

        var camera = new CameraComponent { Projection = CameraProjectionMode.Orthographic, OrthographicSize = 2, NearClipPlane = 0.1f, FarClipPlane = 10 };
        var compositor = GraphicsCompositorHelper.CreateDefault(false, camera: camera, clearColor: Color.Black);
        var original = (ForwardRenderer)compositor.SingleView;
        renderer = new ForwardRendererRayTracing
        {
            Clear = original.Clear,
            OpaqueRenderStage = original.OpaqueRenderStage,
            TransparentRenderStage = original.TransparentRenderStage,
            DebugView = RayTracingDebugView.HitAlbedo,
            DebugMissColor = MissColor,
        };
        foreach (var stage in original.ShadowMapRenderStages)
            renderer.ShadowMapRenderStages.Add(stage);
        compositor.SingleView = renderer;
        ((SceneCameraRenderer)compositor.Game).Child = renderer;
        SceneSystem.GraphicsCompositor = compositor;

        // A unit plane facing the camera covers the middle half of the view
        IComputeColor albedo = new ComputeColor(new Color4(1, 0, 0, 1));
        if (textured)
        {
            // Left half red, right half blue, wide enough that linear filtering keeps both away from the middle
            var texels = Enumerable.Range(0, 8).Select(i => i < 4 ? new Color(255, 0, 0, 255) : new Color(0, 0, 255, 255)).ToArray();
            checker = Texture.New2D(GraphicsDevice, texels.Length, 1, PixelFormat.R8G8B8A8_UNorm, texels);
            albedo = new ComputeTextureColor(checker);
        }
        var material = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(albedo), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        });
        var plane = new PlaneProceduralModel { Size = new Vector2(1, 1), Normal = NormalDirection.UpZ, MaterialInstance = { Material = material } };
        var scene = new Scene();
        scene.Entities.Add(new Entity { camera });
        camera.Entity.Transform.Position = new Vector3(0, 0, 5);
        // A second plane of the same model hides behind the first and shares its bottom level
        var model = new ProceduralModelDescriptor(plane).GenerateModel(Services);
        scene.Entities.Add(new Entity { new ModelComponent(model) });
        scene.Entities.Add(new Entity(position: new Vector3(0, 0, -1)) { new ModelComponent(model) });
        SceneSystem.SceneInstance = new SceneInstance(Services, scene);
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();
        FrameGameSystem.Draw(CheckedFrame, () => { });
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (renderer is null || FrameGameSystem.CurrentFrame != CheckedFrame)
            return;

        instanceCount = renderer.Scene.InstanceCount;
        bottomLevelCount = renderer.Scene.BottomLevelCount;
        using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
        var format = image.Description.Format;
        pixels = image.PixelBuffer[0].GetPixels<Color>();
        if (format is PixelFormat.B8G8R8A8_UNorm or PixelFormat.B8G8R8A8_UNorm_SRgb)
            pixels = pixels.Select(c => new Color(c.B, c.G, c.R, c.A)).ToArray();
    }

    protected override void Destroy()
    {
        checker?.Dispose();
        base.Destroy();
    }

    [SkippableFact]
    public void HitsShowTheMaterialColorAndMissesTheMissColor()
    {
        var game = new HitAlbedoDebugViewTest();
        RunGameTest(game);
        Skip.If(game.renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(2, game.instanceCount);
        Assert.Equal(1, game.bottomLevelCount.Total);
        Assert.Equal(0, game.bottomLevelCount.Waiting);
        AssertDominant(game.Pixel(Size / 2, Size / 2), 0);
        AssertDominant(game.Pixel(2, 2), 1);
    }

    [SkippableFact]
    public void HitsSampleTheAlbedoTextureAtTheirTextureCoordinates()
    {
        var game = new HitAlbedoDebugViewTest(textured: true);
        RunGameTest(game);
        Skip.If(game.renderer is null, "The device cannot trace rays inline with bindless tables.");

        AssertDominant(game.Pixel(Size / 2 - 8, Size / 2), 0);
        AssertDominant(game.Pixel(Size / 2 + 8, Size / 2), 2);
        AssertDominant(game.Pixel(Size - 3, Size / 2), 1);
    }

    private Color Pixel(int x, int y) => pixels[y * Size + x];

    private static void AssertDominant(Color color, int channel)
    {
        var values = new[] { color.R, color.G, color.B };
        Assert.True(values[channel] > 200 && values.Where((_, i) => i != channel).All(v => v < 40), $"Expected channel {channel} to dominate in {color}.");
    }
}
