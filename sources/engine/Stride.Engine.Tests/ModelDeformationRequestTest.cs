// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.Materials;

namespace Stride.Engine.Tests;

/// <summary>Checks public compute deformation requests for off-screen skinned meshes, non-interleaved fallback and release.</summary>
public class ModelDeformationRequestTest : EngineTestBase
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SkinnedVertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 TexCoord;
        public uint BlendIndices; // R8G8B8A8_UInt, all bone 0
        public Vector4 BlendWeights;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendVertex
    {
        public uint BlendIndices;
        public Vector4 BlendWeights;
    }

    private ModelComponent offscreenSkinned;
    private ModelComponent nonInterleavedSkinned;

    private bool offscreenRequested;
    private bool offscreenHasBinding;
    private Vector3 deformedVertex0;
    private bool nonInterleavedRequested;
    private bool nonInterleavedHasBinding;
    private bool releasedHasBinding;

    public ModelDeformationRequestTest()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var material = Content.Load<Material>("NoTessellation");
        var camera = new TestCamera(SceneSystem.GraphicsCompositor);
        CameraComponent = camera.Camera;
        Script.Add(camera);
        camera.Position = new Vector3(0, 0, 10);
        camera.SetTarget(new Entity("LookTarget") { Transform = { Position = new Vector3(0, 0, 0) } }, true);

        // Place skinned models behind the camera so no view collects them
        offscreenSkinned = new ModelComponent(CreateSkinnedTriangleModel(material, interleaved: true));
        var offscreenEntity = new Entity("OffscreenSkinned") { Transform = { Position = new Vector3(0, 0, 100) } };
        offscreenEntity.Add(offscreenSkinned);
        Scene.Entities.Add(offscreenEntity);

        nonInterleavedSkinned = new ModelComponent(CreateSkinnedTriangleModel(material, interleaved: false));
        var nonInterleavedEntity = new Entity("NonInterleavedSkinned") { Transform = { Position = new Vector3(0, 0, 120) } };
        nonInterleavedEntity.Add(nonInterleavedSkinned);
        Scene.Entities.Add(nonInterleavedEntity);
    }

    private Model CreateSkinnedTriangleModel(Material material, bool interleaved)
    {
        var skeleton = new Skeleton
        {
            Nodes =
            [
                new ModelNodeDefinition { Name = "Root", ParentIndex = -1, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Scale = Vector3.One, Rotation = Quaternion.Identity } },
                new ModelNodeDefinition { Name = "Bone0", ParentIndex = 0, Flags = ModelNodeFlags.Default, Transform = new TransformTRS { Position = new Vector3(5, 0, 0), Scale = Vector3.One, Rotation = Quaternion.Identity } },
            ],
        };

        var skinning = new MeshSkinningDefinition
        {
            Bones = [new MeshBoneDefinition { NodeIndex = 1, LinkToMeshMatrix = Matrix.Identity }],
        };

        MeshDraw draw;
        if (interleaved)
        {
            var verts = new[]
            {
                new SkinnedVertex { Position = new Vector3(0, 0, 0), Normal = Vector3.UnitZ, BlendWeights = new Vector4(1, 0, 0, 0) },
                new SkinnedVertex { Position = new Vector3(1, 0, 0), Normal = Vector3.UnitZ, BlendWeights = new Vector4(1, 0, 0, 0) },
                new SkinnedVertex { Position = new Vector3(0, 1, 0), Normal = Vector3.UnitZ, BlendWeights = new Vector4(1, 0, 0, 0) },
            };
            var vb = Buffer.Vertex.New(GraphicsDevice, verts);
            var decl = new VertexDeclaration(
                VertexElement.Position<Vector3>(),
                VertexElement.Normal<Vector3>(),
                VertexElement.TextureCoordinate<Vector2>(),
                new VertexElement("BLENDINDICES", 0, PixelFormat.R8G8B8A8_UInt),
                new VertexElement("BLENDWEIGHT", 0, PixelFormat.R32G32B32A32_Float));
            draw = new MeshDraw
            {
                PrimitiveType = PrimitiveType.TriangleList,
                DrawCount = 3,
                VertexBuffers = [new VertexBufferBinding(vb, decl, 3)],
            };
        }
        else
        {
            var positions = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY };
            var normals = new[] { Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ };
            draw = new MeshDraw
            {
                PrimitiveType = PrimitiveType.TriangleList,
                DrawCount = 3,
                VertexBuffers =
                [
                    new VertexBufferBinding(Buffer.Vertex.New(GraphicsDevice, positions), new VertexDeclaration(VertexElement.Position<Vector3>()), 3),
                    new VertexBufferBinding(Buffer.Vertex.New(GraphicsDevice, normals), new VertexDeclaration(VertexElement.Normal<Vector3>()), 3),
                    new VertexBufferBinding(Buffer.Vertex.New(GraphicsDevice, new[] { new BlendVertex { BlendWeights = Vector4.UnitX }, new BlendVertex { BlendWeights = Vector4.UnitX }, new BlendVertex { BlendWeights = Vector4.UnitX } }),
                        new VertexDeclaration(new VertexElement("BLENDINDICES", 0, PixelFormat.R8G8B8A8_UInt), new VertexElement("BLENDWEIGHT", 0, PixelFormat.R32G32B32A32_Float)), 3),
                ],
            };
        }

        var mesh = new Mesh
        {
            Name = interleaved ? "InterleavedSkinned" : "NonInterleavedSkinned",
            Draw = draw,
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

    protected override void RegisterTests()
    {
        base.RegisterTests();

        // Requested again each frame: no view collects these models, so only the requests deform them
        for (int frame = 2; frame <= 4; frame++)
        {
            int current = frame;
            FrameGameSystem.Draw(current, () =>
            {
                var processor = SceneSystem.SceneInstance.Processors.OfType<ModelRenderProcessor>().First();
                var offscreenModel = processor.RenderModels[offscreenSkinned];
                var nonInterleavedModel = processor.RenderModels[nonInterleavedSkinned];

                offscreenRequested = processor.RequestComputeDeformation(offscreenModel);
                nonInterleavedRequested = processor.RequestComputeDeformation(nonInterleavedModel);
                processor.FlushComputeDeformation();

                offscreenHasBinding = processor.TryGetDeformedVertexBuffer(offscreenModel.Meshes[0], out var binding);
                nonInterleavedHasBinding = processor.TryGetDeformedVertexBuffer(nonInterleavedModel.Meshes[0], out _);
                if (offscreenHasBinding)
                {
                    var raw = binding.Buffer.GetData<float>(GraphicsContext.CommandList);
                    var floatOffset = binding.Offset / sizeof(float);
                    deformedVertex0 = new Vector3(raw[floatOffset], raw[floatOffset + 1], raw[floatOffset + 2]);
                }
                if (current == 4)
                    processor.ReleaseComputeDeformation(offscreenModel);
            });
        }

        FrameGameSystem.Draw(5, () =>
        {
            var processor = SceneSystem.SceneInstance.Processors.OfType<ModelRenderProcessor>().First();
            var offscreenModel = processor.RenderModels[offscreenSkinned];
            releasedHasBinding = processor.TryGetDeformedVertexBuffer(offscreenModel.Meshes[0], out _);
        });
    }

    [Fact]
    public void OffscreenSkinnedMeshDeformsInComputeAndNonInterleavedFallsBack()
    {
        RunGameTest(this);

        Assert.True(offscreenRequested);
        Assert.True(offscreenHasBinding);
        // Bone0 translates by (+5, 0, 0) in mesh space
        Assert.Equal(5f, deformedVertex0.X, 1e-3f);
        Assert.Equal(0f, deformedVertex0.Y, 1e-3f);
        Assert.Equal(0f, deformedVertex0.Z, 1e-3f);

        Assert.False(nonInterleavedRequested);
        Assert.False(nonInterleavedHasBinding);
        Assert.False(releasedHasBinding);
    }
}
