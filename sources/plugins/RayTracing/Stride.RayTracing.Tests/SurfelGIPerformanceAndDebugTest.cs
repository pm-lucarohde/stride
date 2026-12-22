// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using Stride.Rendering.Colors;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;
using Xunit.Abstractions;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Verifies all surfel GI debug views, quality presets, memory budget and 1440p GPU performance.</summary>
public class SurfelGIPerformanceAndDebugTest : RayTracingGameTestBase
{
    private readonly ITestOutputHelper output;
    private readonly RayTracingDebugView debugView;
    private readonly bool benchmark1440p;
    private Entity movingBox;
    private ModelComponent skinnedModel;
    private SurfelGIMemoryReport memoryReport;
    private SurfelGITimings bestTimings;
    private float sumTotalGIMs;
    private int timingSamples;

    public SurfelGIPerformanceAndDebugTest(ITestOutputHelper output) : this(output, RayTracingDebugView.None, benchmark1440p: false)
    {
    }

    private SurfelGIPerformanceAndDebugTest(ITestOutputHelper output, RayTracingDebugView debugView, bool benchmark1440p)
    {
        this.output = output;
        this.debugView = debugView;
        this.benchmark1440p = benchmark1440p;
        if (benchmark1440p)
        {
            GraphicsDeviceManager.PreferredBackBufferWidth = 2560;
            GraphicsDeviceManager.PreferredBackBufferHeight = 1440;
            GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
        }
    }

    protected override int CheckedFrame => benchmark1440p ? 32 : 12;

    protected override void SetUpScene()
    {
        if (benchmark1440p)
        {
            SetUpBenchmarkScene();
            return;
        }

        Renderer.DebugView = debugView;
        Renderer.DebugMissColor = new Color4(0, 0, 0, 1);
        Renderer.ProfilingEnabled = true;
        var settings = Renderer.GlobalIllumination;
        settings.SurfelsEnabled = true;
        settings.MaxSurfels = 1024;
        settings.SurfelRayBudget = 4096;
        settings.ProbeGridSize = new Int3(4, 4, 12);
        settings.ProbeLevels = 1;
        settings.ProbesPerFrame = 192;
        settings.ProbeHysteresis = 0;

        AddAmbientLight(new Color3(0.35f, 0.35f, 0.35f));
        AddPlane(Vector3.Zero, 1.8f, new ComputeColor(Color4.White));
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });
    }

    private void SetUpBenchmarkScene()
    {
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        Renderer.GlobalIllumination.SurfelsEnabled = true;
        Renderer.ProfilingEnabled = true;

        // Perspective camera looking into an indoor/outdoor room with pillars, emissives, lights, alpha cutouts and skinning
        foreach (var entity in TestScene.Entities)
        {
            if (entity.Get<CameraComponent>() is { } cam)
            {
                cam.Projection = CameraProjectionMode.Perspective;
                cam.VerticalFieldOfView = 60;
                cam.NearClipPlane = 0.1f;
                cam.FarClipPlane = 100;
                entity.Transform.Position = new Vector3(0, 2.2f, 9.5f);
            }
        }

        var whiteMat = CreateMaterial(new Color4(0.8f, 0.8f, 0.8f, 1));
        var redMat = CreateMaterial(new Color4(0.85f, 0.15f, 0.15f, 1));
        var greenMat = CreateMaterial(new Color4(0.15f, 0.8f, 0.2f, 1));
        var emissiveMat = CreateMaterial(new Color4(1, 0.9f, 0.7f, 1), new Color4(4.0f, 3.2f, 2.0f, 1));

        // Room floor, back wall, side walls and ceiling opening
        AddBox(new Vector3(0, -0.25f, 0), new Vector3(16, 0.5f, 16), whiteMat);
        AddBox(new Vector3(0, 3.0f, -6), new Vector3(16, 6, 0.5f), whiteMat);
        AddBox(new Vector3(-7, 3.0f, 0), new Vector3(0.5f, 6, 16), redMat);
        AddBox(new Vector3(7, 3.0f, 0), new Vector3(0.5f, 6, 16), greenMat);
        AddBox(new Vector3(0, 6.0f, -2), new Vector3(12, 0.4f, 8), whiteMat);
        AddBox(new Vector3(0, 5.7f, -2), new Vector3(3.0f, 0.1f, 1.5f), emissiveMat);

        // Pillars and moving geometry
        for (int i = -2; i <= 2; i++)
            AddBox(new Vector3(i * 2.5f, 1.5f, -2.5f), new Vector3(0.7f, 3.0f, 0.7f), whiteMat);
        movingBox = AddBox(new Vector3(-1.5f, 1.0f, 1.0f), new Vector3(1.2f, 1.2f, 1.2f), whiteMat);

        // Alpha-tested cutout panels
        var cutoutTex = Texture.New2D(GraphicsDevice, 2, 2, PixelFormat.R8G8B8A8_UNorm,
            [new Color(40, 160, 40, 255), new Color(40, 160, 40, 0), new Color(40, 160, 40, 0), new Color(40, 160, 40, 255)]);
        var cutoutMat = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(new ComputeTextureColor(cutoutTex)), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        });
        for (int i = 0; i < 4; i++)
        {
            var e = AddBox(new Vector3(-3.5f + i * 2.3f, 1.0f, 2.5f), new Vector3(0.8f, 1.6f, 0.05f), cutoutMat);
            e.Add(new RayTracingModelSettings { AlphaTested = true, AlphaCutoff = 0.5f });
        }

        // Animated skinned mesh
        skinnedModel = new ModelComponent(CreateSimpleSkinnedModel(greenMat));
        TestScene.Entities.Add(new Entity(position: new Vector3(2.0f, 1.0f, 1.5f)) { skinnedModel });

        // Directional sun with shadow map + ambient sky + 16 local point lights + SurfelGI light
        AddAmbientLight(new Color3(0.15f, 0.18f, 0.25f));
        var sun = new Entity
        {
            new LightComponent
            {
                Type = new LightDirectional { Color = new ColorRgbProvider(new Color3(1, 0.95f, 0.85f)), Shadow = { Enabled = true, Size = LightShadowMapSize.Medium } },
                Intensity = 3.0f,
            },
        };
        sun.Transform.Rotation = Quaternion.RotationYawPitchRoll(0.5f, -0.7f, 0);
        TestScene.Entities.Add(sun);

        for (int i = 0; i < 16; i++)
        {
            var angle = i * MathF.Tau / 16.0f;
            TestScene.Entities.Add(new Entity(position: new Vector3(MathF.Cos(angle) * 4.5f, 2.5f, MathF.Sin(angle) * 4.5f))
            {
                new LightComponent
                {
                    Type = new LightPoint { Color = new ColorRgbProvider(new Color3(1.0f, 0.7f, 0.4f)), Radius = 4.0f },
                    Intensity = 2.5f,
                },
            });
        }
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
    }

    protected override void Draw(Games.GameTime gameTime)
    {
        if (benchmark1440p)
        {
            var f = FrameGameSystem.CurrentFrame;
            if (movingBox is not null)
                movingBox.Transform.Position = new Vector3(-1.5f + MathF.Sin(f * 0.15f) * 1.5f, 1.0f, 1.0f);
            if (skinnedModel?.Skeleton is { } sk)
                sk.NodeTransformations[1].Transform.Position = new Vector3(MathF.Sin(f * 0.2f) * 0.4f, 0, 0);
        }

        base.Draw(gameTime);

        if (benchmark1440p && Renderer is not null && FrameGameSystem.CurrentFrame >= 16)
        {
            var t = Renderer.LastTimings;
            if (t.TotalGIMs > 0)
            {
                sumTotalGIMs += t.TotalGIMs;
                timingSamples++;
                if (bestTimings.TotalGIMs == 0 || t.TotalGIMs < bestTimings.TotalGIMs)
                    bestTimings = t;
            }
        }
    }

    protected override void OnCheckedFrame()
    {
        memoryReport = Renderer.GetMemoryReport();
    }

    private Entity AddBox(Vector3 position, Vector3 size, Material material)
    {
        var box = new CubeProceduralModel { Size = size, MaterialInstance = { Material = material } };
        var entity = new Entity(position: position) { new ModelComponent(new ProceduralModelDescriptor(box).GenerateModel(Services)) };
        TestScene.Entities.Add(entity);
        return entity;
    }

    private Material CreateMaterial(Color4 albedo, Color4? emissive = null)
    {
        var descriptor = new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(albedo)), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        };
        if (emissive is { } e)
            descriptor.Attributes.Emissive = new MaterialEmissiveMapFeature(new ComputeColor(e));
        return Material.New(GraphicsDevice, descriptor);
    }

    private Model CreateSimpleSkinnedModel(Material material)
    {
        var skeleton = new Skeleton
        {
            Nodes =
            [
                new ModelNodeDefinition { Name = "Root", ParentIndex = -1, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Scale = Vector3.One, Rotation = Quaternion.Identity } },
                new ModelNodeDefinition { Name = "Bone0", ParentIndex = 0, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Scale = Vector3.One, Rotation = Quaternion.Identity } },
            ],
        };
        var verts = new[]
        {
            new SkinnedVertex { Position = new Vector3(-0.4f, -0.4f, 0), Normal = Vector3.UnitZ, BlendWeights = Vector4.UnitX },
            new SkinnedVertex { Position = new Vector3(0.4f, -0.4f, 0), Normal = Vector3.UnitZ, BlendWeights = Vector4.UnitX },
            new SkinnedVertex { Position = new Vector3(0.4f, 0.4f, 0), Normal = Vector3.UnitZ, BlendWeights = Vector4.UnitX },
            new SkinnedVertex { Position = new Vector3(-0.4f, 0.4f, 0), Normal = Vector3.UnitZ, BlendWeights = Vector4.UnitX },
        };
        ushort[] indices = [0, 2, 1, 0, 3, 2];
        var vb = Buffer.Vertex.New(GraphicsDevice, verts);
        var ib = Buffer.Index.New(GraphicsDevice, indices);
        var decl = new VertexDeclaration(
            VertexElement.Position<Vector3>(), VertexElement.Normal<Vector3>(), VertexElement.TextureCoordinate<Vector2>(),
            new VertexElement("BLENDINDICES", 0, PixelFormat.R8G8B8A8_UInt), new VertexElement("BLENDWEIGHT", 0, PixelFormat.R32G32B32A32_Float));
        var mesh = new Mesh
        {
            Name = "BenchSkinned",
            Draw = new MeshDraw { PrimitiveType = PrimitiveType.TriangleList, DrawCount = 6, VertexBuffers = [new VertexBufferBinding(vb, decl, 4)], IndexBuffer = new IndexBufferBinding(ib, false, 6) },
            Skinning = new MeshSkinningDefinition { Bones = [new MeshBoneDefinition { NodeIndex = 1, LinkToMeshMatrix = Matrix.Identity }] },
            MaterialIndex = 0,
            NodeIndex = 0,
            BoundingBox = new BoundingBox(new Vector3(-1), new Vector3(1)),
            BoundingSphere = new BoundingSphere(Vector3.Zero, 2),
        };
        mesh.Parameters.Set(MaterialKeys.HasSkinningPosition, true);
        mesh.Parameters.Set(MaterialKeys.HasSkinningNormal, true);
        return new Model { Skeleton = skeleton, Materials = { new MaterialInstance(material) }, Meshes = { mesh }, BoundingBox = mesh.BoundingBox, BoundingSphere = mesh.BoundingSphere };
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

    [SkippableTheory]
    [InlineData(RayTracingDebugView.Surfels)]
    [InlineData(RayTracingDebugView.GridHeatmap)]
    [InlineData(RayTracingDebugView.Variance)]
    [InlineData(RayTracingDebugView.RayCounts)]
    [InlineData(RayTracingDebugView.ProbeLevels)]
    [InlineData(RayTracingDebugView.IndirectDiffuse)]
    public void DebugViewsRenderNonBlackOnSceneSurface(RayTracingDebugView view)
    {
        var game = new SurfelGIPerformanceAndDebugTest(output, view, benchmark1440p: false);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var center = game.Pixel(Size / 2, Size / 2);
        Assert.True(center.R + center.G + center.B > 0.05f, $"Expected non-black debug view {view}, got {center}");
        Assert.True(game.memoryReport.TotalFixedBytes > 0);
    }

    [Fact]
    public void QualityPresetsScaleBudgetsMonotonically()
    {
        var low = new SurfelGISettings { Quality = SurfelGIQuality.Low };
        var medium = new SurfelGISettings { Quality = SurfelGIQuality.Medium };
        var high = new SurfelGISettings { Quality = SurfelGIQuality.High };

        Assert.True(low.MaxSurfels < medium.MaxSurfels && medium.MaxSurfels < high.MaxSurfels);
        Assert.True(low.SurfelRayBudget < medium.SurfelRayBudget && medium.SurfelRayBudget < high.SurfelRayBudget);
        Assert.True(low.ProbesPerFrame < medium.ProbesPerFrame && medium.ProbesPerFrame < high.ProbesPerFrame);
    }

    [SkippableFact]
    public void Benchmark1440pMeetsMemoryAndGpuTimeBudget()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "1440p GPU benchmark runs only when STRIDE_TESTS_GPU is set.");
        var game = new SurfelGIPerformanceAndDebugTest(output, RayTracingDebugView.None, benchmark1440p: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var m = game.memoryReport;
        var fixedMb = m.TotalFixedBytes / (1024.0 * 1024.0);
        var avgMs = game.timingSamples > 0 ? game.sumTotalGIMs / game.timingSamples : 0f;
        var b = game.bestTimings;
        output.WriteLine($"Memory (1440p Medium): Fixed={fixedMb:F2} MB (Probes={m.ProbesBytes / 1048576.0:F1}, Surfels={m.SurfelsBytes / 1048576.0:F1}, Grid={m.GridBytes / 1048576.0:F1}, Rays={m.RaysBytes / 1048576.0:F1}, Prepass={m.PrepassBytes / 1048576.0:F1}, Indirect={m.IndirectBytes / 1048576.0:F1}) | AS={m.AccelerationStructuresBytes / 1048576.0:F2} MB, Aux={m.ScratchAndTablesBytes / 1048576.0:F2} MB");
        output.WriteLine($"Timings (1440p Medium, {game.timingSamples} samples): avgGI={avgMs:F3} ms, bestGI={b.TotalGIMs:F3} ms (Probes={b.ProbesMs:F3}, UpdateGrid={b.SurfelUpdateAndGridMs:F3}, Trace={b.SurfelTraceMs:F3}, IntegrateShare={b.SurfelIntegrateAndShareMs:F3}, Apply={b.SurfelApplyMs:F3}) | Scene={b.SceneUpdateMs:F3} ms, Prepass+Shadow={b.PrepassMs:F3} ms");

        Assert.True(m.TotalFixedBytes < 128L * 1024 * 1024, $"Expected fixed memory < 128 MB at 1440p, got {fixedMb:F2} MB");
        Assert.True(game.timingSamples > 0, "Expected GPU timestamp samples.");
        Assert.True(avgMs <= 2.8f, $"Expected average Surfel GI <= 2.8 ms at 1440p, got avg={avgMs:F3} ms, best={b.TotalGIMs:F3} ms");
    }
}
