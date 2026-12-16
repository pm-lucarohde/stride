// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Renders a red plane whose texture cuts away one half in front of a green wall, with surfel GI on.</summary>
public class SurfelPrepassAlphaTest : RayTracingGameTestBase
{
    protected override void SetUpScene()
    {
        AddAmbientLight(new Color3(1, 1, 1));
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });
        AddPlane(new Vector3(0, 0, -1), 3, new ComputeColor(new Color4(0, 1, 0, 1)));

        const int TextureSize = 64;
        var pixels = new Color[TextureSize * TextureSize];
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = i % TextureSize < TextureSize / 2 ? new Color(255, 0, 0, 0) : new Color(255, 0, 0, 255);
        var texture = Texture.New2D(GraphicsDevice, TextureSize, TextureSize, PixelFormat.R8G8B8A8_UNorm, pixels);
        var material = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeTextureColor(texture)),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
                Transparency = new MaterialTransparencyCutoffFeature(),
            },
        });
        var plane = new PlaneProceduralModel { Size = new Vector2(3, 3), Normal = NormalDirection.UpZ, MaterialInstance = { Material = material } };
        TestScene.Entities.Add(new Entity { new ModelComponent(new ProceduralModelDescriptor(plane).GenerateModel(Services)) });
    }

    // The light prepass writes depth: where it ignored the cut, the wall behind failed the depth test and the clear color showed
    [SkippableFact]
    public void TheWallShowsWhereTheAlphaTestCutsThePlane()
    {
        var game = new SurfelPrepassAlphaTest();
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var left = game.Pixel(Size / 4, Size / 2);
        var right = game.Pixel(Size * 3 / 4, Size / 2);
        var (cut, kept) = left.G > left.R ? (left, right) : (right, left);
        Assert.True(cut.G > 0.5f && cut.R < 0.2f, $"The cut half shows {cut} instead of the green wall.");
        Assert.True(kept.R > 0.5f && kept.G < 0.2f, $"The kept half shows {kept} instead of the red plane.");
    }
}
