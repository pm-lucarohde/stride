// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using Stride.Rendering.Colors;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Verifies local light reservoirs, shadow-map taps, model settings, alpha-test and skinned meshes.</summary>
public class RayTracingFeaturesTest : RayTracingGameTestBase
{
    private enum Mode
    {
        LocalLightReservoir,
        DirectionalShadowMap,
        ModelSettingsAndAlphaTest,
        SkinnedDeformationAndBones,
        EmissiveAreaLightSurfels,
        EmissiveAreaLightProbes,
        EmissiveAreaLightOccluded,
        EmissiveTextureSurfels,
        EmissiveTextureProbes,
    }

    private readonly Mode mode;
    private ModelComponent skinnedComponent;
    private uint[] surfelCounters;
    private int instanceCount;
    private int deformedCount;
    private int sunShadowCascades;
    private Vector3 linearEmissive;

    public RayTracingFeaturesTest() : this(Mode.LocalLightReservoir)
    {
    }

    private RayTracingFeaturesTest(Mode mode)
    {
        this.mode = mode;
    }

    protected override int CheckedFrame => mode switch
    {
        Mode.SkinnedDeformationAndBones => 14,
        Mode.EmissiveAreaLightSurfels or Mode.EmissiveAreaLightProbes or Mode.EmissiveAreaLightOccluded
            or Mode.EmissiveTextureSurfels or Mode.EmissiveTextureProbes => 24,
        _ => 12,
    };

    protected override void SetUpScene()
    {
        var settings = Renderer.GlobalIllumination;
        settings.SurfelsEnabled = true;
        settings.MaxSurfels = 1024;
        settings.SurfelRayBudget = 4096;
        settings.ProbeGridSize = new Int3(4, 4, 12);
        settings.ProbeLevels = 1;
        settings.ProbesPerFrame = 192;
        settings.ProbeHysteresis = 0;

        switch (mode)
        {
            case Mode.LocalLightReservoir:
                SetUpLocalLightReservoir();
                break;
            case Mode.DirectionalShadowMap:
                SetUpDirectionalShadowMap();
                break;
            case Mode.ModelSettingsAndAlphaTest:
                SetUpModelSettingsAndAlphaTest();
                break;
            case Mode.SkinnedDeformationAndBones:
                SetUpSkinnedDeformationAndBones();
                break;
            case Mode.EmissiveAreaLightSurfels:
                SetUpEmissiveAreaLight(surfelsEnabled: true, occluded: false);
                break;
            case Mode.EmissiveAreaLightProbes:
                SetUpEmissiveAreaLight(surfelsEnabled: false, occluded: false);
                break;
            case Mode.EmissiveAreaLightOccluded:
                SetUpEmissiveAreaLight(surfelsEnabled: true, occluded: true);
                break;
            case Mode.EmissiveTextureSurfels:
                SetUpEmissiveAreaLight(surfelsEnabled: true, occluded: false, textured: true);
                break;
            case Mode.EmissiveTextureProbes:
                SetUpEmissiveAreaLight(surfelsEnabled: false, occluded: false, textured: true);
                break;
        }
    }

    private void SetUpEmissiveAreaLight(bool surfelsEnabled, bool occluded, bool textured = false)
    {
        var settings = Renderer.GlobalIllumination;
        settings.SurfelsEnabled = surfelsEnabled;
        settings.ProbeSpacing = 0.5f;
        settings.ProbeGridSize = new Int3(4, 4, 24);
        settings.ProbeLevels = 1;
        settings.ProbesPerFrame = 384;
        settings.ProbeHysteresis = 0;

        // White receiver at z = 0 facing +Z; small 1x1 emissive panel behind the ortho camera at z = 5.5 facing -Z
        AddPlane(Vector3.Zero, 2.0f, new ComputeColor(Color4.White));
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });

        // The map glows only on its right half, as bright as the plain color over the whole panel
        var map = Texture.New2D(GraphicsDevice, 2, 2, PixelFormat.R32G32B32A32_Float,
                                [Vector4.Zero, new Vector4(2.0f, 1.6f, 1.0f, 1), Vector4.Zero, new Vector4(2.0f, 1.6f, 1.0f, 1)]);
        var emissiveMat = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(Color4.Black)),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
                Emissive = new MaterialEmissiveMapFeature(textured ? new ComputeTextureColor(map) : new ComputeColor(new Color4(1.0f, 0.8f, 0.5f, 1.0f)))
                {
                    Intensity = new ComputeFloat(40.0f),
                },
            },
        });
        var emParams = emissiveMat.Passes[0].Parameters;
        linearEmissive = (textured ? new Vector3(1.0f, 0.8f, 0.5f) : emParams.Get(MaterialKeys.EmissiveValue).ToVector3()) * emParams.Get(MaterialKeys.EmissiveIntensity);
        var emitterModel = new ProceduralModelDescriptor(new PlaneProceduralModel
        {
            Size = new Vector2(1.0f, 1.0f),
            Normal = NormalDirection.UpZ,
            MaterialInstance = { Material = emissiveMat },
        }).GenerateModel(Services);
        var emitter = new Entity(position: new Vector3(0, 0, 5.5f)) { new ModelComponent(emitterModel) };
        emitter.Transform.Rotation = Quaternion.RotationY(MathF.PI);
        TestScene.Entities.Add(emitter);

        if (occluded)
            AddPlane(new Vector3(0, 0, 5.2f), 2.5f, new ComputeColor(Color4.Black));
    }

    private void SetUpLocalLightReservoir()
    {
        // White receiver facing +Z in view; red wall on the left lit by local spot/point lights (10 > 8 candidates)
        AddPlane(Vector3.Zero, 1.8f, new ComputeColor(Color4.White));
        AddPlane(new Vector3(-1.0f, 0, 1.0f), 2.2f, new ComputeColor(new Color4(1, 0, 0, 1)), NormalDirection.UpX);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });

        // Spot light pointing -X directly at the red wall; full cone angles, the receiver at z=0 stays outside
        var spot = new Entity(position: new Vector3(0.2f, 0, 1.0f))
        {
            new LightComponent
            {
                Type = new LightSpot { Color = new ColorRgbProvider(new Color3(1, 1, 1)), Range = 3.0f, AngleInner = 50, AngleOuter = 80 },
                Intensity = 25.0f,
            },
        };
        spot.Transform.Rotation = Quaternion.RotationY(MathF.PI * 0.5f);
        TestScene.Entities.Add(spot);

        // Add 9 extra distant point lights so LocalLightCount > 8 exercises reservoir subsampling
        for (int i = 0; i < 9; i++)
        {
            TestScene.Entities.Add(new Entity(position: new Vector3(20 + i, 20, 20))
            {
                new LightComponent
                {
                    Type = new LightPoint { Color = new ColorRgbProvider(new Color3(0, 0, 1)), Radius = 0.5f },
                    Intensity = 1.0f,
                },
            });
        }
    }

    private void SetUpDirectionalShadowMap()
    {
        AddPlane(Vector3.Zero, 1.8f, new ComputeColor(Color4.White));
        // Red reflector wall on the left facing +X, illuminated by a shadow-mapped directional sun from +X
        AddPlane(new Vector3(-1.0f, 0, 1.0f), 2.2f, new ComputeColor(new Color4(1, 0, 0, 1)), NormalDirection.UpX);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });

        var sun = new Entity
        {
            new LightComponent
            {
                Type = new LightDirectional
                {
                    Color = new ColorRgbProvider(new Color3(1, 1, 1)),
                    Shadow = { Enabled = true, Size = LightShadowMapSize.Medium },
                },
                Intensity = 6.0f,
            },
        };
        // Light travels toward (-0.99, 0, +0.16) so it lights the red wall (+X normal) without directly hitting the +Z receiver
        sun.Transform.Rotation = Quaternion.RotationY(MathF.PI * 0.55f);
        TestScene.Entities.Add(sun);
    }

    private void SetUpModelSettingsAndAlphaTest()
    {
        Renderer.GlobalIllumination.Enabled = false;
        Renderer.DebugView = RayTracingDebugView.HitAlbedo;
        Renderer.DebugMissColor = new Color4(0, 0, 0, 1);

        // Excluded plane on the top-left: must not appear in HitAlbedo
        var excluded = AddPlane(new Vector3(-0.5f, 0.5f, 0), 0.7f, new ComputeColor(new Color4(1, 1, 0, 1)));
        excluded.Add(new RayTracingModelSettings { Enabled = false });

        // Proxy plane on the top-right: visual is blue, RT proxy is green
        var proxyTarget = AddPlane(new Vector3(0.5f, 0.5f, 0), 0.7f, new ComputeColor(new Color4(0, 0, 1, 1)));
        var greenMaterial = CreateColorMaterial(new Color4(0, 1, 0, 1));
        var proxyModel = new ProceduralModelDescriptor(new PlaneProceduralModel
        {
            Size = new Vector2(0.7f, 0.7f),
            Normal = NormalDirection.UpZ,
            MaterialInstance = { Material = greenMaterial },
        }).GenerateModel(Services);
        proxyTarget.Add(new RayTracingModelSettings { ProxyModel = proxyModel });

        // Alpha-tested plane in the bottom half (left half alpha=0 transparent, right half alpha=255 green) over red back plane
        AddPlane(new Vector3(0, -0.5f, -0.2f), 1.6f, new ComputeColor(new Color4(1, 0, 0, 1)));
        var cutoutTex = Texture.New2D(GraphicsDevice, 2, 1, PixelFormat.R8G8B8A8_UNorm, [new Color(0, 255, 0, 0), new Color(0, 255, 0, 255)]);
        var cutoutMat = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeTextureColor(cutoutTex)),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            },
        });
        var cutoutPlane = new PlaneProceduralModel { Size = new Vector2(1.4f, 0.7f), Normal = NormalDirection.UpZ, MaterialInstance = { Material = cutoutMat } };
        var cutoutEntity = new Entity(position: new Vector3(0, -0.5f, 0.2f))
        {
            new ModelComponent(new ProceduralModelDescriptor(cutoutPlane).GenerateModel(Services)),
            new RayTracingModelSettings { AlphaTested = true, AlphaCutoff = 0.5f },
        };
        TestScene.Entities.Add(cutoutEntity);
    }

    private void SetUpSkinnedDeformationAndBones()
    {
        Renderer.DebugView = RayTracingDebugView.HitAlbedo;
        Renderer.DebugMissColor = new Color4(0, 0, 0, 1);
        AddAmbientLight(new Color3(0.3f, 0.3f, 0.3f));
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });

        // Visible skinned quad shifted +0.5 along X by Bone0
        var greenMat = CreateColorMaterial(new Color4(0, 1, 0, 1));
        skinnedComponent = new ModelComponent(CreateSkinnedQuadModel(greenMat, new Vector3(0.5f, 0, 0)));
        TestScene.Entities.Add(new Entity { skinnedComponent });

        // Off-screen skinned quad behind the camera: must still be compute-deformed for ray tracing
        var offscreenComponent = new ModelComponent(CreateSkinnedQuadModel(greenMat, new Vector3(0.2f, 0, 0)));
        TestScene.Entities.Add(new Entity(position: new Vector3(0, 0, 8.0f)) { offscreenComponent });
    }

    protected override void Draw(Games.GameTime gameTime)
    {
        if (mode == Mode.SkinnedDeformationAndBones && skinnedComponent?.Skeleton is { } skeleton && FrameGameSystem.CurrentFrame is >= 6 and <= 10)
        {
            // Animate Bone0 smoothly to +0.5 along X so both BLAS refit and surfel bone deltas run
            var t = (FrameGameSystem.CurrentFrame - 5) / 5.0f;
            skeleton.NodeTransformations[1].Transform.Position = new Vector3(0.5f * t, 0, 0);
        }
        base.Draw(gameTime);
    }

    protected override void OnCheckedFrame()
    {
        instanceCount = Renderer.Scene.InstanceCount;
        deformedCount = Renderer.Scene.DeformedCount;
        sunShadowCascades = Renderer.Lighting.SunShadowCascadeCount;
        if (Renderer.SurfelGI is not null)
            surfelCounters = Renderer.SurfelGI.Counters.GetData<uint>(GraphicsContext.CommandList);
    }

    private Material CreateColorMaterial(Color4 color)
        => Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(color)), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        });

    private Model CreateSkinnedQuadModel(Material material, Vector3 initialBoneOffset)
    {
        var skeleton = new Skeleton
        {
            Nodes =
            [
                new ModelNodeDefinition { Name = "Root", ParentIndex = -1, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Scale = Vector3.One, Rotation = Quaternion.Identity } },
                new ModelNodeDefinition { Name = "Bone0", ParentIndex = 0, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Position = initialBoneOffset, Scale = Vector3.One, Rotation = Quaternion.Identity } },
            ],
        };
        var skinning = new MeshSkinningDefinition
        {
            Bones = [new MeshBoneDefinition { NodeIndex = 1, LinkToMeshMatrix = Matrix.Identity }],
        };

        var verts = new[]
        {
            new SkinnedVertex { Position = new Vector3(-0.35f, -0.35f, 0), Normal = Vector3.UnitZ, BlendWeights = Vector4.UnitX },
            new SkinnedVertex { Position = new Vector3(0.35f, -0.35f, 0), Normal = Vector3.UnitZ, BlendWeights = Vector4.UnitX },
            new SkinnedVertex { Position = new Vector3(0.35f, 0.35f, 0), Normal = Vector3.UnitZ, BlendWeights = Vector4.UnitX },
            new SkinnedVertex { Position = new Vector3(-0.35f, 0.35f, 0), Normal = Vector3.UnitZ, BlendWeights = Vector4.UnitX },
        };
        // Clockwise winding from +Z so the raster prepass does not backface-cull the quad
        ushort[] indices = [0, 2, 1, 0, 3, 2];
        var vb = Buffer.Vertex.New(GraphicsDevice, verts);
        var ib = Buffer.Index.New(GraphicsDevice, indices);
        var decl = new VertexDeclaration(
            VertexElement.Position<Vector3>(),
            VertexElement.Normal<Vector3>(),
            VertexElement.TextureCoordinate<Vector2>(),
            new VertexElement("BLENDINDICES", 0, PixelFormat.R8G8B8A8_UInt),
            new VertexElement("BLENDWEIGHT", 0, PixelFormat.R32G32B32A32_Float));

        var mesh = new Mesh
        {
            Name = "SkinnedQuad",
            Draw = new MeshDraw
            {
                PrimitiveType = PrimitiveType.TriangleList,
                DrawCount = indices.Length,
                VertexBuffers = [new VertexBufferBinding(vb, decl, verts.Length)],
                IndexBuffer = new IndexBufferBinding(ib, is32Bit: false, indices.Length),
            },
            Skinning = skinning,
            MaterialIndex = 0,
            NodeIndex = 0,
            BoundingBox = new BoundingBox(new Vector3(-1), new Vector3(1)),
            BoundingSphere = new BoundingSphere(Vector3.Zero, 2),
        };
        mesh.Parameters.Set(MaterialKeys.HasSkinningPosition, true);
        mesh.Parameters.Set(MaterialKeys.HasSkinningNormal, true);

        return new Model
        {
            Skeleton = skeleton,
            Materials = { new MaterialInstance(material) },
            Meshes = { mesh },
            BoundingBox = mesh.BoundingBox,
            BoundingSphere = mesh.BoundingSphere,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkinnedVertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 TexCoord;
        public uint BlendIndices;
        public Vector4 BlendWeights;
    }

    [SkippableFact]
    public void LocalLightsBounceThroughReservoirSampling()
    {
        var game = new RayTracingFeaturesTest(Mode.LocalLightReservoir);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var center = game.Pixel(Size / 2, Size / 2);
        Assert.True(center.R > 0.05f, $"Expected red indirect bounce from local spot light, got {center}");
        Assert.True(center.R > center.B * 3.0f, $"Expected red-tinted indirect bounce, got {center}");
    }

    [SkippableFact]
    public void DirectionalShadowMapTapsShadeBounce()
    {
        var game = new RayTracingFeaturesTest(Mode.DirectionalShadowMap);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.True(game.sunShadowCascades > 0, "Expected primary directional shadow map cascades to be captured.");
        var center = game.Pixel(Size / 2, Size / 2);
        Assert.True(center.R > 0.05f, $"Expected red indirect bounce under shadowed sun, got {center}");
        Assert.True(center.R > center.B * 2.0f, $"Expected red-tinted indirect bounce from sun-lit wall, got {center}");
    }

    [SkippableFact]
    public void ModelSettingsExcludeUseProxyAndAlphaTest()
    {
        var game = new RayTracingFeaturesTest(Mode.ModelSettingsAndAlphaTest);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        // 3 active RT instances: proxy, red back plane, alpha-tested cutout (excluded entity omitted)
        Assert.Equal(3, game.instanceCount);

        // Top-left (excluded): miss color (black)
        var topLeft = game.Pixel(Size / 4, Size / 4);
        Assert.True(topLeft.R < 0.05f && topLeft.G < 0.05f && topLeft.B < 0.05f, $"Expected miss on excluded model, got {topLeft}");

        // Top-right (proxy): green proxy instead of blue visual
        var topRight = game.Pixel(Size * 3 / 4, Size / 4);
        Assert.True(topRight.G > 0.7f && topRight.B < 0.1f, $"Expected green proxy albedo, got {topRight}");

        // Bottom-left (alpha=0 cutout): passes through to red back plane
        var bottomLeft = game.Pixel(Size * 3 / 8, Size * 3 / 4);
        Assert.True(bottomLeft.R > 0.7f && bottomLeft.G < 0.1f, $"Expected ray to pass alpha=0 cutout to red back plane, got {bottomLeft}");

        // Bottom-right (alpha=255 cutout): hits green alpha-tested plane
        var bottomRight = game.Pixel(Size * 5 / 8, Size * 3 / 4);
        Assert.True(bottomRight.G > 0.7f && bottomRight.R < 0.1f, $"Expected ray to hit opaque green cutout half, got {bottomRight}");
    }

    [SkippableFact]
    public void SkinnedAndOffscreenMeshesDeformIntoRayTracingAndSurfels()
    {
        var game = new RayTracingFeaturesTest(Mode.SkinnedDeformationAndBones);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        // Both on-screen and off-screen skinned quads must have active deformed BLASes
        Assert.Equal(2, game.deformedCount);
        Assert.NotNull(game.surfelCounters);
        Assert.True(game.surfelCounters[1] > 0, $"Expected surfels alive on skinned mesh, got {game.surfelCounters[1]}");

        // Bone0 shifted the quad to X in [0.15, 0.85]: right side hits green, left rest-pose area misses
        var hitPixel = game.Pixel(Size * 3 / 4, Size / 2);
        var missPixel = game.Pixel(Size * 5 / 16, Size / 2);
        Assert.True(hitPixel.G > 0.7f, $"Expected deformed skinned quad hit at shifted bone position, got {hitPixel}");
        Assert.True(missPixel.G < 0.05f, $"Expected miss at old rest-pose area, got {missPixel}");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void SmallEmissiveAreaLightMatchesAnalyticalIrradianceInSurfelsAndProbes(bool textured)
    {
        var surfels = new RayTracingFeaturesTest(textured ? Mode.EmissiveTextureSurfels : Mode.EmissiveAreaLightSurfels);
        RunGameTest(surfels);
        Skip.If(surfels.Renderer is null, "The device cannot trace rays inline with bindless tables.");
        var probes = new RayTracingFeaturesTest(textured ? Mode.EmissiveTextureProbes : Mode.EmissiveAreaLightProbes);
        RunGameTest(probes);
        var occluded = new RayTracingFeaturesTest(Mode.EmissiveAreaLightOccluded);
        RunGameTest(occluded);

        // Exact form factor of a centered 1x1 square at z = 5.5 onto (0, 0, 0)
        const float HalfSide = 0.5f;
        var aSurfel = HalfSide / 5.5f;
        var fSurfel = (4.0f / MathF.PI) * (aSurfel / MathF.Sqrt(1.0f + aSurfel * aSurfel)) * MathF.Atan(aSurfel / MathF.Sqrt(1.0f + aSurfel * aSurfel));
        var expectedSurfel = surfels.linearEmissive * fSurfel;

        // Nearest probe sits at z = 0.25 (distance 5.25 to the emitter)
        var aProbe = HalfSide / 5.25f;
        var fProbe = (4.0f / MathF.PI) * (aProbe / MathF.Sqrt(1.0f + aProbe * aProbe)) * MathF.Atan(aProbe / MathF.Sqrt(1.0f + aProbe * aProbe));
        var expectedProbe = probes.linearEmissive * fProbe;

        var surfelPixel = surfels.Pixel(Size / 2, Size / 2);
        var probePixel = probes.Pixel(Size / 2, Size / 2);
        var occludedPixel = occluded.Pixel(Size / 2, Size / 2);

        Assert.InRange(surfelPixel.R, expectedSurfel.X * 0.80f, expectedSurfel.X * 1.20f);
        Assert.InRange(surfelPixel.G, expectedSurfel.Y * 0.80f, expectedSurfel.Y * 1.20f);
        Assert.InRange(probePixel.R, expectedProbe.X * 0.80f, expectedProbe.X * 1.20f);
        Assert.InRange(probePixel.G, expectedProbe.Y * 0.80f, expectedProbe.Y * 1.20f);
        Assert.True(occludedPixel.R < 0.02f && occludedPixel.G < 0.02f, $"Expected occluded emissive receiver to stay dark, got {occludedPixel}");
    }
}
