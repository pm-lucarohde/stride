// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Compositing;
using Stride.Rendering.ComputeEffect;
using Stride.Rendering.Images;
using Stride.Rendering.Lights;
using Stride.Rendering.RayTracing.SurfelGI;
using Stride.Rendering.Shadows;

namespace Stride.Rendering.RayTracing;

/// <summary>A forward renderer that keeps a ray tracing scene of the models it renders, and lights it with surfel GI.</summary>
/// <remarks>Each camera it draws gets its own probes and surfels, with their memory and GPU time. On a device without
/// inline ray tracing it renders like <see cref="ForwardRenderer"/> and logs why once.</remarks>
[Display("Forward & ray tracing renderer")]
public class ForwardRendererRayTracing : ForwardRenderer
{
    private const int DebugThreads = 8;
    private const int TimestampRingSize = 4;
    private const int TimestampCount = 10;
    // A camera that pauses for a moment finds its light again
    private const int CameraReleaseFrames = 30;
    private const string PrepassEffectName = "SurfelPrepassEffect";
    private static readonly Logger Log = GlobalLogger.GetLogger(nameof(ForwardRendererRayTracing));

    private readonly RayTracingLighting lighting = new();
    private readonly HashSet<RenderModel> requestedDeformations = [];
    private readonly HashSet<RenderModel> currentDeformations = [];
    private readonly List<RenderModel> staleDeformations = [];
    private readonly QueryPool[] timestampPools = new QueryPool[TimestampRingSize];
    private readonly bool[] timestampPoolWritten = new bool[TimestampRingSize];
    private readonly long[] timestampBuffer = new long[TimestampCount];
    private IShadowMapRenderer shadowMapRenderer;
    private RayTracingScene scene;
    private readonly Dictionary<RenderView, CameraIllumination> cameras = [];
    private readonly List<RenderView> releasedCameras = [];
    private readonly List<Vector3> viewPositions = [];
    // The camera that is collected or drawn, null without GI
    private CameraIllumination camera;
    private SurfelTransformTable transformTable;
    private ComputeEffectShader hitAlbedoEffect;
    private ImageScaler debugScaler;
    private ModelRenderProcessor lastModelProcessor;
    private MeshRenderFeature meshFeature;
    private ForwardLightingRenderFeature lightingFeature;
    private RayTracedShadowLightRenderer[] shadowLightRenderers;
    private MeshTransparentRenderStageSelector addedPrepassSelector;
    private QueryPool activeTimestampPool;
    private int activeTimestampSlot = -1;
    private int activeTimestampNext;
    private int timestampWriteIndex;
    private long lastPrepassBytes;
    private int lastCollectedFrame = -1;
    private bool tracesShadows;

    /// <summary>Gets or sets what is drawn over the view to inspect the ray tracing scene.</summary>
    [DefaultValue(RayTracingDebugView.None)]
    public RayTracingDebugView DebugView { get; set; }

    /// <summary>Gets or sets the color of the debug views where a ray hits nothing.</summary>
    public Color4 DebugMissColor { get; set; } = new(0.1f, 0.1f, 0.15f, 1);

    /// <summary>Gets or sets whether GPU timestamp queries are recorded for <see cref="LastTimings"/>.</summary>
    [DefaultValue(false)]
    public bool ProfilingEnabled { get; set; }

    /// <summary>Gets the most recent completed GPU timings when <see cref="ProfilingEnabled"/> is enabled.</summary>
    [DataMemberIgnore]
    public SurfelGITimings LastTimings { get; private set; }

    /// <summary>Gets or sets the settings of surfel GI, which <see cref="LightSurfelGI"/> lights read.</summary>
    [DataMember(110)]
    [Display("Surfel GI")]
    public SurfelGISettings GlobalIllumination { get; set; } = new();

    /// <summary>Gets or sets the settings of ray-traced shadows, which replace the shadow maps of this renderer's views.</summary>
    [DataMember(120)]
    [Display("Ray-traced shadows")]
    public RayTracedShadowSettings Shadows { get; set; } = new();

    /// <summary>Reports the GPU memory allocated for probes, surfels, grid, rays, prepass, indirect diffuse and AS, over all cameras.</summary>
    public SurfelGIMemoryReport GetMemoryReport()
    {
        long probesBytes = 0, surfelsBytes = 0, gridBytes = 0, raysBytes = 0, indirectBytes = 0;
        foreach (var illumination in cameras.Values)
        {
            probesBytes += illumination.Clipmap?.AllocatedBytes ?? 0L;
            var (surfels, grid, rays, indirect) = illumination.Surfels?.GetMemoryUsage() ?? (0L, 0L, 0L, 0L);
            surfelsBytes += surfels;
            gridBytes += grid;
            raysBytes += rays;
            indirectBytes += indirect;
        }
        surfelsBytes += transformTable?.Buffer?.SizeInBytes ?? 0L;
        var (asBytes, auxBytes) = scene?.GetMemoryUsage() ?? (0L, 0L);
        return new SurfelGIMemoryReport(probesBytes, surfelsBytes, gridBytes, raysBytes, lastPrepassBytes, indirectBytes, asBytes, auxBytes);
    }

    internal RayTracingScene Scene => scene;

    internal RayTracingLighting Lighting => lighting;

    /// <summary>Gets the probes of the camera drawn last.</summary>
    internal ProbeClipmap Clipmap => camera?.Clipmap;

    /// <summary>Gets the surfels of the camera drawn last.</summary>
    internal SurfelGIPipeline SurfelGI => camera?.Surfels;

    internal int CameraCount => cameras.Count;

    private bool UseSurfels => scene is not null && GBufferRenderStage is not null && GlobalIllumination is { Enabled: true, SurfelsEnabled: true };

    protected override bool ShouldRunGBufferPass => base.ShouldRunGBufferPass || UseSurfels;

    protected override void InitializeCore()
    {
        base.InitializeCore();
        if (!RayTracingScene.IsSupported(GraphicsDevice, out var reason))
        {
            Log.Info($"Ray tracing is off: {reason}.");
            return;
        }
        scene = new RayTracingScene(GraphicsDevice);
        transformTable = new SurfelTransformTable(GraphicsDevice);
        hitAlbedoEffect = ToLoadAndUnload(new ComputeEffectShader(Context)
        {
            ShaderSourceName = "RayTracingHitAlbedoDebug",
            ThreadNumbers = new Int3(DebugThreads, DebugThreads, 1),
        });
        debugScaler = ToLoadAndUnload(new ImageScaler());

        meshFeature = Context.RenderSystem.RenderFeatures.OfType<MeshRenderFeature>().FirstOrDefault();
        lightingFeature = meshFeature?.RenderFeatures.OfType<ForwardLightingRenderFeature>().FirstOrDefault();
        shadowMapRenderer = lightingFeature?.ShadowMapRenderer;
        // Ensure MeshRenderFeature stamps per-object transform IDs into the prepass PerDraw cbuffer
        if (meshFeature is not null && !meshFeature.RenderFeatures.OfType<SurfelTransformIdRenderFeature>().Any())
        {
            var feature = new SurfelTransformIdRenderFeature();
            meshFeature.RenderFeatures.Add(feature);
            feature.Initialize(Context);
        }
    }

    protected override void ValidateGBufferStageOutput(RenderOutputValidator renderOutputValidator, RenderContext renderContext)
    {
        base.ValidateGBufferStageOutput(renderOutputValidator, renderContext);
        if (UseSurfels)
        {
            renderOutputValidator.Add<NormalTargetSemantic>(PixelFormat.R16G16_SNorm);
            renderOutputValidator.Add<TransformIdTargetSemantic>(PixelFormat.R32_Float);
        }
    }

    protected override void CollectCore(RenderContext context)
    {
        base.CollectCore(context);
        var frame = context.RenderSystem.FrameCounter;
        if (frame != lastCollectedFrame)
        {
            lastCollectedFrame = frame;
            viewPositions.Clear();
            ReleaseCameras(frame);
        }
        viewPositions.Add(ViewPosition(context));
        var sceneInstance = SceneInstance.GetCurrent(context);
        var modelProcessor = sceneInstance?.GetProcessor<ModelRenderProcessor>();
        // Lights bind the scene while the frame prepares, before Draw updates it
        scene?.Reserve(modelProcessor);
        var traceShadows = scene is not null && lightingFeature is not null && Shadows is { Enabled: true };
        tracesShadows = traceShadows;
        if (traceShadows)
        {
            EnsureShadowLightRenderers();
            if (!HasShadowedLightThatCannotTrace(sceneInstance))
                shadowMapRenderer?.RenderViewsWithShadows.Remove(context.RenderView);
        }
        if (scene is not null)
            SyncComputeDeformations(modelProcessor);

        var settings = GlobalIllumination;
        if (scene is null || settings is not { Enabled: true })
        {
            RemovePrepassSelector();
            DisposeCameras();
        }
        else
        {
            if (!cameras.TryGetValue(CameraKey(context.RenderView), out camera))
                cameras.Add(CameraKey(context.RenderView), camera = new CameraIllumination());
            camera.LastCollectedFrame = frame;
            if (camera.Clipmap is not null && !camera.Clipmap.Matches(settings))
            {
                camera.Clipmap.Dispose();
                camera.Clipmap = null;
            }
            camera.Clipmap ??= new ProbeClipmap(context, settings);
            // Lights read the placement of the probes when they prepare, before the frame draws
            camera.Clipmap.Place(ViewPosition(context));

            if (UseSurfels)
            {
                if (camera.Surfels is not null && !camera.Surfels.Matches(settings))
                {
                    camera.Surfels.Dispose();
                    camera.Surfels = null;
                }
                camera.Surfels ??= new SurfelGIPipeline(context, settings);
                EnsurePrepassSelector();
                // The depth buffer can differ from the viewport (stereo eyes, a reused larger buffer): the pipeline keeps the size the view drew
                var viewport = context.ViewportState.Viewport0;
                camera.Surfels.EnsureScreenTargets(context.RenderView, (int)viewport.Width, (int)viewport.Height, frame);
                transformTable.Update(modelProcessor?.RenderModels, frame, Math.Max(settings.SurfelRecycleFrames, 4) + 2);
            }
            else
            {
                RemovePrepassSelector();
                camera.Surfels?.Dispose();
                camera.Surfels = null;
            }
        }
        // Lights and per-draw transform IDs find this renderer's state through the view, so several cameras stay apart
        var views = RayTracingViews.Get(context);
        views.RemoveBefore(frame);
        if (scene is not null)
        {
            views.Set(context.RenderView, new RayTracingViews.State(this, frame, scene, traceShadows ? Shadows : null,
                                                                   camera?.Clipmap, camera?.Surfels, camera?.Surfels is not null ? transformTable : null));
        }
    }

    // Stereo eyes take their lighting from the view the renderer collects
    private static RenderView CameraKey(RenderView view) => view.LightingView ?? view;

    private void ReleaseCameras(int frame)
    {
        foreach (var (view, illumination) in cameras)
        {
            if (frame - illumination.LastCollectedFrame > CameraReleaseFrames)
                releasedCameras.Add(view);
        }
        foreach (var view in releasedCameras)
        {
            cameras[view].Dispose();
            cameras.Remove(view);
        }
        releasedCameras.Clear();
    }

    private void DisposeCameras()
    {
        foreach (var illumination in cameras.Values)
            illumination.Dispose();
        cameras.Clear();
        camera = null;
    }

    // Ahead of the renderers that use shadow maps: they get the lights these pass on
    private void EnsureShadowLightRenderers()
    {
        shadowLightRenderers ??= [new LightDirectionalRayTracedShadowRenderer(), new LightPointRayTracedShadowRenderer(), new LightSpotRayTracedShadowRenderer()];
        var renderers = lightingFeature.LightRenderers;
        foreach (var renderer in shadowLightRenderers)
        {
            if (!renderers.Contains(renderer))
                renderers.Insert(0, renderer);
        }
    }

    // Such a light keeps its shadow map, so the view still draws them
    private static bool HasShadowedLightThatCannotTrace(SceneInstance sceneInstance)
    {
        if (sceneInstance?.GetProcessor<LightProcessor>()?.Lights is not { } lights)
            return false;
        foreach (var light in lights)
        {
            if (light.Type is IDirectLight { Shadow.Enabled: true } directLight && !RayTracedShadowLightRenderer.CanTrace(directLight))
                return true;
        }
        return false;
    }

    // Surfels spawn from the normal and transform ID that only the surfel prepass effect writes.
    // Checked every frame: a selector of another renderer that this one relies on can go away at any time.
    private void EnsurePrepassSelector()
    {
        if (meshFeature is null)
            return;
        if (addedPrepassSelector is not null && addedPrepassSelector.OpaqueRenderStage != GBufferRenderStage)
            RemovePrepassSelector();
        foreach (var selector in meshFeature.RenderStageSelectors)
        {
            if (selector is TransparentRenderStageSelector { EffectName: PrepassEffectName } existing && existing.OpaqueRenderStage == GBufferRenderStage)
                return;
        }
        addedPrepassSelector = new MeshTransparentRenderStageSelector { OpaqueRenderStage = GBufferRenderStage, EffectName = PrepassEffectName };
        meshFeature.RenderStageSelectors.Add(addedPrepassSelector);
        Log.Info($"Surfel GI draws the {GBufferRenderStage.Name} stage with {PrepassEffectName}.");
    }

    private void RemovePrepassSelector()
    {
        if (addedPrepassSelector is not null)
        {
            meshFeature?.RenderStageSelectors.Remove(addedPrepassSelector);
            addedPrepassSelector = null;
        }
    }

    protected override void DrawCore(RenderContext context, RenderDrawContext drawContext)
    {
        activeTimestampPool = null;
        activeTimestampSlot = -1;
        activeTimestampNext = 0;
        camera = cameras.GetValueOrDefault(CameraKey(context.RenderView));
        if (scene is not null)
        {
            if (ProfilingEnabled && GraphicsDevice.TimestampFrequency > 0)
                BeginTimestamps(drawContext.CommandList);

            // Flush compute skinning/morphs before BLAS refit and overlap AS builds with shadow maps and prepass
            var sceneInstance = SceneInstance.GetCurrent(context);
            var modelProcessor = sceneInstance?.GetProcessor<ModelRenderProcessor>();
            if (modelProcessor is not null)
            {
                modelProcessor.FlushComputeDeformation();
                drawContext.CommandList.GlobalBarrier(BarrierSync.ComputeShader, BarrierAccess.ShaderWrite,
                                                      BarrierSync.AccelerationStructureBuild | BarrierSync.ComputeShader, BarrierAccess.ShaderRead);
            }
            scene.Update(drawContext.CommandList, modelProcessor, viewPositions, context.RenderSystem.FrameCounter);
            if (camera?.Surfels is not null)
                transformTable.Upload(drawContext.CommandList);
            RecordTimestamp(drawContext.CommandList, 1);

            if (camera?.Clipmap is not null && !ShouldRunGBufferPass)
            {
                RecordTimestamp(drawContext.CommandList, 3);
                lighting.Update(sceneInstance?.GetProcessor<LightProcessor>()?.Lights);
                lighting.Upload(GraphicsDevice, drawContext.CommandList);
                camera.Clipmap.Update(drawContext, scene, lighting, GlobalIllumination);
                RecordTimestamp(drawContext.CommandList, 4);
            }
        }
        base.DrawCore(context, drawContext);
        FinishTimestamps(drawContext.CommandList);
    }

    protected override void OnGBufferRendered(RenderContext context, RenderDrawContext drawContext)
    {
        base.OnGBufferRendered(context, drawContext);
        // Lights read the indirect texture of this view whenever it exists: an empty one sends them to the probes
        if (!TraceAndApply(context, drawContext))
            camera?.Surfels?.ClearIndirect(drawContext.CommandList, context.RenderView);
    }

    private bool TraceAndApply(RenderContext context, RenderDrawContext drawContext)
    {
        if (scene?.TopLevel is null)
            return false;

        if (ViewIndex == 0)
            RecordTimestamp(drawContext.CommandList, 2);

        // Shadow maps are already drawn before DrawView, so probes and surfels can tap the directional atlas
        var frame = context.RenderSystem.FrameCounter;
        if (camera?.Clipmap is not null && camera.LastProbeFrame != frame)
        {
            camera.LastProbeFrame = frame;
            if (ViewIndex == 0)
                RecordTimestamp(drawContext.CommandList, 3);
            var sceneInstance = SceneInstance.GetCurrent(context);
            // Stereo eyes share the shadow maps of their lighting view
            // With traced shadows the sun's shadow map is not drawn this frame, so ray hits trace the sun too
            lighting.Update(sceneInstance?.GetProcessor<LightProcessor>()?.Lights, tracesShadows ? null : shadowMapRenderer, context.RenderView.LightingView ?? context.RenderView);
            lighting.Upload(GraphicsDevice, drawContext.CommandList);
            camera.Clipmap.Update(drawContext, scene, lighting, GlobalIllumination);
            if (ViewIndex == 0)
                RecordTimestamp(drawContext.CommandList, 4);
        }

        // Side-by-side stereo without PostEffects shares one render target; fall back to world-space probes there
        if (camera is not { Surfels: { } surfelGI, Clipmap: { } clipmap } || (ViewCount > 1 && PostEffects is null))
            return false;

        var normalIndex = GBufferRenderStage.OutputValidator.Find<NormalTargetSemantic>();
        var idIndex = GBufferRenderStage.OutputValidator.Find<TransformIdTargetSemantic>();
        if (normalIndex < 0 || idIndex < 0 || CurrentDepthStencil is null)
            return false;

        var normalTexture = CurrentGBufferRenderTargets[normalIndex];
        var transformIdTexture = CurrentGBufferRenderTargets[idIndex];
        var samples = Math.Max((int)normalTexture.MultisampleCount, 1);
        lastPrepassBytes = (long)normalTexture.Width * normalTexture.Height * samples
            * (normalTexture.Format.SizeInBytes + transformIdTexture.Format.SizeInBytes);

        var runWorldUpdate = camera.LastSurfelFrame != frame;
        var invViewProj = Matrix.Invert(context.RenderView.ViewProjection);
        var pool = ViewIndex == 0 ? activeTimestampPool : null;
        var updated = surfelGI.Update(drawContext, scene, lighting, clipmap, transformTable, GlobalIllumination,
                                      CurrentDepthStencil, normalTexture, transformIdTexture,
                                      context.RenderView, in context.RenderView.View, in invViewProj, ViewPosition(context), frame,
                                      runWorldUpdate, pool, timestampBase: 5);
        if (updated)
            camera.LastSurfelFrame = frame;
        if (pool is not null && updated)
            activeTimestampNext = TimestampCount;

        // Restore depth buffer layout for the opaque pass that follows
        drawContext.CommandList.ResourceBarrierTransition(CurrentDepthStencil, BarrierLayout.DepthStencilWrite);
        return updated;
    }

    protected override void DrawView(RenderContext context, RenderDrawContext drawContext, int eyeIndex, int eyeCount)
    {
        base.DrawView(context, drawContext, eyeIndex, eyeCount);
        if (DebugView == RayTracingDebugView.None || scene?.TopLevel is null)
            return;
        if (DebugView == RayTracingDebugView.HitAlbedo)
            DrawHitAlbedo(context, drawContext);
        else if (camera is { Surfels: { } surfelGI, Clipmap: { } clipmap })
            DrawSurfelDebugView(context, drawContext, surfelGI, clipmap);
    }

    protected override void Destroy()
    {
        RemovePrepassSelector();
        if (Context is not null)
            RayTracingViews.Find(Context)?.Remove(this);
        if (lastModelProcessor is not null)
        {
            foreach (var renderModel in requestedDeformations)
                lastModelProcessor.ReleaseComputeDeformation(renderModel);
            lastModelProcessor = null;
        }
        for (int i = 0; i < timestampPools.Length; i++)
        {
            timestampPools[i]?.Dispose();
            timestampPools[i] = null;
            timestampPoolWritten[i] = false;
        }
        foreach (var renderer in shadowLightRenderers ?? [])
            lightingFeature.LightRenderers.Remove(renderer);
        shadowLightRenderers = null;
        lighting.Dispose();
        requestedDeformations.Clear();
        currentDeformations.Clear();
        staleDeformations.Clear();
        DisposeCameras();
        transformTable?.Dispose();
        transformTable = null;
        scene?.Dispose();
        scene = null;
        base.Destroy();
    }

    private void SyncComputeDeformations(ModelRenderProcessor modelProcessor)
    {
        if (!ReferenceEquals(lastModelProcessor, modelProcessor))
        {
            if (lastModelProcessor is not null)
            {
                foreach (var renderModel in requestedDeformations)
                    lastModelProcessor.ReleaseComputeDeformation(renderModel);
            }
            requestedDeformations.Clear();
            lastModelProcessor = modelProcessor;
        }
        currentDeformations.Clear();
        if (modelProcessor is not null)
        {
            foreach (var (component, renderModel) in modelProcessor.RenderModels)
            {
                if (!component.Enabled || component.Model?.Meshes is not { Count: > 0 } meshes)
                    continue;
                var modelSettings = component.Entity?.Get<RayTracingModelSettings>();
                if (modelSettings is { Enabled: false } || modelSettings?.ProxyModel is not null)
                    continue;
                if (!HasSkinning(meshes))
                    continue;
                currentDeformations.Add(renderModel);
                if (requestedDeformations.Add(renderModel))
                    modelProcessor.RequestComputeDeformation(renderModel);
            }
        }
        foreach (var renderModel in requestedDeformations)
        {
            if (!currentDeformations.Contains(renderModel))
                staleDeformations.Add(renderModel);
        }
        foreach (var renderModel in staleDeformations)
        {
            requestedDeformations.Remove(renderModel);
            modelProcessor?.ReleaseComputeDeformation(renderModel);
        }
        staleDeformations.Clear();
    }

    private static bool HasSkinning(List<Mesh> meshes)
    {
        for (int i = 0; i < meshes.Count; i++)
        {
            if (meshes[i].Skinning is not null)
                return true;
        }
        return false;
    }

    private static Vector3 ViewPosition(RenderContext context) => Matrix.Invert(context.RenderView.View).TranslationVector;

    private void DrawHitAlbedo(RenderContext context, RenderDrawContext drawContext)
    {
        var width = viewOutputTarget.ViewWidth;
        var height = viewOutputTarget.ViewHeight;
        var output = context.Allocator.GetTemporaryTexture2D(width, height, PixelFormat.R16G16B16A16_Float, TextureFlags.ShaderResource | TextureFlags.UnorderedAccess);
        try
        {
            var commandList = drawContext.CommandList;
            commandList.ResourceBarrierTransition(output, BarrierLayout.UnorderedAccess);
            scene.SetParameters(hitAlbedoEffect.Parameters);
            hitAlbedoEffect.Parameters.Set(RayTracingHitAlbedoDebugKeys.InverseViewProjection, Matrix.Invert(context.RenderView.ViewProjection));
            hitAlbedoEffect.Parameters.Set(RayTracingHitAlbedoDebugKeys.OutputSize, new Int2(width, height));
            hitAlbedoEffect.Parameters.Set(RayTracingHitAlbedoDebugKeys.MissColor, DebugMissColor);
            hitAlbedoEffect.Parameters.Set(RayTracingHitAlbedoDebugKeys.Output, output);
            hitAlbedoEffect.ThreadGroupCounts = new Int3((width + DebugThreads - 1) / DebugThreads, (height + DebugThreads - 1) / DebugThreads, 1);
            hitAlbedoEffect.Draw(drawContext);
            commandList.ResourceBarrierTransition(output, BarrierLayout.ShaderResource);

            debugScaler.SetInput(output);
            debugScaler.SetOutput(viewOutputTarget);
            debugScaler.Draw(drawContext);
        }
        finally
        {
            context.Allocator.ReleaseReference(output);
        }
    }

    private void DrawSurfelDebugView(RenderContext context, RenderDrawContext drawContext, SurfelGIPipeline surfelGI, ProbeClipmap clipmap)
    {
        var normalIndex = GBufferRenderStage?.OutputValidator.Find<NormalTargetSemantic>() ?? -1;
        if (normalIndex < 0 || normalIndex >= CurrentGBufferRenderTargets.Count || CurrentDepthStencil is null)
            return;

        var width = viewOutputTarget.ViewWidth;
        var height = viewOutputTarget.ViewHeight;
        var output = context.Allocator.GetTemporaryTexture2D(width, height, PixelFormat.R16G16B16A16_Float, TextureFlags.ShaderResource | TextureFlags.UnorderedAccess);
        try
        {
            var commandList = drawContext.CommandList;
            commandList.ResourceBarrierTransition(CurrentDepthStencil, BarrierLayout.ShaderResource);
            var invViewProj = Matrix.Invert(context.RenderView.ViewProjection);
            var drawn = surfelGI.DrawDebugView(drawContext, context.RenderView, clipmap, CurrentDepthStencil, CurrentGBufferRenderTargets[normalIndex],
                                               in invViewProj, DebugView, DebugMissColor, output);
            commandList.ResourceBarrierTransition(CurrentDepthStencil, BarrierLayout.DepthStencilWrite);
            if (!drawn)
                return;

            debugScaler.SetInput(output);
            debugScaler.SetOutput(viewOutputTarget);
            debugScaler.Draw(drawContext);
        }
        finally
        {
            context.Allocator.ReleaseReference(output);
        }
    }

    private void BeginTimestamps(CommandList commandList)
    {
        var slot = timestampWriteIndex % TimestampRingSize;
        var pool = timestampPools[slot] ??= QueryPool.New(GraphicsDevice, QueryType.Timestamp, TimestampCount);
        if (timestampPoolWritten[slot])
        {
            // Never overwrite a pool still in flight on the GPU (would violate Vulkan reset rules)
            if (!pool.TryGetData(timestampBuffer))
                return;
            var msPerTick = 1000.0 / GraphicsDevice.TimestampFrequency;
            float Delta(int a, int b) => (float)Math.Max(0.0, (timestampBuffer[b] - timestampBuffer[a]) * msPerTick);
            LastTimings = new SurfelGITimings(
                SceneUpdateMs: Delta(0, 1),
                PrepassMs: Delta(1, 2),
                ProbesMs: Delta(3, 4),
                SurfelUpdateAndGridMs: Delta(5, 6),
                SurfelTraceMs: Delta(6, 7),
                SurfelIntegrateAndShareMs: Delta(7, 8),
                SurfelApplyMs: Delta(8, 9));
            timestampPoolWritten[slot] = false;
        }
        timestampWriteIndex++;
        activeTimestampPool = pool;
        activeTimestampSlot = slot;
        commandList.WriteTimestamp(pool, 0);
        activeTimestampNext = 1;
    }

    private void RecordTimestamp(CommandList commandList, int index)
    {
        if (activeTimestampPool is null || index < activeTimestampNext)
            return;
        for (int t = activeTimestampNext; t <= index && t < TimestampCount; t++)
            commandList.WriteTimestamp(activeTimestampPool, t);
        activeTimestampNext = Math.Min(index + 1, TimestampCount);
    }

    private void FinishTimestamps(CommandList commandList)
    {
        if (activeTimestampPool is null)
            return;
        for (int t = activeTimestampNext; t < TimestampCount; t++)
            commandList.WriteTimestamp(activeTimestampPool, t);
        timestampPoolWritten[activeTimestampSlot] = true;
        activeTimestampPool = null;
        activeTimestampSlot = -1;
        activeTimestampNext = 0;
    }
}
