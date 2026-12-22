// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Colors;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Indoor atrium and outdoor courtyard with textured, emissive, alpha-tested, moving and skinned objects and 32 local lights.</summary>
public sealed class RealisticScene
{
    private readonly Scene scene;
    private readonly GraphicsDevice device;
    private readonly IServiceRegistry services;

    private RealisticScene(Scene scene, GraphicsDevice device, IServiceRegistry services)
    {
        this.scene = scene;
        this.device = device;
        this.services = services;
    }

    public List<Entity> MovingObjects { get; } = [];

    public List<ModelComponent> SkinnedModels { get; } = [];

    /// <summary>Axis-aligned bounds of the static walls, columns and props, for a camera that walks through the scene.</summary>
    public List<BoundingBox> Colliders { get; } = [];

    public int TotalTriangles { get; private set; }

    public int TotalInstances { get; private set; }

    /// <summary>Adds the geometry and the lights of the scene, without the surfel GI light, to a scene.</summary>
    public static RealisticScene Build(Scene scene, GraphicsDevice device, IServiceRegistry services)
    {
        var result = new RealisticScene(scene, device, services);
        result.AddContent();
        return result;
    }

    /// <summary>Moves the dynamic objects and bends the skinned meshes to their pose at a time in seconds of animation.</summary>
    public void Animate(float t)
    {
        for (int i = 0; i < MovingObjects.Count; i++)
        {
            var a = i * MathF.Tau / MovingObjects.Count + t;
            MovingObjects[i].Transform.Position = new Vector3(MathF.Cos(a) * 3.5f, 2.0f + MathF.Sin(t * 2 + i) * 0.6f, MathF.Sin(a) * 3.5f);
        }
        for (int i = 0; i < SkinnedModels.Count; i++)
        {
            if (SkinnedModels[i].Skeleton is { } sk && sk.NodeTransformations.Length > 3)
            {
                sk.NodeTransformations[1].Transform.Rotation = Quaternion.RotationZ(MathF.Sin(t * 2.5f + i) * 0.35f);
                sk.NodeTransformations[2].Transform.Rotation = Quaternion.RotationX(MathF.Cos(t * 2.0f + i) * 0.3f);
                sk.NodeTransformations[3].Transform.Position = new Vector3(MathF.Sin(t * 3.0f + i) * 0.25f, 1.0f, 0);
            }
        }
    }

    private void AddContent()
    {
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
        var foliageMat = CreateTexturedMaterial(foliageTex, alphaCutoff: true);

        // Shared procedural models so BLAS cache deduplicates instanced architecture and props
        var columnModel = BuildModel(new CylinderProceduralModel { Radius = 0.45f, Height = 7.0f, Tessellation = 24, MaterialInstance = { Material = plasterMat } });
        var teapotModel = BuildModel(new TeapotProceduralModel { Size = 1.1f, Tessellation = 10, MaterialInstance = { Material = bronzeMat } });
        var teapotProxy = BuildModel(new CubeProceduralModel { Size = new Vector3(1.1f, 0.8f, 0.8f), MaterialInstance = { Material = bronzeMat } });
        var torusModel = BuildModel(new TorusProceduralModel { Radius = 0.65f, Thickness = 0.22f, Tessellation = 28, MaterialInstance = { Material = cobaltMat } });
        var sphereModel = BuildModel(new SphereProceduralModel { Radius = 0.55f, Tessellation = 24, MaterialInstance = { Material = plasterMat } });
        var dynamicSphereModel = BuildModel(new SphereProceduralModel { Radius = 0.7f, Tessellation = 20, MaterialInstance = { Material = terracottaMat } });
        var leafCardModel = BuildModel(new PlaneProceduralModel { Size = new Vector2(1.4f, 1.8f), Normal = Stride.Graphics.GeometricPrimitives.NormalDirection.UpZ, GenerateBackFace = true, MaterialInstance = { Material = foliageMat } });

        // Indoor atrium floor, colored bounce walls, mezzanine and skylight rafters (1 m roof overhang stops CSM seam leaks)
        AddBox(new Vector3(0, -0.25f, 0), new Vector3(28, 0.5f, 42), stoneMat);
        AddBox(new Vector3(0, 4.0f, -14), new Vector3(28, 8.0f, 0.6f), plasterMat);
        AddBox(new Vector3(-13.7f, 4.0f, -2), new Vector3(0.6f, 8.0f, 24), terracottaMat);
        AddBox(new Vector3(13.7f, 4.0f, -2), new Vector3(0.6f, 8.0f, 24), cobaltMat);
        AddBox(new Vector3(0, 8.05f, -9.5f), new Vector3(29, 1.0f, 11), plasterMat);
        AddBox(new Vector3(-9.5f, 7.8f, 2), new Vector3(9, 0.5f, 12), plasterMat);
        AddBox(new Vector3(9.5f, 7.8f, 2), new Vector3(9, 0.5f, 12), plasterMat);
        AddBox(new Vector3(0, 4.0f, -11), new Vector3(26, 0.4f, 5), woodMat);

        // Outdoor courtyard pergola beams and perimeter walls (starting at z = 10 to avoid coplanar overlap with atrium side walls)
        for (int i = 0; i < 10; i++)
            AddBox(new Vector3(-9 + i * 2.0f, 6.4f, 13.5f), new Vector3(0.35f, 0.45f, 10.0f), woodMat);
        AddBox(new Vector3(-13.7f, 1.6f, 15), new Vector3(0.6f, 3.2f, 10), stoneMat);
        AddBox(new Vector3(13.7f, 1.6f, 15), new Vector3(0.6f, 3.2f, 10), stoneMat);
        AddBox(new Vector3(0, 0.3f, 8.5f), new Vector3(14, 0.6f, 3.5f), stoneMat);

        // Colonnade: 16 fluted columns + upper arch beams
        for (int row = 0; row < 8; row++)
        {
            var z = -10.0f + row * 3.2f;
            AddModel(columnModel, new Vector3(-7.0f, 3.5f, z));
            AddModel(columnModel, new Vector3(7.0f, 3.5f, z));
            AddCollider(new Vector3(-7.0f, 3.5f, z), new Vector3(0.9f, 7.0f, 0.9f));
            AddCollider(new Vector3(7.0f, 3.5f, z), new Vector3(0.9f, 7.0f, 0.9f));
        }
        AddBox(new Vector3(-7.0f, 7.2f, 1.2f), new Vector3(1.1f, 0.7f, 25.0f), plasterMat);
        AddBox(new Vector3(7.0f, 7.2f, 1.2f), new Vector3(1.1f, 0.7f, 25.0f), plasterMat);

        // Detailed static props (teapots with low-poly RT proxies, toruses and spheres)
        for (int i = 0; i < 12; i++)
        {
            var x = -5.5f + (i % 6) * 2.2f;
            var z = -9.0f + (i / 6) * 5.0f;
            var teapot = AddModel(teapotModel, new Vector3(x, 0.8f, z));
            AddCollider(new Vector3(x, 0.8f, z), new Vector3(1.1f, 0.8f, 0.8f));
            if ((i & 1) == 0)
                teapot.Add(new RayTracingModelSettings { ProxyModel = teapotProxy });
            AddModel(torusModel, new Vector3(x, 4.8f, -10.5f + (i / 6) * 2.0f));
        }
        for (int i = 0; i < 16; i++)
        {
            var angle = i * MathF.Tau / 16.0f;
            AddModel(sphereModel, new Vector3(MathF.Cos(angle) * 5.2f, 0.6f, MathF.Sin(angle) * 5.2f));
            AddCollider(new Vector3(MathF.Cos(angle) * 5.2f, 0.6f, MathF.Sin(angle) * 5.2f), new Vector3(1.1f));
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
            MovingObjects.Add(AddModel(dynamicSphereModel, new Vector3(MathF.Cos(angle) * 3.5f, 2.2f, MathF.Sin(angle) * 3.5f)));
        }

        // 4 animated multi-bone skinned meshes: 2 on-screen and 2 off-screen behind the camera
        Vector3[] skinnedPositions = [new(-2.8f, 0, 2.5f), new(2.8f, 0, -1.5f), new(-3.0f, 0, 19.5f), new(3.0f, 0, 20.0f)];
        for (int i = 0; i < skinnedPositions.Length; i++)
        {
            var model = CreateArticulatedSkinnedModel(i % 2 == 0 ? terracottaMat : cobaltMat);
            var comp = new ModelComponent(model);
            var entity = new Entity(position: skinnedPositions[i]) { comp };
            scene.Entities.Add(entity);
            SkinnedModels.Add(comp);
            CountModelGeometry(model);
        }

        // Shadowed directional sun + ambient sky + 24 local point lights + 8 spot lights + SurfelGI light
        scene.Entities.Add(new Entity { new LightComponent { Type = new LightAmbient { Color = new ColorRgbProvider(new Color3(0.12f, 0.16f, 0.24f)) }, Intensity = 1 } });
        var sun = new Entity
        {
            new LightComponent
            {
                Type = new LightDirectional { Color = new ColorRgbProvider(new Color3(1.0f, 0.94f, 0.84f)), Shadow = { Enabled = true, Size = LightShadowMapSize.XLarge, Filter = new LightShadowMapFilterTypePcf { FilterSize = LightShadowMapFilterTypePcfSize.Filter5x5 } } },
                Intensity = 3.5f,
            },
        };
        sun.Transform.Rotation = Quaternion.RotationYawPitchRoll(0.45f, -0.78f, 0);
        scene.Entities.Add(sun);

        // Keep local lights clear of columns, mezzanine underside and floating spheres so unshadowed direct lights do not stamp spots
        float[] pointX = [-10.5f, -5.2f, -1.8f, 1.8f, 5.2f, 10.5f];
        for (int i = 0; i < 24; i++)
        {
            var col = i % 6;
            var row = i / 6;
            var x = pointX[col];
            var z = -7.0f + row * 6.5f;
            var tint = (i % 3) switch { 0 => new Color3(1.0f, 0.72f, 0.42f), 1 => new Color3(0.55f, 0.85f, 1.0f), _ => new Color3(0.95f, 0.9f, 0.8f) };
            scene.Entities.Add(new Entity(position: new Vector3(x, 4.6f, z))
            {
                new LightComponent { Type = new LightPoint { Color = new ColorRgbProvider(tint), Radius = 6.0f }, Intensity = 2.5f },
            });
        }
        for (int i = 0; i < 8; i++)
        {
            var spot = new Entity(position: new Vector3(-5.25f + i * 1.5f, 6.2f, -4.0f + (i % 2) * 8.0f))
            {
                new LightComponent { Type = new LightSpot { Color = new ColorRgbProvider(new Color3(1.0f, 0.88f, 0.7f)), Range = 10.0f }, Intensity = 4.0f },
            };
            spot.Transform.Rotation = Quaternion.RotationX(-MathF.PI * 0.45f);
            scene.Entities.Add(spot);
        }
    }

    private Model BuildModel(IProceduralModel procedural)
    {
        return new ProceduralModelDescriptor(procedural).GenerateModel(services);
    }

    private Entity AddBox(Vector3 position, Vector3 size, Material material)
    {
        var model = BuildModel(new CubeProceduralModel { Size = size, MaterialInstance = { Material = material } });
        AddCollider(position, size);
        return AddModel(model, position);
    }

    private void AddCollider(Vector3 center, Vector3 size)
        => Colliders.Add(new BoundingBox(center - size * 0.5f, center + size * 0.5f));

    private Entity AddModel(Model model, Vector3 position)
    {
        var entity = new Entity(position: position) { new ModelComponent(model) };
        scene.Entities.Add(entity);
        CountModelGeometry(model);
        return entity;
    }

    private void CountModelGeometry(Model model)
    {
        TotalInstances++;
        foreach (var mesh in model.Meshes)
            TotalTriangles += mesh.Draw.DrawCount / 3;
    }

    private Material CreateColorMaterial(Color4 albedo, Color4? emissive = null)
    {
        var descriptor = new MaterialDescriptor
        {
            Attributes = { Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(albedo)), DiffuseModel = new MaterialDiffuseLambertModelFeature() },
        };
        if (emissive is { } e)
            descriptor.Attributes.Emissive = new MaterialEmissiveMapFeature(new ComputeColor(e));
        return Material.New(device, descriptor);
    }

    private Material CreateTexturedMaterial(Texture texture, bool alphaCutoff = false)
    {
        return Material.New(device, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeTextureColor(texture)),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
                Transparency = alphaCutoff ? new MaterialTransparencyCutoffFeature() : null,
            },
        });
    }

    private Texture CreateCheckerTexture(int size, Color a, Color b, int cell)
    {
        var pixels = new Color[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                pixels[y * size + x] = (((x / cell) ^ (y / cell)) & 1) == 0 ? a : b;
        return CreateMipmappedTexture(size, pixels);
    }

    private Texture CreateStripeTexture(int size, Color a, Color b, int stripe)
    {
        var pixels = new Color[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                pixels[y * size + x] = ((y / stripe) & 1) == 0 ? a : b;
        return CreateMipmappedTexture(size, pixels);
    }

    // Without smaller mips, the fine stripes and checkers alias into bands that crawl over distant surfaces
    private unsafe Texture CreateMipmappedTexture(int size, Color[] pixels)
    {
        var levels = new List<Color[]> { pixels };
        for (int s = size / 2; s > 0; s /= 2)
        {
            var source = levels[^1];
            var level = new Color[s * s];
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    var i = y * 2 * s * 2 + x * 2;
                    level[y * s + x] = Average(source[i], source[i + 1], source[i + s * 2], source[i + s * 2 + 1]);
                }
            }
            levels.Add(level);
        }

        var handles = levels.ConvertAll(level => GCHandle.Alloc(level, GCHandleType.Pinned));
        try
        {
            var data = new DataBox[levels.Count];
            for (int i = 0; i < data.Length; i++)
                data[i] = new DataBox(handles[i].AddrOfPinnedObject(), (size >> i) * sizeof(Color), levels[i].Length * sizeof(Color));
            return Texture.New2D(device, size, size, MipMapCount.Auto, PixelFormat.R8G8B8A8_UNorm, data);
        }
        finally
        {
            handles.ForEach(handle => handle.Free());
        }

        static Color Average(Color a, Color b, Color c, Color d) => new(
            (byte)((a.R + b.R + c.R + d.R + 2) / 4), (byte)((a.G + b.G + c.G + d.G + 2) / 4),
            (byte)((a.B + b.B + c.B + d.B + 2) / 4), (byte)((a.A + b.A + c.A + d.A + 2) / 4));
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
        return Texture.New2D(device, size, size, PixelFormat.R8G8B8A8_UNorm, pixels);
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
        int sideVerts = (rings + 1) * segs;
        int topCenter = sideVerts;
        int topRing = sideVerts + 1;
        int botCenter = sideVerts + 1 + segs;
        int botRing = sideVerts + 2 + segs;
        var verts = new SkinnedVertex[sideVerts + 2 + segs * 2];
        var indices = new ushort[rings * segs * 6 + segs * 6];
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
        verts[topCenter] = new SkinnedVertex { Position = new Vector3(0, 2.8f, 0), Normal = Vector3.UnitY, TexCoord = new Vector2(0.5f, 0.5f), BlendIndices = 2u, BlendWeights = Vector4.UnitX };
        verts[botCenter] = new SkinnedVertex { Position = Vector3.Zero, Normal = -Vector3.UnitY, TexCoord = new Vector2(0.5f, 0.5f), BlendIndices = 0u, BlendWeights = Vector4.UnitX };
        for (int s = 0; s < segs; s++)
        {
            var a = s * MathF.Tau / segs;
            var cx = MathF.Cos(a) * 0.35f;
            var cz = MathF.Sin(a) * 0.35f;
            var uv = new Vector2(0.5f + MathF.Cos(a) * 0.5f, 0.5f + MathF.Sin(a) * 0.5f);
            verts[topRing + s] = new SkinnedVertex { Position = new Vector3(cx, 2.8f, cz), Normal = Vector3.UnitY, TexCoord = uv, BlendIndices = 2u, BlendWeights = Vector4.UnitX };
            verts[botRing + s] = new SkinnedVertex { Position = new Vector3(cx, 0, cz), Normal = -Vector3.UnitY, TexCoord = uv, BlendIndices = 0u, BlendWeights = Vector4.UnitX };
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
                indices[idx++] = i1;
                indices[idx++] = i2;
                indices[idx++] = i1;
                indices[idx++] = i3;
                indices[idx++] = i2;
            }
        }
        for (int s = 0; s < segs; s++)
        {
            var next = (s + 1) % segs;
            indices[idx++] = (ushort)topCenter;
            indices[idx++] = (ushort)(topRing + s);
            indices[idx++] = (ushort)(topRing + next);
            indices[idx++] = (ushort)botCenter;
            indices[idx++] = (ushort)(botRing + next);
            indices[idx++] = (ushort)(botRing + s);
        }
        var vb = Buffer.Vertex.New(device, verts);
        var ib = Buffer.Index.New(device, indices);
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
}
