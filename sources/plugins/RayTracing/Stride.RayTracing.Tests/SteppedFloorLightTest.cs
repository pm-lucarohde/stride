// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Graphics.GeometricPrimitives;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks that large distant surfels on a floor with low steps gather as much light as those on a flat floor.</summary>
public class SteppedFloorLightTest(ITestOutputHelper output) : RayTracingGameTestBase
{
    protected override int CheckedFrame => 240;

    protected override void SetUpScene()
    {
        // The left half of the view shows a flat floor, the right half one with ridges of 4 cm
        var camera = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
        camera.Transform.Position = new Vector3(0, 0, 40);
        camera.Get<CameraComponent>().OrthographicSize = 8;
        camera.Get<CameraComponent>().FarClipPlane = 60;
        AddPlane(Vector3.Zero, 24, new ComputeColor(Color4.White));
        var white = CreateMaterial(Color4.White, Color4.Black);
        for (float x = 0.4f; x < 6; x += 0.6f)
            AddModel(new CubeProceduralModel { Size = new Vector3(0.18f, 12, 0.08f), MaterialInstance = { Material = white } }, new Vector3(x, 0, 0));

        // The lamp hangs above the middle, outside of the view, so both halves are equally far from it
        var lamp = AddModel(new PlaneProceduralModel { Size = new Vector2(3, 3), Normal = NormalDirection.UpZ, MaterialInstance = { Material = CreateMaterial(Color4.Black, new Color4(3, 3, 3, 1)) } }, new Vector3(0, 6, 4));
        lamp.Transform.Rotation = Quaternion.RotationY(MathF.PI);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });
    }

    private Material CreateMaterial(Color4 albedo, Color4 emissive) => Material.New(GraphicsDevice, new MaterialDescriptor
    {
        Attributes =
        {
            Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(albedo)),
            DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            Emissive = new MaterialEmissiveMapFeature(new ComputeColor(emissive)),
        },
    });

    private Entity AddModel(PrimitiveProceduralModelBase shape, Vector3 position)
    {
        var entity = new Entity(position: position) { new ModelComponent(new ProceduralModelDescriptor(shape).GenerateModel(Services)) };
        TestScene.Entities.Add(entity);
        return entity;
    }

    [SkippableFact]
    public void LowStepsDoNotDarkenDistantFloor()
    {
        var game = new SteppedFloorLightTest(output);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        // Columns next to the middle and the border are left out
        float Mean(int from, int to) => Enumerable.Range(from, to - from).SelectMany(x => Enumerable.Range(8, 48).Select(y => game.Pixel(x, y).G)).Average();
        float flat = Mean(6, 26), stepped = Mean(38, 58);
        output.WriteLine($"Flat floor {flat:F4}, stepped floor {stepped:F4}, ratio {stepped / flat:F3}");
        Assert.InRange(flat, 0.05f, 0.9f);
        Assert.InRange(stepped / flat, 0.96f, 1.04f);
    }
}
