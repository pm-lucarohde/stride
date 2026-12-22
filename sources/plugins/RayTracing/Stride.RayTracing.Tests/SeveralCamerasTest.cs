// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Games;
using Stride.Graphics;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks that cameras far from each other get the same light from one renderer, and that a camera that stops frees its share.</summary>
public class SeveralCamerasTest(ITestOutputHelper output) : RayTracingGameTestBase
{
    private const int StopFrame = 40;
    private static readonly Vector3 SecondRoom = new(300, 0, 0);

    private Texture secondView;
    private Color4[] secondPixels;
    private Color4[] firstPixels;
    private SceneRendererCollection cameras;
    private int camerasBefore, camerasAfter;
    private long memoryBefore, memoryAfter;

    protected override int CheckedFrame => 80;

    protected override void SetUpScene()
    {
        foreach (var room in new[] { Vector3.Zero, SecondRoom })
        {
            AddPlane(room, 2, new ComputeColor(Color4.White));
            var lamp = new PlaneProceduralModel { Size = new Vector2(1), Normal = Graphics.GeometricPrimitives.NormalDirection.UpZ, MaterialInstance = { Material = CreateLampMaterial() } };
            TestScene.Entities.Add(new Entity(position: room + new Vector3(0, 0, 5.5f), rotation: Quaternion.RotationY(MathUtil.Pi))
            {
                new ModelComponent(new ProceduralModelDescriptor(lamp).GenerateModel(Services)),
            });
        }
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });

        // The second camera draws into a texture, through the same renderer as the first
        var compositor = SceneSystem.GraphicsCompositor;
        var slot = new SceneCameraSlot();
        compositor.Cameras.Add(slot);
        var firstCamera = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null).Get<CameraComponent>();
        TestScene.Entities.Add(new Entity(position: SecondRoom + new Vector3(0, 0, 5))
        {
            new CameraComponent
            {
                Projection = firstCamera.Projection, OrthographicSize = firstCamera.OrthographicSize,
                NearClipPlane = firstCamera.NearClipPlane, FarClipPlane = firstCamera.FarClipPlane, Slot = slot.ToSlotId(),
            },
        });
        secondView = Texture.New2D(GraphicsDevice, Size, Size, GraphicsDevice.Presenter.BackBuffer.ViewFormat, TextureFlags.ShaderResource | TextureFlags.RenderTarget);
        cameras = new SceneRendererCollection
        {
            compositor.Game,
            new RenderTextureSceneRenderer { RenderTexture = secondView, Child = new SceneCameraRenderer { Camera = slot, Child = Renderer } },
        };
        compositor.Game = cameras;
    }

    private Material CreateLampMaterial() => Material.New(GraphicsDevice, new MaterialDescriptor
    {
        Attributes =
        {
            Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(Color4.Black)),
            DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            Emissive = new MaterialEmissiveMapFeature(new ComputeColor(Color4.White)) { Intensity = new ComputeFloat(40) },
        },
    });

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (Renderer is null || FrameGameSystem.CurrentFrame != StopFrame)
            return;
        firstPixels = ReadPixels(GraphicsDevice.Presenter.BackBuffer);
        secondPixels = ReadPixels(secondView);
        camerasBefore = Renderer.CameraCount;
        memoryBefore = Renderer.GetMemoryReport().SurfelsBytes;
        cameras.Children.RemoveAt(1);
    }

    protected override void OnCheckedFrame()
    {
        camerasAfter = Renderer.CameraCount;
        memoryAfter = Renderer.GetMemoryReport().SurfelsBytes;
    }

    protected override void Destroy()
    {
        secondView?.Dispose();
        base.Destroy();
    }

    [SkippableFact]
    public void EachCameraGetsItsOwnLight()
    {
        var game = new SeveralCamerasTest(output);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        static float Center(Color4[] pixels) => Enumerable.Range(24, 16).SelectMany(y => Enumerable.Range(24, 16).Select(x => pixels[y * Size + x].G)).Average();
        float first = Center(game.firstPixels), second = Center(game.secondPixels);
        output.WriteLine($"First camera {first:F4}, second camera {second:F4}, cameras {game.camerasBefore} then {game.camerasAfter}");
        Assert.InRange(first, 0.2f, 0.9f);
        Assert.InRange(second / first, 0.93f, 1.07f);
        Assert.Equal(2, game.camerasBefore);
        Assert.Equal(1, game.camerasAfter);
        Assert.True(game.memoryAfter < game.memoryBefore, "The stopped camera kept its surfels.");
    }
}
