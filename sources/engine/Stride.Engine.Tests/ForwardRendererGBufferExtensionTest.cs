// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using System.Threading.Tasks;
using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.ProceduralModels;
using Stride.Shaders;

namespace Stride.Engine.Tests;

/// <summary>Checks custom GBuffer prepass opt-in, extra color targets and post-prepass hook on <see cref="ForwardRenderer"/>.</summary>
public class ForwardRendererGBufferExtensionTest : EngineTestBase
{
    private MultisampleCount msaaLevel = MultisampleCount.None;
    private CustomPrepassForwardRenderer customRenderer;

    public ForwardRendererGBufferExtensionTest()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var compositor = SceneSystem.GraphicsCompositor;
        var original = (ForwardRenderer)compositor.SingleView;

        var gBufferStage = new RenderStage("GBuffer", "GBuffer");
        compositor.RenderStages.Add(gBufferStage);
        var meshRenderFeature = compositor.RenderFeatures.OfType<MeshRenderFeature>().First();
        meshRenderFeature.RenderStageSelectors.Add(new MeshTransparentRenderStageSelector
        {
            OpaqueRenderStage = gBufferStage,
            EffectName = "StrideForwardShadingEffect.ZPrepass",
        });

        customRenderer = new CustomPrepassForwardRenderer
        {
            Clear = original.Clear,
            OpaqueRenderStage = original.OpaqueRenderStage,
            TransparentRenderStage = original.TransparentRenderStage,
            GBufferRenderStage = gBufferStage,
            LightProbes = false,
            MSAALevel = msaaLevel,
        };
        // The game draws through compositor.Game, which holds the same renderer as SingleView
        compositor.SingleView = customRenderer;
        var cameraRenderer = (SceneCameraRenderer)compositor.Game;
        if (cameraRenderer.Child is SceneRendererCollection collection)
            collection.Children[collection.Children.IndexOf(original)] = customRenderer;
        else
            cameraRenderer.Child = customRenderer;

        var material = Content.Load<Material>("NoTessellation");
        var sphere = new SphereProceduralModel { Radius = 50, Tessellation = 5, MaterialInstance = { Material = material } };
        var entity = new Entity("Sphere") { new ModelComponent(new ProceduralModelDescriptor(sphere).GenerateModel(Services)) };
        Scene.Entities.Add(entity);

        var camera = new TestCamera(compositor);
        CameraComponent = camera.Camera;
        Script.Add(camera);
        camera.Position = new Vector3(50, 90, 160);
        camera.SetTarget(entity, true);
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();
        FrameGameSystem.Draw(2, () => { });
    }

    [Fact]
    public void CustomPrepassRunsWithoutLightProbesAndBindsExtraTargets()
    {
        msaaLevel = MultisampleCount.None;
        RunGameTest(this);

        Assert.True(customRenderer.CallbackCount > 0);
        Assert.Equal(2, customRenderer.ObservedTargetCount);
        Assert.Equal(PixelFormat.R16G16_SNorm, customRenderer.ObservedFormat0);
        Assert.Equal(PixelFormat.R32_UInt, customRenderer.ObservedFormat1);
        Assert.Equal(0, customRenderer.ObservedNormalSemanticIndex);
        Assert.Equal(1, customRenderer.ObservedTransformIdSemanticIndex);
        Assert.Equal(MultisampleCount.None, customRenderer.ObservedSampleCount);
    }

    [Fact]
    public void CustomPrepassTargetsMatchMultisampleCount()
    {
        msaaLevel = MultisampleCount.X4;
        RunGameTest(this);

        Assert.True(customRenderer.CallbackCount > 0);
        Assert.Equal(2, customRenderer.ObservedTargetCount);
        Assert.NotEqual(MultisampleCount.None, customRenderer.ObservedSampleCount);
        Assert.Equal(customRenderer.OpaqueRenderStage.Output.MultisampleCount, customRenderer.ObservedSampleCount);
    }

    // A target its stage effect writes itself, as a plugin's prepass does
    private sealed class TransformIdSemantic : IRenderTargetSemantic
    {
        public ShaderSource ShaderClass => null;
    }

    private sealed class CustomPrepassForwardRenderer : ForwardRenderer
    {
        public int CallbackCount;
        public int ObservedTargetCount;
        public PixelFormat ObservedFormat0;
        public PixelFormat ObservedFormat1;
        public int ObservedNormalSemanticIndex = -1;
        public int ObservedTransformIdSemanticIndex = -1;
        public MultisampleCount ObservedSampleCount;

        protected override bool ShouldRunGBufferPass => GBufferRenderStage != null;

        protected override void ValidateGBufferStageOutput(RenderOutputValidator renderOutputValidator, RenderContext renderContext)
        {
            renderOutputValidator.Add<NormalTargetSemantic>(PixelFormat.R16G16_SNorm);
            renderOutputValidator.Add<TransformIdSemantic>(PixelFormat.R32_UInt);
        }

        protected override void OnGBufferRendered(RenderContext context, RenderDrawContext drawContext)
        {
            CallbackCount++;
            ObservedTargetCount = CurrentGBufferRenderTargets.Count;
            ObservedFormat0 = GBufferRenderStage.Output.RenderTargetFormat0;
            ObservedFormat1 = GBufferRenderStage.Output.RenderTargetFormat1;
            ObservedNormalSemanticIndex = GBufferRenderStage.OutputValidator.Find<NormalTargetSemantic>();
            ObservedTransformIdSemanticIndex = GBufferRenderStage.OutputValidator.Find<TransformIdSemantic>();
            if (CurrentGBufferRenderTargets.Count > 0)
                ObservedSampleCount = CurrentGBufferRenderTargets[0].MultisampleCount;
        }
    }
}
