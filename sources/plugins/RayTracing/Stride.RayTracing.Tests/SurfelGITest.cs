// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Compositing;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Verifies surfel spawning, tracing, integration, MSAA prepass reading and transform tracking.</summary>
public class SurfelGITest : RayTracingGameTestBase
{
    private static readonly Color3 Sky = new(0.25f, 0.25f, 0.25f);

    private readonly MultisampleCount msaa;
    private readonly bool movePlane;
    private readonly bool checkSelectorLifecycle;
    private Entity planeEntity;
    private uint[] counters;
    private int maxSurfels;
    private MeshRenderFeature meshFeature;
    private RenderStage stageA;
    private RenderStage stageB;
    private int selectorsWhileEnabled;
    private int selectorsAfterStageSwitch;
    private int selectorsForStageAAfterSwitch;
    private int selectorsWhileDisabled;
    private int selectorsAfterReenable;
    private int selectorsWithForeignSelector;
    private int selectorsAfterForeignRemoval;
    private RenderStageSelector foreignSelector;

    public SurfelGITest() : this(MultisampleCount.None, movePlane: false, checkSelectorLifecycle: false)
    {
    }

    private SurfelGITest(MultisampleCount msaa, bool movePlane, bool checkSelectorLifecycle = false)
    {
        this.msaa = msaa;
        this.movePlane = movePlane;
        this.checkSelectorLifecycle = checkSelectorLifecycle;
    }

    protected override int CheckedFrame => checkSelectorLifecycle ? 11 : 12;

    protected override void SetUpScene()
    {
        Renderer.MSAALevel = msaa;
        var settings = Renderer.GlobalIllumination;
        settings.SurfelsEnabled = true;
        settings.MaxSurfels = 1024;
        settings.SurfelRayBudget = 4096;
        settings.ProbeGridSize = new Int3(4, 4, 12);
        settings.ProbeLevels = 1;
        settings.ProbesPerFrame = 192;
        settings.ProbeHysteresis = 0;

        AddAmbientLight(Sky);
        planeEntity = AddPlane(Vector3.Zero, 1.8f, new ComputeColor(Color4.White));
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });

        if (checkSelectorLifecycle)
        {
            meshFeature = SceneSystem.GraphicsCompositor.RenderFeatures.OfType<MeshRenderFeature>().Single();
            stageA = Renderer.GBufferRenderStage;
            stageB = new RenderStage("GBufferAlt", "GBuffer");
            SceneSystem.GraphicsCompositor.RenderStages.Add(stageB);
        }
    }

    private static bool IsPrepassSelector(RenderStageSelector selector)
        => selector is TransparentRenderStageSelector { EffectName: "SurfelPrepassEffect" };

    private int CountPrepassSelectors(RenderStage stage = null)
        => meshFeature.RenderStageSelectors.Count(s => IsPrepassSelector(s) && (stage is null || ((TransparentRenderStageSelector)s).OpaqueRenderStage == stage));

    protected override void Draw(Games.GameTime gameTime)
    {
        if (movePlane && planeEntity is not null && FrameGameSystem.CurrentFrame is >= 6 and <= 10)
            planeEntity.Transform.Position = new Vector3(0.05f * (FrameGameSystem.CurrentFrame - 5), 0, 0);
        if (checkSelectorLifecycle && Renderer is not null)
        {
            switch (FrameGameSystem.CurrentFrame)
            {
                case 5: Renderer.GBufferRenderStage = stageB; break;
                case 6: Renderer.GlobalIllumination.SurfelsEnabled = false; break;
                case 7: Renderer.GlobalIllumination.SurfelsEnabled = true; break;
                case 8:
                    // Another renderer's selector takes the place of this one's, then goes away with that renderer
                    foreach (var selector in meshFeature.RenderStageSelectors.Where(IsPrepassSelector).ToList())
                        meshFeature.RenderStageSelectors.Remove(selector);
                    foreignSelector = new MeshTransparentRenderStageSelector { OpaqueRenderStage = stageB, EffectName = "SurfelPrepassEffect" };
                    meshFeature.RenderStageSelectors.Add(foreignSelector);
                    break;
                case 9: meshFeature.RenderStageSelectors.Remove(foreignSelector); break;
            }
        }
        base.Draw(gameTime);
        if (checkSelectorLifecycle && Renderer is not null)
        {
            switch (FrameGameSystem.CurrentFrame)
            {
                case 4: selectorsWhileEnabled = CountPrepassSelectors(stageA); break;
                case 5:
                    selectorsAfterStageSwitch = CountPrepassSelectors(stageB);
                    selectorsForStageAAfterSwitch = CountPrepassSelectors(stageA);
                    break;
                case 6: selectorsWhileDisabled = CountPrepassSelectors(); break;
                case 7: selectorsAfterReenable = CountPrepassSelectors(stageB); break;
                case 8: selectorsWithForeignSelector = CountPrepassSelectors(stageB); break;
                case 9: selectorsAfterForeignRemoval = CountPrepassSelectors(stageB); break;
            }
        }
    }

    protected override void OnCheckedFrame()
    {
        if (!checkSelectorLifecycle)
        {
            counters = Renderer.SurfelGI.Counters.GetData<uint>(GraphicsContext.CommandList);
            maxSurfels = Renderer.SurfelGI.MaxSurfels;
        }
    }

    [SkippableFact]
    public void SurfelsSpawnTraceAndLightTheScene()
    {
        var game = new SurfelGITest(MultisampleCount.None, movePlane: false);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        // AliveCount > 0 and AllocatedRays > 0, and FreeTop + AliveCount == MaxSurfels
        Assert.NotNull(game.counters);
        var freeTop = game.counters[0];
        var alive = game.counters[1];
        var allocatedRays = game.counters[3];
        Assert.True(alive > 0, $"Expected surfels to spawn, got alive={alive}");
        Assert.True(allocatedRays > 0, $"Expected rays to be traced, got allocatedRays={allocatedRays}");
        Assert.Equal((uint)game.maxSurfels, freeTop + alive);

        var center = game.Pixel(Size / 2, Size / 2);
        var expectedDirect = Sky.ToLinear().R;
        // Ambient + surfel GI under open sky should roughly double the white plane brightness
        Assert.InRange(center.R / expectedDirect, 1.5f, 2.5f);
    }

    [SkippableFact]
    public void SurfelsWorkWithMultisamplePrepassAndMovingGeometry()
    {
        var game = new SurfelGITest(MultisampleCount.X4, movePlane: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.NotNull(game.counters);
        var freeTop = game.counters[0];
        var alive = game.counters[1];
        Assert.True(alive > 0, $"Expected surfels alive under MSAA+motion, got alive={alive}");
        Assert.Equal((uint)game.maxSurfels, freeTop + alive);

        var center = game.Pixel(Size / 2, Size / 2);
        var expectedDirect = Sky.ToLinear().R;
        Assert.InRange(center.R / expectedDirect, 1.5f, 2.5f);
    }

    [SkippableFact]
    public void PrepassSelectorFollowsStageSettingsAndOtherRenderers()
    {
        var game = new SurfelGITest(MultisampleCount.None, movePlane: false, checkSelectorLifecycle: true);
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(1, game.selectorsWhileEnabled);
        Assert.Equal(1, game.selectorsAfterStageSwitch);
        Assert.Equal(0, game.selectorsForStageAAfterSwitch);
        Assert.Equal(0, game.selectorsWhileDisabled);
        Assert.Equal(1, game.selectorsAfterReenable);
        Assert.Equal(1, game.selectorsWithForeignSelector);
        Assert.Equal(1, game.selectorsAfterForeignRemoval);
        Assert.Equal(0, game.CountPrepassSelectors());
    }
}
