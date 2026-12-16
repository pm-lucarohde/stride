// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Graphics;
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

/// <summary>Realistic indoor/outdoor 1440p test scene measuring A/B frame times, GPU timestamps, memory and per-frame allocations.</summary>
public class RealisticSceneBenchmarkTest : RayTracingGameTestBase
{
    // Phase B replays the frames of phase A with GI on, so both time the same stretch of the tour
    private const int PhaseAWarmupStart = 25;
    private const int PhaseAWarmupEnd = 45;
    private const int PhaseAEnd = 75;
    private const int PhaseBStart = PhaseAEnd + 1;
    private const int PhaseBWarmupEnd = PhaseBStart + (PhaseAWarmupEnd - PhaseAWarmupStart);
    private const int PhaseBEnd = PhaseBStart + (PhaseAEnd - PhaseAWarmupStart);

    private readonly ITestOutputHelper output;
    private readonly MultisampleCount msaa;
    private readonly bool runAbBenchmark;
    private readonly List<Entity> movingObjects = [];
    private readonly List<ModelComponent> skinnedModels = [];
    private Entity cameraEntity;
    private long lastFrameTimestamp;
    private long lastFrameAllocatedBytes;
    private double sumFrameMsOff;
    private int countFrameOff;
    private long sumAllocOff;
    private double sumFrameMsOn;
    private int countFrameOn;
    private long sumAllocOn;
    private float sumTotalGIMs;
    private int timingSamples;
    private SurfelGITimings bestTimings;
    private SurfelGITimings sumTimings;
    private SurfelGIMemoryReport memoryReport;
    private int totalTriangles;
    private int totalInstances;

    public RealisticSceneBenchmarkTest(ITestOutputHelper output) : this(output, MultisampleCount.None, runAbBenchmark: true)
    {
    }

    private RealisticSceneBenchmarkTest(ITestOutputHelper output, MultisampleCount msaa, bool runAbBenchmark)
    {
        this.output = output;
        this.msaa = msaa;
        this.runAbBenchmark = runAbBenchmark;
        GraphicsDeviceManager.PreferredBackBufferWidth = 2560;
        GraphicsDeviceManager.PreferredBackBufferHeight = 1440;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    // The back buffer read-back of the checked frame stays out of the timed frames
    protected override int CheckedFrame => runAbBenchmark ? PhaseBEnd + 1 : 32;

    protected override void SetUpScene()
    {
        Renderer.MSAALevel = msaa;
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        Renderer.GlobalIllumination.SurfelsEnabled = true;
        Renderer.GlobalIllumination.Enabled = true;
        Renderer.ProfilingEnabled = true;

        foreach (var entity in TestScene.Entities)
        {
            if (entity.Get<CameraComponent>() is { } cam)
            {
                cameraEntity = entity;
                cam.Projection = CameraProjectionMode.Perspective;
                cam.VerticalFieldOfView = 60;
                cam.NearClipPlane = 0.1f;
                cam.FarClipPlane = 120;
                entity.Transform.Position = new Vector3(0, 3.0f, 15.0f);
            }
        }

        // Textured and colored PBR materials for indoor atrium and outdoor courtyard
        var stoneTex = CreateCheckerTexture(256, new Color(210, 204, 194, 255), new Color(175, 168, 158, 255), 32);
        var brickTex = CreateCheckerTexture(256, new Color(190, 72, 54, 255), new Color(152, 52, 38, 255), 16);
        var woodTex = CreateStripeTexture(256, new Color(156, 114, 76, 255), new Color(122, 86, 54, 255), 8);
        var foliageTex = CreateFoliageCutoutTexture(128);

        var stoneMat = CreateTexturedMaterial(stoneTex);
        var terracottaMat = CreateTexturedMaterial(brickTex);
        var woodMat = CreateTexturedMaterial(woodTex);
        var cobaltMat = CreateColorMaterial(new Color4(0.18f, 0.34f, 0.78f, 1));
        var plasterMat = CreateColorMaterial(new Color4(0.84f, 0.81f, 0.76f, 1));
        var bronzeMat = CreateColorMaterial(new Color4(0.72f, 0.56f, 0.34f, 1));
        var emissiveWarmMat = CreateColorMaterial(new Color4(1, 0.92f, 0.78f, 1), new Color4(5.0f, 3.8f, 2.2f, 1));
        var emissiveCyanMat = CreateColorMaterial(new Color4(0.6f, 0.95f, 1, 1), new Color4(1.4f, 3.8f, 4.5f, 1));
        var foliageMat = CreateTexturedMaterial(foliageTex);

        // Shared procedural models so BLAS cache deduplicates instanced architecture and props
        var columnModel = BuildModel(new CylinderProceduralModel { Radius = 0.45f, Height = 7.0f, Tessellation = 24, MaterialInstance = { Material = plasterMat } });
        var teapotModel = BuildModel(new TeapotProceduralModel { Size = 1.1f, Tessellation = 10, MaterialInstance = { Material = bronzeMat } });
        var teapotProxy = BuildModel(new CubeProceduralModel { Size = new Vector3(1.1f, 0.8f, 0.8f), MaterialInstance = { Material = bronzeMat } });
        var torusModel = BuildModel(new TorusProceduralModel { Radius = 0.65f, Thickness = 0.22f, Tessellation = 28, MaterialInstance = { Material = cobaltMat } });
        var sphereModel = BuildModel(new SphereProceduralModel { Radius = 0.55f, Tessellation = 24, MaterialInstance = { Material = plasterMat } });
        var dynamicSphereModel = BuildModel(new SphereProceduralModel { Radius = 0.7f, Tessellation = 20, MaterialInstance = { Material = terracottaMat } });
        var leafCardModel = BuildModel(new CubeProceduralModel { Size = new Vector3(1.4f, 1.8f, 0.04f), MaterialInstance = { Material = foliageMat } });

        // Indoor atrium floor, colored bounce walls, mezzanine and skylight rafters
        AddBox(new Vector3(0, -0.25f, 0), new Vector3(28, 0.5f, 42), stoneMat);
        AddBox(new Vector3(0, 4.0f, -14), new Vector3(28, 8.0f, 0.6f), plasterMat);
        AddBox(new Vector3(-13.7f, 4.0f, -2), new Vector3(0.6f, 8.0f, 24), terracottaMat);
        AddBox(new Vector3(13.7f, 4.0f, -2), new Vector3(0.6f, 8.0f, 24), cobaltMat);
        AddBox(new Vector3(0, 7.8f, -9), new Vector3(28, 0.5f, 10), plasterMat);
        AddBox(new Vector3(-9.5f, 7.8f, 2), new Vector3(9, 0.5f, 12), plasterMat);
        AddBox(new Vector3(9.5f, 7.8f, 2), new Vector3(9, 0.5f, 12), plasterMat);
        AddBox(new Vector3(0, 4.0f, -11), new Vector3(26, 0.4f, 5), woodMat);

        // Outdoor courtyard pergola beams and perimeter walls
        for (int i = 0; i < 10; i++)
            AddBox(new Vector3(-9 + i * 2.0f, 6.4f, 13.5f), new Vector3(0.35f, 0.45f, 10.0f), woodMat);
        AddBox(new Vector3(-13.7f, 1.6f, 14), new Vector3(0.6f, 3.2f, 12), stoneMat);
        AddBox(new Vector3(13.7f, 1.6f, 14), new Vector3(0.6f, 3.2f, 12), stoneMat);
        AddBox(new Vector3(0, 0.3f, 8.5f), new Vector3(14, 0.6f, 3.5f), stoneMat);

        // Colonnade: 16 fluted columns + upper arch beams
        for (int row = 0; row < 8; row++)
        {
            var z = -10.0f + row * 3.2f;
            AddModel(columnModel, new Vector3(-7.0f, 3.5f, z));
            AddModel(columnModel, new Vector3(7.0f, 3.5f, z));
        }
        AddBox(new Vector3(-7.0f, 7.2f, 1.2f), new Vector3(1.1f, 0.7f, 25.0f), plasterMat);
        AddBox(new Vector3(7.0f, 7.2f, 1.2f), new Vector3(1.1f, 0.7f, 25.0f), plasterMat);

        // Detailed static props (teapots with low-poly RT proxies, toruses and spheres)
        for (int i = 0; i < 12; i++)
        {
            var x = -5.5f + (i % 6) * 2.2f;
            var z = -9.0f + (i / 6) * 5.0f;
            var teapot = AddModel(teapotModel, new Vector3(x, 0.8f, z));
            if ((i & 1) == 0)
                teapot.Add(new RayTracingModelSettings { ProxyModel = teapotProxy });
            AddModel(torusModel, new Vector3(x, 4.8f, -10.5f + (i / 6) * 2.0f));
        }
        for (int i = 0; i < 16; i++)
        {
            var angle = i * MathF.Tau / 16.0f;
            AddModel(sphereModel, new Vector3(MathF.Cos(angle) * 5.2f, 0.6f, MathF.Sin(angle) * 5.2f));
        }

        // Emissive skylight strips, wall sconces and floor bollards
        for (int i = 0; i < 4; i++)
            AddBox(new Vector3(-4.5f + i * 3.0f, 7.45f, -9.0f), new Vector3(1.8f, 0.12f, 0.45f), emissiveWarmMat);
        for (int i = 0; i < 6; i++)
            AddBox(new Vector3(-13.2f + (i % 2) * 26.4f, 3.2f, -9.0f + (i / 2) * 6.0f), new Vector3(0.15f, 1.2f, 0.35f), emissiveCyanMat);

        // 24 alpha-tested foliage cards in indoor planter boxes and courtyard clusters
        for (int i = 0; i < 24; i++)
        {
            var side = (i % 2 == 0) ? -1f : 1f;
            var z = -8.0f + (i / 2) * 2.0f;
            var x = side * (9.2f + (i % 3) * 0.7f);
            var plant = AddModel(leafCardModel, new Vector3(x, 1.0f, z));
            plant.Transform.Rotation = Quaternion.RotationY((i * 0.73f) % MathF.Tau);
            plant.Add(new RayTracingModelSettings { AlphaTested = true, AlphaCutoff = 0.5f });
        }

        // 8 moving dynamic objects inside the atrium
        for (int i = 0; i < 8; i++)
        {
            var angle = i * MathF.Tau / 8.0f;
            movingObjects.Add(AddModel(dynamicSphereModel, new Vector3(MathF.Cos(angle) * 3.5f, 2.2f, MathF.Sin(angle) * 3.5f)));
        }

        // 4 animated multi-bone skinned meshes: 2 on-screen and 2 off-screen behind the camera
        Vector3[] skinnedPositions = [new(-2.8f, 0, 2.5f), new(2.8f, 0, -1.5f), new(-3.0f, 0, 21.0f), new(3.0f, 0, 22.0f)];
        for (int i = 0; i < skinnedPositions.Length; i++)
        {
            var model = CreateArticulatedSkinnedModel(i % 2 == 0 ? terracottaMat : cobaltMat);
            var comp = new ModelComponent(model);
            var entity = new Entity(position: skinnedPositions[i]) { comp };
            TestScene.Entities.Add(entity);
            skinnedModels.Add(comp);
            CountModelGeometry(model);
        }

        // Shadowed directional sun + ambient sky + 24 local point lights + 8 spot lights + SurfelGI light
        AddAmbientLight(new Color3(0.12f, 0.16f, 0.24f));
        var sun = new Entity
        {
            new LightComponent
            {
                Type = new LightDirectional { Color = new ColorRgbProvider(new Color3(1.0f, 0.94f, 0.84f)), Shadow = { Enabled = true, Size = LightShadowMapSize.Large } },
                Intensity = 3.5f,
            },
        };
        sun.Transform.Rotation = Quaternion.RotationYawPitchRoll(0.45f, -0.78f, 0);
        TestScene.Entities.Add(sun);

        for (int i = 0; i < 24; i++)
        {
            var col = i % 6;
            var row = i / 6;
            var x = -10.0f + col * 4.0f;
            var z = -10.0f + row * 7.5f;
            var tint = (i % 3) switch { 0 => new Color3(1.0f, 0.72f, 0.42f), 1 => new Color3(0.55f, 0.85f, 1.0f), _ => new Color3(0.95f, 0.9f, 0.8f) };
            TestScene.Entities.Add(new Entity(position: new Vector3(x, 3.2f, z))
            {
                new LightComponent { Type = new LightPoint { Color = new ColorRgbProvider(tint), Radius = 6.0f }, Intensity = 2.5f },
            });
        }
        for (int i = 0; i < 8; i++)
        {
            var spot = new Entity(position: new Vector3(-7.0f + i * 2.0f, 6.2f, -4.0f + (i % 2) * 8.0f))
            {
                new LightComponent { Type = new LightSpot { Color = new ColorRgbProvider(new Color3(1.0f, 0.88f, 0.7f)), Range = 10.0f }, Intensity = 4.0f },
            };
            spot.Transform.Rotation = Quaternion.RotationX(-MathF.PI * 0.45f);
            TestScene.Entities.Add(spot);
        }
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
    }

    protected override void Draw(Games.GameTime gameTime)
    {
        var f = FrameGameSystem.CurrentFrame;
        if (runAbBenchmark && Renderer is not null)
        {
            if (f == PhaseAWarmupStart)
                Renderer.GlobalIllumination.Enabled = false;
            else if (f == PhaseBStart)
                Renderer.GlobalIllumination.Enabled = true;
        }

        // Deterministic camera tour and animation repeated identically across both measured A/B phases
        var phaseFrame = runAbBenchmark
            ? (f < PhaseBStart ? Math.Max(0, f - PhaseAWarmupStart) : f - PhaseBStart)
            : f;
        var t = phaseFrame * 0.04f;
        if (cameraEntity is not null)
        {
            cameraEntity.Transform.Position = new Vector3(MathF.Sin(t * 0.7f) * 3.5f, 2.8f + MathF.Sin(t * 0.5f) * 0.5f, 14.5f - phaseFrame * 0.14f);
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(MathF.Sin(t * 0.5f) * 0.2f, -0.1f, 0);
        }
        for (int i = 0; i < movingObjects.Count; i++)
        {
            var a = i * MathF.Tau / movingObjects.Count + t;
            movingObjects[i].Transform.Position = new Vector3(MathF.Cos(a) * 3.5f, 2.0f + MathF.Sin(t * 2 + i) * 0.6f, MathF.Sin(a) * 3.5f);
        }
        for (int i = 0; i < skinnedModels.Count; i++)
        {
            if (skinnedModels[i].Skeleton is { } sk && sk.NodeTransformations.Length > 3)
            {
                sk.NodeTransformations[1].Transform.Rotation = Quaternion.RotationZ(MathF.Sin(t * 2.5f + i) * 0.35f);
                sk.NodeTransformations[2].Transform.Rotation = Quaternion.RotationX(MathF.Cos(t * 2.0f + i) * 0.3f);
                sk.NodeTransformations[3].Transform.Position = new Vector3(MathF.Sin(t * 3.0f + i) * 0.25f, 1.0f, 0);
            }
        }

        var startTs = Stopwatch.GetTimestamp();
        var startAlloc = GC.GetAllocatedBytesForCurrentThread();
        base.Draw(gameTime);
        var elapsedMs = (Stopwatch.GetTimestamp() - startTs) * 1000.0 / Stopwatch.Frequency;
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - startAlloc;
        lastFrameTimestamp = startTs;
        lastFrameAllocatedBytes = allocBytes;

        if (runAbBenchmark)
        {
            if (f > PhaseAWarmupEnd && f <= PhaseAEnd)
            {
                sumFrameMsOff += elapsedMs;
                sumAllocOff += allocBytes;
                countFrameOff++;
            }
            else if (f > PhaseBWarmupEnd && f <= PhaseBEnd)
            {
                sumFrameMsOn += elapsedMs;
                sumAllocOn += allocBytes;
                countFrameOn++;
                RecordTimingsSample();
            }
        }
        else if (f >= 16)
        {
            RecordTimingsSample();
        }
    }

    private void RecordTimingsSample()
    {
        if (Renderer is null)
            return;
        var tm = Renderer.LastTimings;
        if (tm.TotalGIMs <= 0)
            return;
        sumTotalGIMs += tm.TotalGIMs;
        sumTimings = new SurfelGITimings(
            sumTimings.SceneUpdateMs + tm.SceneUpdateMs,
            sumTimings.PrepassMs + tm.PrepassMs,
            sumTimings.ProbesMs + tm.ProbesMs,
            sumTimings.SurfelUpdateAndGridMs + tm.SurfelUpdateAndGridMs,
            sumTimings.SurfelTraceMs + tm.SurfelTraceMs,
            sumTimings.SurfelIntegrateAndShareMs + tm.SurfelIntegrateAndShareMs,
            sumTimings.SurfelApplyMs + tm.SurfelApplyMs);
        timingSamples++;
        if (bestTimings.TotalGIMs == 0 || tm.TotalGIMs < bestTimings.TotalGIMs)
            bestTimings = tm;
    }

    protected override void OnCheckedFrame()
    {
        memoryReport = Renderer.GetMemoryReport();
    }

    private Model BuildModel(IProceduralModel procedural)
    {
        return new ProceduralModelDescriptor(procedural).GenerateModel(Services);
    }

    private Entity AddBox(Vector3 position, Vector3 size, Material material)
    {
        var model = BuildModel(new CubeProceduralModel { Size = size, MaterialInstance = { Material = material } });
        return AddModel(model, position);
    }

    private Entity AddModel(Model model, Vector3 position)
    {
        var entity = new Entity(position: position) { new ModelComponent(model) };
        TestScene.Entities.Add(entity);
        CountModelGeometry(model);
        return entity;
    }

    private void CountModelGeometry(Model model)
    {
        totalInstances++;
        foreach (var mesh in model.Meshes)
            totalTriangles += mesh.Draw.DrawCount / 3;
    }

    private Material CreateColorMaterial(Color4 albedo, Color4? emissive = null)
    {
        var descriptor = new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(albedo)), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        };
        if (emissive is { } e)
            descriptor.Attributes.Emissive = new MaterialEmissiveMapFeature(new ComputeColor(e));
        return Material.New(GraphicsDevice, descriptor);
    }

    private Material CreateTexturedMaterial(Texture texture)
    {
        return Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(new ComputeTextureColor(texture)), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        });
    }

    private Texture CreateCheckerTexture(int size, Color a, Color b, int cell)
    {
        var pixels = new Color[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                pixels[y * size + x] = (((x / cell) ^ (y / cell)) & 1) == 0 ? a : b;
        return Texture.New2D(GraphicsDevice, size, size, PixelFormat.R8G8B8A8_UNorm, pixels);
    }

    private Texture CreateStripeTexture(int size, Color a, Color b, int stripe)
    {
        var pixels = new Color[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                pixels[y * size + x] = ((y / stripe) & 1) == 0 ? a : b;
        return Texture.New2D(GraphicsDevice, size, size, PixelFormat.R8G8B8A8_UNorm, pixels);
    }

    private Texture CreateFoliageCutoutTexture(int size)
    {
        var pixels = new Color[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                var u = (x + 0.5f) / size * 2 - 1;
                var v = (y + 0.5f) / size * 2 - 1;
                var inside = (u * u * 1.6f + v * v) < 0.72f && ((x / 10 + y / 10) % 3 != 0);
                pixels[y * size + x] = inside ? new Color(56, 148, 52, 255) : new Color(56, 148, 52, 0);
            }
        }
        return Texture.New2D(GraphicsDevice, size, size, PixelFormat.R8G8B8A8_UNorm, pixels);
    }

    // 4-bone articulated column mesh (384 triangles) exercising compute skinning and dominant-bone surfel tracking
    private Model CreateArticulatedSkinnedModel(Material material)
    {
        var skeleton = new Skeleton
        {
            Nodes =
            [
                new ModelNodeDefinition { Name = "Root", ParentIndex = -1, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Scale = Vector3.One, Rotation = Quaternion.Identity } },
                new ModelNodeDefinition { Name = "Bone0", ParentIndex = 0, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Scale = Vector3.One, Rotation = Quaternion.Identity } },
                new ModelNodeDefinition { Name = "Bone1", ParentIndex = 1, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Position = new Vector3(0, 0.9f, 0), Scale = Vector3.One, Rotation = Quaternion.Identity } },
                new ModelNodeDefinition { Name = "Bone2", ParentIndex = 2, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Position = new Vector3(0, 1.0f, 0), Scale = Vector3.One, Rotation = Quaternion.Identity } },
            ],
        };

        const int segs = 16;
        const int rings = 12;
        var verts = new SkinnedVertex[(rings + 1) * segs];
        var indices = new ushort[rings * segs * 6];
        for (int r = 0; r <= rings; r++)
        {
            var v = r / (float)rings;
            var y = v * 2.8f;
            var radius = 0.35f + MathF.Sin(v * MathF.PI) * 0.15f;
            var bone = (uint)Math.Min(2, (int)(v * 3.0f));
            for (int s = 0; s < segs; s++)
            {
                var a = s * MathF.Tau / segs;
                var n = new Vector3(MathF.Cos(a), 0, MathF.Sin(a));
                verts[r * segs + s] = new SkinnedVertex
                {
                    Position = new Vector3(n.X * radius, y, n.Z * radius),
                    Normal = n,
                    TexCoord = new Vector2(s / (float)segs, v),
                    BlendIndices = bone,
                    BlendWeights = Vector4.UnitX,
                };
            }
        }
        int idx = 0;
        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < segs; s++)
            {
                var next = (s + 1) % segs;
                var i0 = (ushort)(r * segs + s);
                var i1 = (ushort)(r * segs + next);
                var i2 = (ushort)((r + 1) * segs + s);
                var i3 = (ushort)((r + 1) * segs + next);
                indices[idx++] = i0;
                indices[idx++] = i2;
                indices[idx++] = i1;
                indices[idx++] = i1;
                indices[idx++] = i2;
                indices[idx++] = i3;
            }
        }
        var vb = Buffer.Vertex.New(GraphicsDevice, verts);
        var ib = Buffer.Index.New(GraphicsDevice, indices);
        var decl = new VertexDeclaration(
            VertexElement.Position<Vector3>(), VertexElement.Normal<Vector3>(), VertexElement.TextureCoordinate<Vector2>(),
            new VertexElement("BLENDINDICES", 0, PixelFormat.R8G8B8A8_UInt), new VertexElement("BLENDWEIGHT", 0, PixelFormat.R32G32B32A32_Float));
        var mesh = new Mesh
        {
            Name = "ArticulatedSkinned",
            Draw = new MeshDraw { PrimitiveType = PrimitiveType.TriangleList, DrawCount = indices.Length, VertexBuffers = [new VertexBufferBinding(vb, decl, verts.Length)], IndexBuffer = new IndexBufferBinding(ib, false, indices.Length) },
            Skinning = new MeshSkinningDefinition
            {
                Bones =
                [
                    new MeshBoneDefinition { NodeIndex = 1, LinkToMeshMatrix = Matrix.Identity },
                    new MeshBoneDefinition { NodeIndex = 2, LinkToMeshMatrix = Matrix.Translation(0, -0.9f, 0) },
                    new MeshBoneDefinition { NodeIndex = 3, LinkToMeshMatrix = Matrix.Translation(0, -1.9f, 0) },
                ],
            },
            MaterialIndex = 0,
            NodeIndex = 0,
            BoundingBox = new BoundingBox(new Vector3(-1, 0, -1), new Vector3(1, 3, 1)),
            BoundingSphere = new BoundingSphere(new Vector3(0, 1.5f, 0), 2.5f),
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

    [SkippableFact]
    public void Realistic1440pSceneMeetsGpuBudgetMemoryAndAllocations()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "1440p GPU benchmark runs only when STRIDE_TESTS_GPU is set.");
        var game = new RealisticSceneBenchmarkTest(output, MultisampleCount.None, runAbBenchmark: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var m = game.memoryReport;
        var fixedMb = m.TotalFixedBytes / (1024.0 * 1024.0);
        var avgMsOff = game.sumFrameMsOff / Math.Max(1, game.countFrameOff);
        var avgMsOn = game.sumFrameMsOn / Math.Max(1, game.countFrameOn);
        var allocOff = game.sumAllocOff / Math.Max(1, game.countFrameOff);
        var allocOn = game.sumAllocOn / Math.Max(1, game.countFrameOn);
        var allocDelta = allocOn - allocOff;
        var n = Math.Max(1, game.timingSamples);
        var avgGiMs = game.sumTotalGIMs / n;
        var b = game.bestTimings;

        output.WriteLine($"Scene: {game.totalInstances} instances, {game.totalTriangles:N0} triangles, 4 skinned (2 off-screen), 24 alpha-cutout plants, 32 local lights + shadowed sun");
        output.WriteLine($"A/B CPU+GPU Frame (1440p Medium): GI OFF={avgMsOff:F3} ms ({allocOff:N0} B/frame), GI ON={avgMsOn:F3} ms ({allocOn:N0} B/frame), delta={avgMsOn - avgMsOff:+0.000;-0.000} ms, allocDelta={allocDelta:+#,0;-#,0;0} B/frame");
        output.WriteLine($"Memory (1440p Medium): Fixed={fixedMb:F2} MB (Probes={m.ProbesBytes / 1048576.0:F1}, Surfels={m.SurfelsBytes / 1048576.0:F1}, Grid={m.GridBytes / 1048576.0:F1}, Rays={m.RaysBytes / 1048576.0:F1}, Prepass={m.PrepassBytes / 1048576.0:F1}, Indirect={m.IndirectBytes / 1048576.0:F1}) | AS={m.AccelerationStructuresBytes / 1048576.0:F2} MB, Aux={m.ScratchAndTablesBytes / 1048576.0:F2} MB");
        output.WriteLine($"GPU Timings ({game.timingSamples} samples): avgGI={avgGiMs:F3} ms (Probes={game.sumTimings.ProbesMs / n:F3}, UpdateGrid={game.sumTimings.SurfelUpdateAndGridMs / n:F3}, Trace={game.sumTimings.SurfelTraceMs / n:F3}, IntegrateShare={game.sumTimings.SurfelIntegrateAndShareMs / n:F3}, Apply={game.sumTimings.SurfelApplyMs / n:F3}) | bestGI={b.TotalGIMs:F3} ms | Scene={game.sumTimings.SceneUpdateMs / n:F3} ms, Prepass+Shadow={game.sumTimings.PrepassMs / n:F3} ms");

        Assert.True(game.totalTriangles >= 50_000, $"Expected realistic triangle count >= 50k, got {game.totalTriangles}");
        Assert.True(m.TotalFixedBytes < 128L * 1024 * 1024, $"Expected fixed memory < 128 MB at 1440p, got {fixedMb:F2} MB");
        Assert.True(game.timingSamples > 0, "Expected GPU timestamp samples.");
        Assert.True(avgGiMs <= 2.8f, $"Expected realistic 1440p average Surfel GI <= 2.8 ms, got avg={avgGiMs:F3} ms, best={b.TotalGIMs:F3} ms");
        Assert.True(allocDelta <= 4096, $"Expected steady-state GI allocation delta <= 4 KB/frame, got {allocDelta:N0} B/frame");
    }

    [SkippableFact]
    public void Realistic1440pSceneRunsWithMsaaX4()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "1440p MSAA benchmark runs only when STRIDE_TESTS_GPU is set.");
        var game = new RealisticSceneBenchmarkTest(output, MultisampleCount.X4, runAbBenchmark: false);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var m = game.memoryReport;
        var n = Math.Max(1, game.timingSamples);
        var avgGiMs = game.sumTotalGIMs / n;
        output.WriteLine($"MSAA X4 (1440p Medium): Prepass={m.PrepassBytes / 1048576.0:F1} MB, Fixed={m.TotalFixedBytes / 1048576.0:F2} MB, avgGI={avgGiMs:F3} ms, bestGI={game.bestTimings.TotalGIMs:F3} ms");
        Assert.True(game.timingSamples > 0, "Expected GPU timestamp samples under MSAA X4.");
    }
}
