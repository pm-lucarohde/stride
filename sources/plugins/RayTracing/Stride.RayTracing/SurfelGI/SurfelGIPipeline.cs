// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.ComputeEffect;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Runs the GPU surfel pool, spatial grid, ray budgeting/binning/tracing, integration and upsampled apply.</summary>
internal sealed class SurfelGIPipeline : IDisposable
{
    private const int SurfelsPerRow = 512;
    private const int RadialDepthSize = 4;
    private const int GuidingSize = 6;
    private const int TotalGridCells = 143360;
    private const int RayBinCount = 256;
    private const int AliveIndirectOffset = 0;
    private const int RaysIndirectOffset = 16;
    // Frames the temporal pass averages on a surface that stays in view
    private const float MaxHistoryFrames = 32.0f;
    // Circular bilateral blur radii in meters (paired with per-pixel disk rotation to avoid ring stamping)
    private static readonly float[] DenoiseRadii = [0.09f, 0.2f, 0.42f, 0.85f];
    // Rotated across 4 passes (0, 45, 22.5, 67.5 degrees) so taps form an isotropic multi-scale disk
    private static readonly Vector2[] DenoiseRotations =
    [
        new(1.0f, 0.0f),
        new(0.70710678f, 0.70710678f),
        new(0.92387953f, 0.38268343f),
        new(0.38268343f, 0.92387953f),
    ];

    private readonly GraphicsDevice device;
    private readonly ComputeEffectShader initEffect;
    private readonly ComputeEffectShader gridClearEffect;
    private readonly ComputeEffectShader updateEffect;
    private readonly ComputeEffectShader gridPrepareEffect;
    private readonly ComputeEffectShader gridScatterEffect;
    private readonly ComputeEffectShader spawnEffect;
    private readonly ComputeEffectShader spawnMSEffect;
    private readonly ComputeEffectShader prepareRaysEffect;
    private readonly ComputeEffectShader rayGenEffect;
    private readonly ComputeEffectShader rayBinPrefixEffect;
    private readonly ComputeEffectShader rayBinScatterEffect;
    private readonly ComputeEffectShader traceEffect;
    private readonly ComputeEffectShader integrateEffect;
    private readonly ComputeEffectShader shareEffect;
    private readonly ComputeEffectShader applyQuarterEffect;
    private readonly ComputeEffectShader applyQuarterMSEffect;
    private readonly ComputeEffectShader temporalEffect;
    private readonly ComputeEffectShader temporalMSEffect;
    private readonly ComputeEffectShader upsampleEffect;
    private readonly ComputeEffectShader upsampleMSEffect;
    private readonly ComputeEffectShader[] denoiseEffects = new ComputeEffectShader[DenoiseRadii.Length];
    private readonly RenderContext renderContext;
    private ComputeEffectShader debugViewEffect;
    private ComputeEffectShader debugViewMSEffect;

    private readonly Buffer surfelStates;
    private readonly Buffer surfelMoments;
    private readonly Buffer surfelShared;
    private readonly Buffer surfelFreeStack;
    private readonly Buffer surfelAliveList;
    private readonly Buffer surfelCounters;
    private readonly Buffer surfelIndirectArgs;
    private readonly Buffer gridHeaders;
    private readonly Buffer gridCellCounts;
    private readonly Buffer gridSurfels;
    private readonly Buffer rayData;
    private readonly Buffer binnedRays;
    private readonly Buffer rayBinHeaders;
    private readonly Buffer rayHits;
    private readonly Texture radialDepth;
    private readonly Texture rayGuiding;

    // Views of one size share their screen textures: each view writes them just before its own opaque pass
    private readonly Dictionary<Int2, ScreenTargets> screenTargets = [];
    private readonly Dictionary<RenderView, Int2> viewSizes = [];
    private readonly Dictionary<RenderView, ViewHistory> viewHistories = [];
    private readonly List<RenderView> releasedViews = [];
    private readonly List<Int2> releasedSizes = [];
    private bool initialized;
    private Vector3 lastGridOrigin;
    private Vector3 lastCameraPosition;
    private float lastCellSize = 0.5f;
    private int lastFrameIndex;

    public SurfelGIPipeline(RenderContext context, SurfelGISettings settings)
    {
        renderContext = context;
        device = context.GraphicsDevice;
        MaxSurfels = Math.Clamp(settings.MaxSurfels, 256, 262144);
        RayBudget = Math.Clamp(settings.SurfelRayBudget, 256, 524288);
        // A surfel enters at most 8 grid cells (SurfelReachLimit)
        MaxGridEntries = MaxSurfels * 8;

        var rows = Math.Max((MaxSurfels + SurfelsPerRow - 1) / SurfelsPerRow, 1);
        var texFlags = TextureFlags.ShaderResource | TextureFlags.UnorderedAccess;
        radialDepth = Texture.New2D(device, SurfelsPerRow * RadialDepthSize, rows * RadialDepthSize, PixelFormat.R16G16_Float, texFlags);
        rayGuiding = Texture.New2D(device, SurfelsPerRow * GuidingSize, rows * GuidingSize, PixelFormat.R8_UNorm, texFlags);

        surfelStates = Buffer.Structured.New<Vector4>(device, MaxSurfels * 4, unorderedAccess: true);
        surfelMoments = Buffer.Structured.New<Vector4>(device, MaxSurfels * 2, unorderedAccess: true);
        surfelShared = Buffer.Structured.New<Int2>(device, MaxSurfels, unorderedAccess: true);
        surfelFreeStack = Buffer.Structured.New<uint>(device, MaxSurfels, unorderedAccess: true);
        surfelAliveList = Buffer.Structured.New<uint>(device, MaxSurfels, unorderedAccess: true);
        surfelCounters = Buffer.Structured.New<uint>(device, 16, unorderedAccess: true);
        surfelIndirectArgs = Buffer.New(device, 8 * sizeof(uint), sizeof(uint),
            BufferFlags.StructuredBuffer | BufferFlags.ShaderResource | BufferFlags.UnorderedAccess | BufferFlags.ArgumentBuffer, PixelFormat.None);
        gridHeaders = Buffer.Structured.New<Int2>(device, TotalGridCells, unorderedAccess: true);
        gridCellCounts = Buffer.Structured.New<uint>(device, TotalGridCells, unorderedAccess: true);
        gridSurfels = Buffer.Structured.New<uint>(device, MaxGridEntries, unorderedAccess: true);
        rayData = Buffer.Structured.New<Int4>(device, RayBudget, unorderedAccess: true);
        binnedRays = Buffer.Structured.New<Int4>(device, RayBudget, unorderedAccess: true);
        rayBinHeaders = Buffer.Structured.New<Int2>(device, RayBinCount, unorderedAccess: true);
        rayHits = Buffer.Structured.New<Vector4>(device, RayBudget, unorderedAccess: true);

        initEffect = NewCompute(context, "SurfelInit", 64, 1);
        gridClearEffect = NewCompute(context, "SurfelGridClear", 64, 1);
        updateEffect = NewCompute(context, "SurfelUpdate", 64, 1);
        gridPrepareEffect = NewCompute(context, "SurfelGridPrepare", 64, 1);
        gridScatterEffect = NewCompute(context, "SurfelGridScatter", 64, 1);
        spawnEffect = NewCompute(context, "SurfelSpawn", 8, 8);
        spawnMSEffect = NewCompute(context, "SurfelSpawnMS", 8, 8);
        prepareRaysEffect = NewCompute(context, "SurfelPrepareRays", 256, 1);
        rayGenEffect = NewCompute(context, "SurfelRayGen", 64, 1);
        rayBinPrefixEffect = NewCompute(context, "SurfelRayBinPrefix", 256, 1);
        rayBinScatterEffect = NewCompute(context, "SurfelRayBinScatter", 64, 1);
        traceEffect = NewCompute(context, "SurfelTrace", 64, 1);
        integrateEffect = NewCompute(context, "SurfelIntegrate", 64, 1);
        shareEffect = NewCompute(context, "SurfelShare", 64, 1);
        applyQuarterEffect = NewCompute(context, "SurfelApplyQuarter", 8, 8);
        applyQuarterMSEffect = NewCompute(context, "SurfelApplyQuarterMS", 8, 8);
        temporalEffect = NewCompute(context, "SurfelTemporal", 8, 8);
        temporalMSEffect = NewCompute(context, "SurfelTemporalMS", 8, 8);
        upsampleEffect = NewCompute(context, "SurfelUpsample", 8, 8);
        upsampleMSEffect = NewCompute(context, "SurfelUpsampleMS", 8, 8);
        for (int i = 0; i < denoiseEffects.Length; i++)
            denoiseEffects[i] = NewCompute(context, "SurfelDenoise", 8, 8);
    }

    public int MaxSurfels { get; }

    public int RayBudget { get; }

    public int MaxGridEntries { get; }

    /// <summary>Gets the full-resolution indirect diffuse texture of a view (.rgb = irradiance, .a = linear depth), or null before its first frame.</summary>
    public Texture IndirectDiffuse(RenderView view) => Targets(view)?.Full;

    /// <summary>Gets the indirect diffuse texture the last update wrote.</summary>
    internal Texture LatestIndirectDiffuse { get; private set; }

    internal Buffer Counters => surfelCounters;

    internal Buffer States => surfelStates;

    /// <summary>Gets GPU memory usage in bytes split into surfels, spatial grid, rays and indirect diffuse targets.</summary>
    internal (long SurfelsBytes, long GridBytes, long RaysBytes, long IndirectBytes) GetMemoryUsage()
    {
        long surfelsBytes = surfelStates.SizeInBytes + surfelMoments.SizeInBytes + surfelShared.SizeInBytes + surfelFreeStack.SizeInBytes
            + surfelAliveList.SizeInBytes + surfelCounters.SizeInBytes + surfelIndirectArgs.SizeInBytes
            + TextureBytes(radialDepth) + TextureBytes(rayGuiding);
        long gridBytes = gridHeaders.SizeInBytes + gridCellCounts.SizeInBytes + gridSurfels.SizeInBytes;
        long raysBytes = rayData.SizeInBytes + binnedRays.SizeInBytes + rayBinHeaders.SizeInBytes + rayHits.SizeInBytes;
        long indirectBytes = 0;
        foreach (var targets in screenTargets.Values)
            indirectBytes += TextureBytes(targets.QuarterNormal) + TextureBytes(targets.Full);
        foreach (var history in viewHistories.Values)
            indirectBytes += 2 * (TextureBytes(history.Light[0]) + TextureBytes(history.Surface[0]));
        return (surfelsBytes, gridBytes, raysBytes, indirectBytes);
    }

    private static long TextureBytes(Texture texture)
        => texture is null ? 0L : (long)texture.Width * texture.Height * texture.Format.SizeInBytes;

    public bool Matches(SurfelGISettings settings)
        => Math.Clamp(settings.MaxSurfels, 256, 262144) == MaxSurfels
           && Math.Clamp(settings.SurfelRayBudget, 256, 524288) == RayBudget;

    /// <summary>Clears the indirect diffuse texture of a view, so its lights take the probes in a frame where surfels do not apply.</summary>
    public void ClearIndirect(CommandList commandList, RenderView view)
    {
        if (Targets(view) is not { } targets)
            return;
        if (viewHistories.TryGetValue(view, out var history))
            history.IsValid = false;
        commandList.Clear(targets.Full, default);
        commandList.ResourceBarrierTransition(targets.Full, BarrierLayout.ShaderResource);
    }

    /// <summary>Ensures a view has quarter-rate and full-resolution indirect diffuse textures of the size its last frame drew.</summary>
    /// <remarks>Before its first frame the view takes <paramref name="fallbackWidth"/> by <paramref name="fallbackHeight"/>;
    /// textures that no view used for a few frames are released.</remarks>
    public void EnsureScreenTargets(RenderView view, int fallbackWidth, int fallbackHeight, int frame)
    {
        view = SizeKey(view);
        if (!viewSizes.TryGetValue(view, out var size))
            viewSizes[view] = size = new Int2(Math.Max(fallbackWidth, 1), Math.Max(fallbackHeight, 1));
        if (!screenTargets.TryGetValue(size, out var targets))
        {
            var flags = TextureFlags.ShaderResource | TextureFlags.UnorderedAccess | TextureFlags.RenderTarget;
            var normalFlags = TextureFlags.ShaderResource | TextureFlags.UnorderedAccess;
            var quarterWidth = (size.X + 1) / 2;
            var quarterHeight = (size.Y + 1) / 2;
            targets = new ScreenTargets(
                Texture.New2D(device, quarterWidth, quarterHeight, PixelFormat.R16G16_Float, normalFlags),
                Texture.New2D(device, size.X, size.Y, PixelFormat.R16G16B16A16_Float, flags));
            screenTargets.Add(size, targets);
        }
        targets.LastUsedFrame = frame;

        foreach (var (otherSize, other) in screenTargets)
        {
            if (frame - other.LastUsedFrame > 2)
                releasedSizes.Add(otherSize);
        }
        foreach (var released in releasedSizes)
        {
            screenTargets[released].Dispose();
            screenTargets.Remove(released);
            foreach (var gone in viewSizes.Where(x => x.Value == released).Select(x => x.Key).ToList())
                viewSizes.Remove(gone);
        }
        releasedSizes.Clear();

        foreach (var (otherView, history) in viewHistories)
        {
            if (frame - history.LastFrame > 2)
                releasedViews.Add(otherView);
        }
        foreach (var released in releasedViews)
        {
            viewHistories[released].Dispose();
            viewHistories.Remove(released);
        }
        releasedViews.Clear();
    }

    // Each view keeps its own history, also stereo eyes and views of one size, which share the other screen textures
    private ViewHistory History(RenderView view, int width, int height, int frame)
    {
        if (viewHistories.TryGetValue(view, out var history) && (history.Light[0].Width != width || history.Light[0].Height != height))
        {
            history.Dispose();
            history = null;
        }
        if (history is null)
            viewHistories[view] = history = new ViewHistory(device, width, height) { LastFrame = frame };
        return history;
    }

    private ScreenTargets Targets(RenderView view)
        => view is not null && viewSizes.TryGetValue(SizeKey(view), out var size) && screenTargets.TryGetValue(size, out var targets) ? targets : null;

    // Stereo eyes draw at one size and take their lighting from the view the renderer collects
    private static RenderView SizeKey(RenderView view) => view.LightingView ?? view;

    /// <summary>Runs one surfel GI frame: optional world update/trace/integrate/share, then view apply and upsample.</summary>
    /// <returns><c>false</c> when the screen textures do not match the view yet; the next collect resizes them.</returns>
    public bool Update(RenderDrawContext context, RayTracingScene scene, RayTracingLighting lighting, ProbeClipmap clipmap,
                       SurfelTransformTable transforms, SurfelGISettings settings,
                       Texture depthTexture, Texture normalTexture, Texture transformIdTexture,
                       RenderView renderView, in Matrix view, in Matrix inverseViewProjection, Vector3 cameraPosition, int frameIndex,
                       bool runWorldUpdate = true, QueryPool timestampPool = null, int timestampBase = 0)
    {
        var commandList = context.CommandList;
        var width = depthTexture.ViewWidth;
        var height = depthTexture.ViewHeight;
        // Lights already bound the textures of the size the view had: a new size gets its textures at the next collect
        if (Targets(renderView) is not { } targets || targets.Full.Width != width || targets.Full.Height != height)
        {
            ClearIndirect(commandList, renderView);
            viewSizes[SizeKey(renderView)] = new Int2(width, height);
            return false;
        }
        // This frame's history texture is free until the temporal pass, so the gather and the blur work in it
        var history = History(renderView, targets.QuarterNormal.Width, targets.QuarterNormal.Height, frameIndex);
        var quarterIndirect = history.Light[1];
        var fullIndirect = targets.Full;

        // A view that only applies (the second stereo eye) reads the grid where the world update placed it
        var cellSize = runWorldUpdate ? Math.Max(settings.SurfelGridCellSize, 0.1f) : lastCellSize;
        var gridOrigin = runWorldUpdate
            ? new Vector3(MathF.Round(cameraPosition.X / cellSize) * cellSize, MathF.Round(cameraPosition.Y / cellSize) * cellSize, MathF.Round(cameraPosition.Z / cellSize) * cellSize)
            : lastGridOrigin;
        var activeCameraPosition = runWorldUpdate ? cameraPosition : lastCameraPosition;
        lastGridOrigin = gridOrigin;
        lastCameraPosition = activeCameraPosition;
        lastCellSize = cellSize;
        lastFrameIndex = frameIndex;

        var isMsaa = depthTexture.IsMultiSampled;
        var sampleOffset = DepthSampleOffset(depthTexture.MultisampleCount);
        if (timestampPool is not null)
            commandList.WriteTimestamp(timestampPool, timestampBase);

        if (runWorldUpdate)
        {
            if (!initialized)
            {
                commandList.ResourceBarrierTransition(radialDepth, BarrierLayout.UnorderedAccess);
                commandList.ResourceBarrierTransition(rayGuiding, BarrierLayout.UnorderedAccess);
                commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.UnorderedAccess);
                commandList.ResourceBarrierTransition(surfelMoments, BarrierLayout.UnorderedAccess);
                commandList.ResourceBarrierTransition(surfelShared, BarrierLayout.UnorderedAccess);
                commandList.ResourceBarrierTransition(surfelFreeStack, BarrierLayout.UnorderedAccess);
                commandList.ResourceBarrierTransition(surfelCounters, BarrierLayout.UnorderedAccess);
                SetCommon(initEffect.Parameters, gridOrigin, cellSize, frameIndex);
                initEffect.Parameters.Set(SurfelInitKeys.SurfelStates, surfelStates);
                initEffect.Parameters.Set(SurfelInitKeys.SurfelMoments, surfelMoments);
                initEffect.Parameters.Set(SurfelInitKeys.SurfelSharedOutput, surfelShared);
                initEffect.Parameters.Set(SurfelInitKeys.SurfelFreeStack, surfelFreeStack);
                initEffect.Parameters.Set(SurfelInitKeys.SurfelCounters, surfelCounters);
                initEffect.Parameters.Set(SurfelInitKeys.SurfelRadialDepthOutput, radialDepth);
                initEffect.Parameters.Set(SurfelInitKeys.SurfelRayGuidingOutput, rayGuiding);
                initEffect.ThreadGroupCounts = new Int3((MaxSurfels + 63) / 64, 1, 1);
                initEffect.Draw(context);
                commandList.ResourceBarrierTransition(radialDepth, BarrierLayout.ShaderResource);
                commandList.ResourceBarrierTransition(rayGuiding, BarrierLayout.ShaderResource);
                commandList.ResourceBarrierTransition(surfelShared, BarrierLayout.ShaderResource);
                ComputeBarrier(commandList);
                initialized = true;
            }

            // 1. Clear spatial grid headers and reset per-frame counters
            commandList.ResourceBarrierTransition(gridHeaders, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelCounters, BarrierLayout.UnorderedAccess);
            SetCommon(gridClearEffect.Parameters, gridOrigin, cellSize, frameIndex);
            gridClearEffect.Parameters.Set(SurfelGridClearKeys.SurfelCounters, surfelCounters);
            gridClearEffect.Parameters.Set(SurfelGridClearKeys.GridHeaders, gridHeaders);
            gridClearEffect.ThreadGroupCounts = new Int3((TotalGridCells + 63) / 64, 1, 1);
            gridClearEffect.Draw(context);
            ComputeBarrier(commandList);

            // 2. Transform alive surfels, recycle stale ones, compact alive list and count grid touches
            commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelMoments, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelFreeStack, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelAliveList, BarrierLayout.UnorderedAccess);
            SetCommon(updateEffect.Parameters, gridOrigin, cellSize, frameIndex);
            updateEffect.Parameters.Set(SurfelUpdateKeys.TransformCount, (uint)transforms.Count);
            updateEffect.Parameters.Set(SurfelUpdateKeys.RecycleFrames, (uint)Math.Max(settings.SurfelRecycleFrames, 4));
            updateEffect.Parameters.Set(SurfelUpdateKeys.SurfelScreenRadius, Math.Clamp(settings.SurfelScreenRadius, 0.01f, 0.5f));
            updateEffect.Parameters.Set(SurfelUpdateKeys.SurfelTransforms, transforms.Buffer);
            updateEffect.Parameters.Set(SurfelUpdateKeys.SurfelStates, surfelStates);
            updateEffect.Parameters.Set(SurfelUpdateKeys.SurfelMoments, surfelMoments);
            updateEffect.Parameters.Set(SurfelUpdateKeys.SurfelFreeStack, surfelFreeStack);
            updateEffect.Parameters.Set(SurfelUpdateKeys.SurfelAliveList, surfelAliveList);
            updateEffect.Parameters.Set(SurfelUpdateKeys.SurfelCounters, surfelCounters);
            updateEffect.Parameters.Set(SurfelUpdateKeys.GridHeaders, gridHeaders);
            updateEffect.ThreadGroupCounts = new Int3((MaxSurfels + 63) / 64, 1, 1);
            updateEffect.Draw(context);
            ComputeBarrier(commandList);

            // 3. Prefix sum grid headers and write alive indirect dispatch args
            commandList.ResourceBarrierTransition(surfelIndirectArgs, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(gridCellCounts, BarrierLayout.UnorderedAccess);
            SetCommon(gridPrepareEffect.Parameters, gridOrigin, cellSize, frameIndex);
            gridPrepareEffect.Parameters.Set(SurfelGridPrepareKeys.SurfelCounters, surfelCounters);
            gridPrepareEffect.Parameters.Set(SurfelGridPrepareKeys.SurfelIndirectArgs, surfelIndirectArgs);
            gridPrepareEffect.Parameters.Set(SurfelGridPrepareKeys.GridHeaders, gridHeaders);
            gridPrepareEffect.Parameters.Set(SurfelGridPrepareKeys.GridCellCounts, gridCellCounts);
            gridPrepareEffect.ThreadGroupCounts = new Int3((TotalGridCells + 63) / 64, 1, 1);
            gridPrepareEffect.Draw(context);

            // 4. Scatter alive surfels into GridSurfels (indirect)
            commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelAliveList, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelCounters, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(gridCellCounts, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelIndirectArgs, BarrierLayout.IndirectArgument);
            commandList.ResourceBarrierTransition(gridSurfels, BarrierLayout.UnorderedAccess);
            ComputeIndirectBarrier(commandList);
            SetCommon(gridScatterEffect.Parameters, gridOrigin, cellSize, frameIndex);
            gridScatterEffect.Parameters.Set(SurfelGridScatterKeys.SurfelStates, surfelStates);
            gridScatterEffect.Parameters.Set(SurfelGridScatterKeys.SurfelAliveList, surfelAliveList);
            gridScatterEffect.Parameters.Set(SurfelGridScatterKeys.SurfelCounters, surfelCounters);
            gridScatterEffect.Parameters.Set(SurfelGridScatterKeys.GridHeaders, gridHeaders);
            gridScatterEffect.Parameters.Set(SurfelGridScatterKeys.GridCellCounts, gridCellCounts);
            gridScatterEffect.Parameters.Set(SurfelGridScatterKeys.GridSurfels, gridSurfels);
            gridScatterEffect.IndirectArguments = surfelIndirectArgs;
            gridScatterEffect.IndirectArgumentsOffset = AliveIndirectOffset;
            gridScatterEffect.Draw(context);

            // 5. Evaluate coverage and spawn new surfels from 16x16 prepass tiles
            commandList.ResourceBarrierTransition(depthTexture, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(normalTexture, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(transformIdTexture, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(gridHeaders, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(gridSurfels, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelFreeStack, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelShared, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(radialDepth, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelMoments, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelAliveList, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelCounters, BarrierLayout.UnorderedAccess);
            ComputeBarrier(commandList);

            var isOrtho = MathF.Abs(renderView.Projection.M34) < 1e-6f;
            var pixelsPerUnit = MathF.Max(MathF.Abs(renderView.Projection.M22) * height * 0.5f, 1e-3f);
            var tileWorldStep = 16.0f / pixelsPerUnit;
            var spawn = isMsaa ? spawnMSEffect : spawnEffect;
            SetCommon(spawn.Parameters, gridOrigin, cellSize, frameIndex);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.InverseViewProjection, inverseViewProjection);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.CameraPosition, cameraPosition);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.SurfelScreenRadius, Math.Clamp(settings.SurfelScreenRadius, 0.01f, 0.5f));
            spawn.Parameters.Set(SurfelSpawnBaseKeys.ScreenSize, new Int2(width, height));
            spawn.Parameters.Set(SurfelSpawnBaseKeys.DepthSampleOffset, sampleOffset);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.TileWorldBase, isOrtho ? tileWorldStep : 0.0f);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.TileWorldPerMeter, isOrtho ? 0.0f : tileWorldStep);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.SurfelRadialDepth, radialDepth);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.GridHeaders, gridHeaders);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.GridCellCounts, gridCellCounts);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.GridSurfels, gridSurfels);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.SurfelFreeStack, surfelFreeStack);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.SurfelSharedInput, surfelShared);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.SurfelStates, surfelStates);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.SurfelMoments, surfelMoments);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.SurfelAliveList, surfelAliveList);
            spawn.Parameters.Set(SurfelSpawnBaseKeys.SurfelCounters, surfelCounters);
            clipmap.SetSamplingParameters(spawn.Parameters);
            if (isMsaa)
            {
                spawn.Parameters.Set(SurfelSpawnMSKeys.DepthInput, depthTexture);
                spawn.Parameters.Set(SurfelSpawnMSKeys.NormalInput, normalTexture);
                spawn.Parameters.Set(SurfelSpawnMSKeys.TransformIdInput, transformIdTexture);
            }
            else
            {
                spawn.Parameters.Set(SurfelSpawnKeys.DepthInput, depthTexture);
                spawn.Parameters.Set(SurfelSpawnKeys.NormalInput, normalTexture);
                spawn.Parameters.Set(SurfelSpawnKeys.TransformIdInput, transformIdTexture);
            }
            spawn.ThreadGroupCounts = new Int3((width + 15) / 16, (height + 15) / 16, 1);
            spawn.Draw(context);

            if (timestampPool is not null)
                commandList.WriteTimestamp(timestampPool, timestampBase + 1);

            // 6. Update alive indirect args for newly spawned surfels and clear ray bins
            commandList.ResourceBarrierTransition(surfelIndirectArgs, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(rayBinHeaders, BarrierLayout.UnorderedAccess);
            ComputeBarrier(commandList);
            SetCommon(prepareRaysEffect.Parameters, gridOrigin, cellSize, frameIndex);
            prepareRaysEffect.Parameters.Set(SurfelPrepareRaysKeys.SurfelCounters, surfelCounters);
            prepareRaysEffect.Parameters.Set(SurfelPrepareRaysKeys.SurfelIndirectArgs, surfelIndirectArgs);
            prepareRaysEffect.Parameters.Set(SurfelPrepareRaysKeys.RayBinHeaders, rayBinHeaders);
            prepareRaysEffect.ThreadGroupCounts = new Int3(1, 1, 1);
            prepareRaysEffect.Draw(context);

            // 7. Budgeted ray allocation and cosine-plus-guiding ray generation (indirect)
            commandList.ResourceBarrierTransition(rayGuiding, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelAliveList, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelIndirectArgs, BarrierLayout.IndirectArgument);
            commandList.ResourceBarrierTransition(rayData, BarrierLayout.UnorderedAccess);
            ComputeIndirectBarrier(commandList);
            SetCommon(rayGenEffect.Parameters, gridOrigin, cellSize, frameIndex);
            rayGenEffect.Parameters.Set(SurfelRayGenKeys.SurfelRayBudget, (uint)RayBudget);
            rayGenEffect.Parameters.Set(SurfelRayGenKeys.SurfelRayGuiding, rayGuiding);
            rayGenEffect.Parameters.Set(SurfelRayGenKeys.SurfelAliveList, surfelAliveList);
            rayGenEffect.Parameters.Set(SurfelRayGenKeys.SurfelStates, surfelStates);
            rayGenEffect.Parameters.Set(SurfelRayGenKeys.SurfelCounters, surfelCounters);
            rayGenEffect.Parameters.Set(SurfelRayGenKeys.RayData, rayData);
            rayGenEffect.Parameters.Set(SurfelRayGenKeys.RayBinHeaders, rayBinHeaders);
            rayGenEffect.IndirectArguments = surfelIndirectArgs;
            rayGenEffect.IndirectArgumentsOffset = AliveIndirectOffset;
            rayGenEffect.Draw(context);

            // 8. Ray binning prefix sum and scatter for coherent tracing
            commandList.ResourceBarrierTransition(surfelIndirectArgs, BarrierLayout.UnorderedAccess);
            ComputeBarrier(commandList);
            SetCommon(rayBinPrefixEffect.Parameters, gridOrigin, cellSize, frameIndex);
            rayBinPrefixEffect.Parameters.Set(SurfelRayBinPrefixKeys.SurfelRayBudget, (uint)RayBudget);
            rayBinPrefixEffect.Parameters.Set(SurfelRayBinPrefixKeys.SurfelCounters, surfelCounters);
            rayBinPrefixEffect.Parameters.Set(SurfelRayBinPrefixKeys.SurfelIndirectArgs, surfelIndirectArgs);
            rayBinPrefixEffect.Parameters.Set(SurfelRayBinPrefixKeys.RayBinHeaders, rayBinHeaders);
            rayBinPrefixEffect.ThreadGroupCounts = new Int3(1, 1, 1);
            rayBinPrefixEffect.Draw(context);

            commandList.ResourceBarrierTransition(surfelCounters, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(rayData, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(binnedRays, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelIndirectArgs, BarrierLayout.IndirectArgument);
            ComputeIndirectBarrier(commandList);
            SetCommon(rayBinScatterEffect.Parameters, gridOrigin, cellSize, frameIndex);
            rayBinScatterEffect.Parameters.Set(SurfelRayBinScatterKeys.SurfelCounters, surfelCounters);
            rayBinScatterEffect.Parameters.Set(SurfelRayBinScatterKeys.RayData, rayData);
            rayBinScatterEffect.Parameters.Set(SurfelRayBinScatterKeys.RayBinHeaders, rayBinHeaders);
            rayBinScatterEffect.Parameters.Set(SurfelRayBinScatterKeys.BinnedRays, binnedRays);
            rayBinScatterEffect.IndirectArguments = surfelIndirectArgs;
            rayBinScatterEffect.IndirectArgumentsOffset = RaysIndirectOffset;
            rayBinScatterEffect.Draw(context);

            // 9. Inline hardware ray tracing of binned short rays
            commandList.ResourceBarrierTransition(binnedRays, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelShared, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(rayHits, BarrierLayout.UnorderedAccess);
            ComputeIndirectBarrier(commandList);
            SetCommon(traceEffect.Parameters, gridOrigin, cellSize, frameIndex);
            scene.SetParameters(traceEffect.Parameters);
            scene.SetEmissiveParameters(traceEffect.Parameters);
            lighting.SetParameters(device, traceEffect.Parameters);
            clipmap.SetSamplingParameters(traceEffect.Parameters);
            traceEffect.Parameters.Set(SurfelTraceKeys.SurfelRayLength, Math.Max(settings.SurfelRayLength, 1.0f));
            traceEffect.Parameters.Set(SurfelTraceKeys.SurfelCounters, surfelCounters);
            traceEffect.Parameters.Set(SurfelTraceKeys.SurfelStates, surfelStates);
            traceEffect.Parameters.Set(SurfelTraceKeys.SurfelSharedInput, surfelShared);
            traceEffect.Parameters.Set(SurfelTraceKeys.GridHeaders, gridHeaders);
            traceEffect.Parameters.Set(SurfelTraceKeys.GridSurfels, gridSurfels);
            traceEffect.Parameters.Set(SurfelTraceKeys.SurfelRadialDepth, radialDepth);
            traceEffect.Parameters.Set(SurfelTraceKeys.BinnedRays, binnedRays);
            traceEffect.Parameters.Set(SurfelTraceKeys.RayHits, rayHits);
            traceEffect.IndirectArguments = surfelIndirectArgs;
            traceEffect.IndirectArgumentsOffset = RaysIndirectOffset;
            traceEffect.Draw(context);

            if (timestampPool is not null)
                commandList.WriteTimestamp(timestampPool, timestampBase + 2);

            // 10. Adaptive moving average integration, radial variance depth and ray guiding update
            commandList.ResourceBarrierTransition(rayHits, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(surfelMoments, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(radialDepth, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(rayGuiding, BarrierLayout.UnorderedAccess);
            ComputeIndirectBarrier(commandList);
            SetCommon(integrateEffect.Parameters, gridOrigin, cellSize, frameIndex);
            scene.SetParameters(integrateEffect.Parameters);
            scene.SetEmissiveParameters(integrateEffect.Parameters);
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.SurfelRayLength, Math.Max(settings.SurfelRayLength, 1.0f));
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.SurfelAliveList, surfelAliveList);
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.SurfelCounters, surfelCounters);
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.RayData, rayData);
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.RayHits, rayHits);
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.SurfelStates, surfelStates);
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.SurfelMoments, surfelMoments);
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.SurfelRadialDepthOutput, radialDepth);
            integrateEffect.Parameters.Set(SurfelIntegrateKeys.SurfelRayGuidingOutput, rayGuiding);
            integrateEffect.IndirectArguments = surfelIndirectArgs;
            integrateEffect.IndirectArgumentsOffset = AliveIndirectOffset;
            integrateEffect.Draw(context);

            // 11. World-space coplanar irradiance sharing into a separate read-only buffer
            commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(surfelShared, BarrierLayout.UnorderedAccess);
            commandList.ResourceBarrierTransition(radialDepth, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(rayGuiding, BarrierLayout.ShaderResource);
            ComputeIndirectBarrier(commandList);
            SetCommon(shareEffect.Parameters, gridOrigin, cellSize, frameIndex);
            shareEffect.Parameters.Set(SurfelShareKeys.SurfelAliveList, surfelAliveList);
            shareEffect.Parameters.Set(SurfelShareKeys.SurfelCounters, surfelCounters);
            shareEffect.Parameters.Set(SurfelShareKeys.GridHeaders, gridHeaders);
            shareEffect.Parameters.Set(SurfelShareKeys.GridSurfels, gridSurfels);
            shareEffect.Parameters.Set(SurfelShareKeys.SurfelStates, surfelStates);
            shareEffect.Parameters.Set(SurfelShareKeys.SurfelSharedOutput, surfelShared);
            shareEffect.IndirectArguments = surfelIndirectArgs;
            shareEffect.IndirectArgumentsOffset = AliveIndirectOffset;
            shareEffect.Draw(context);

            if (timestampPool is not null)
                commandList.WriteTimestamp(timestampPool, timestampBase + 3);
        }
        else
        {
            commandList.ResourceBarrierTransition(depthTexture, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(normalTexture, BarrierLayout.ShaderResource);
            if (timestampPool is not null)
            {
                commandList.WriteTimestamp(timestampPool, timestampBase + 1);
                commandList.WriteTimestamp(timestampPool, timestampBase + 2);
                commandList.WriteTimestamp(timestampPool, timestampBase + 3);
            }
        }

        // 12. Quarter-rate surfel gather
        commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(surfelShared, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(quarterIndirect, BarrierLayout.UnorderedAccess);
        commandList.ResourceBarrierTransition(fullIndirect, BarrierLayout.UnorderedAccess);
        commandList.ResourceBarrierTransition(targets.QuarterNormal, BarrierLayout.UnorderedAccess);
        ComputeBarrier(commandList);
        var qW = quarterIndirect.Width;
        var qH = quarterIndirect.Height;
        var apply = isMsaa ? applyQuarterMSEffect : applyQuarterEffect;
        SetCommon(apply.Parameters, gridOrigin, cellSize, frameIndex);
        clipmap.SetSamplingParameters(apply.Parameters);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.InverseViewProjection, inverseViewProjection);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.ViewMatrix, view);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.FullSize, new Int2(width, height));
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.QuarterSize, new Int2(qW, qH));
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.DepthSampleOffset, sampleOffset);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.SurfelStates, surfelStates);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.SurfelSharedInput, surfelShared);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.GridHeaders, gridHeaders);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.GridSurfels, gridSurfels);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.SurfelRadialDepth, radialDepth);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.QuarterIndirectOutput, fullIndirect);
        apply.Parameters.Set(SurfelApplyQuarterBaseKeys.QuarterNormalOutput, targets.QuarterNormal);
        if (isMsaa)
        {
            apply.Parameters.Set(SurfelApplyQuarterMSKeys.DepthInput, depthTexture);
            apply.Parameters.Set(SurfelApplyQuarterMSKeys.NormalInput, normalTexture);
        }
        else
        {
            apply.Parameters.Set(SurfelApplyQuarterKeys.DepthInput, depthTexture);
            apply.Parameters.Set(SurfelApplyQuarterKeys.NormalInput, normalTexture);
        }
        apply.ThreadGroupCounts = new Int3((qW + 7) / 8, (qH + 7) / 8, 1);
        apply.Draw(context);

        // 13. Circular world-space bilateral blur within each surface
        commandList.ResourceBarrierTransition(targets.QuarterNormal, BarrierLayout.ShaderResource);
        var isOrthoView = MathF.Abs(renderView.Projection.M34) < 1e-6f;
        var invM11 = MathF.Abs(renderView.Projection.M11) > 1e-6f ? 1.0f / renderView.Projection.M11 : 1.0f;
        var invM22 = MathF.Abs(renderView.Projection.M22) > 1e-6f ? 1.0f / renderView.Projection.M22 : 1.0f;
        var viewScale = new Vector2(invM11, invM22);
        var viewOffset = isOrthoView
            ? new Vector2(-renderView.Projection.M41, -renderView.Projection.M42)
            : new Vector2(renderView.Projection.M31, renderView.Projection.M32);
        var depthScale = isOrthoView ? 0.0f : 1.0f;
        var source = fullIndirect;
        var destination = quarterIndirect;
        for (int i = 0; i < DenoiseRadii.Length; i++)
        {
            ComputeBarrier(commandList);
            var denoise = denoiseEffects[i];
            SetCommon(denoise.Parameters, gridOrigin, cellSize, frameIndex);
            denoise.Parameters.Set(SurfelDenoiseKeys.ViewScale, viewScale);
            denoise.Parameters.Set(SurfelDenoiseKeys.ViewOffset, viewOffset);
            denoise.Parameters.Set(SurfelDenoiseKeys.DepthScale, depthScale);
            denoise.Parameters.Set(SurfelDenoiseKeys.QuarterSize, new Int2(qW, qH));
            denoise.Parameters.Set(SurfelDenoiseKeys.FilterRadius, DenoiseRadii[i]);
            denoise.Parameters.Set(SurfelDenoiseKeys.FilterRotation, DenoiseRotations[i]);
            denoise.Parameters.Set(SurfelDenoiseKeys.QuarterIndirectInput, source);
            denoise.Parameters.Set(SurfelDenoiseKeys.QuarterNormalInput, targets.QuarterNormal);
            denoise.Parameters.Set(SurfelDenoiseKeys.QuarterIndirectOutput, destination);
            denoise.ThreadGroupCounts = new Int3((qW + 7) / 8, (qH + 7) / 8, 1);
            denoise.Draw(context);
            (source, destination) = (destination, source);
        }

        // 14. Long temporal accumulation on the surface; the even number of blur passes ends in fullIndirect
        var light = history.Light;
        var surface = history.Surface;
        var useHistory = history.IsValid && history.LastFrame == frameIndex - 1;
        Matrix.Invert(ref history.ViewProjection, out var prevInverseViewProjection);
        commandList.ResourceBarrierTransition(fullIndirect, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(transformIdTexture, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(light[0], BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(surface[0], BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(light[1], BarrierLayout.UnorderedAccess);
        commandList.ResourceBarrierTransition(surface[1], BarrierLayout.UnorderedAccess);
        ComputeBarrier(commandList);
        var temporal = isMsaa ? temporalMSEffect : temporalEffect;
        SetCommon(temporal.Parameters, gridOrigin, cellSize, frameIndex);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.InverseViewProjection, inverseViewProjection);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.ViewMatrix, view);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.PrevViewProjection, history.ViewProjection);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.PrevInverseViewProjection, prevInverseViewProjection);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.PrevViewMatrix, history.View);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.FullSize, new Int2(width, height));
        temporal.Parameters.Set(SurfelTemporalBaseKeys.QuarterSize, new Int2(qW, qH));
        temporal.Parameters.Set(SurfelTemporalBaseKeys.DepthSampleOffset, sampleOffset);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.HasHistory, useHistory ? 1u : 0u);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.TransformCount, (uint)transforms.Count);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.MaxHistory, MaxHistoryFrames);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.SurfelTransforms, transforms.Buffer);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.CurrentInput, fullIndirect);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.QuarterNormalInput, targets.QuarterNormal);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.HistoryInput, light[0]);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.HistorySurfaceInput, surface[0]);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.HistoryOutput, light[1]);
        temporal.Parameters.Set(SurfelTemporalBaseKeys.HistorySurfaceOutput, surface[1]);
        if (isMsaa)
        {
            temporal.Parameters.Set(SurfelTemporalMSKeys.DepthInput, depthTexture);
            temporal.Parameters.Set(SurfelTemporalMSKeys.TransformIdInput, transformIdTexture);
        }
        else
        {
            temporal.Parameters.Set(SurfelTemporalKeys.DepthInput, depthTexture);
            temporal.Parameters.Set(SurfelTemporalKeys.TransformIdInput, transformIdTexture);
        }
        temporal.ThreadGroupCounts = new Int3((qW + 7) / 8, (qH + 7) / 8, 1);
        temporal.Draw(context);

        // 15. Full-resolution joint bilateral upsample
        commandList.ResourceBarrierTransition(light[1], BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(fullIndirect, BarrierLayout.UnorderedAccess);
        ComputeBarrier(commandList);
        var upsample = isMsaa ? upsampleMSEffect : upsampleEffect;
        SetCommon(upsample.Parameters, gridOrigin, cellSize, frameIndex);
        upsample.Parameters.Set(SurfelUpsampleBaseKeys.InverseViewProjection, inverseViewProjection);
        upsample.Parameters.Set(SurfelUpsampleBaseKeys.ViewMatrix, view);
        upsample.Parameters.Set(SurfelUpsampleBaseKeys.FullSize, new Int2(width, height));
        upsample.Parameters.Set(SurfelUpsampleBaseKeys.QuarterSize, new Int2(qW, qH));
        upsample.Parameters.Set(SurfelUpsampleBaseKeys.DepthSampleOffset, sampleOffset);
        upsample.Parameters.Set(SurfelUpsampleBaseKeys.QuarterIndirectInput, light[1]);
        upsample.Parameters.Set(SurfelUpsampleBaseKeys.FullIndirectOutput, fullIndirect);
        if (isMsaa)
        {
            upsample.Parameters.Set(SurfelUpsampleMSKeys.DepthInput, depthTexture);
            upsample.Parameters.Set(SurfelUpsampleMSKeys.NormalInput, normalTexture);
        }
        else
        {
            upsample.Parameters.Set(SurfelUpsampleKeys.DepthInput, depthTexture);
            upsample.Parameters.Set(SurfelUpsampleKeys.NormalInput, normalTexture);
        }
        upsample.ThreadGroupCounts = new Int3((width + 7) / 8, (height + 7) / 8, 1);
        upsample.Draw(context);

        commandList.ResourceBarrierTransition(fullIndirect, BarrierLayout.ShaderResource);
        (light[0], light[1]) = (light[1], light[0]);
        (surface[0], surface[1]) = (surface[1], surface[0]);
        history.View = view;
        history.ViewProjection = renderView.ViewProjection;
        history.LastFrame = frameIndex;
        history.IsValid = true;
        LatestIndirectDiffuse = fullIndirect;
        if (timestampPool is not null)
            commandList.WriteTimestamp(timestampPool, timestampBase + 4);
        return true;
    }

    /// <summary>Renders a surfel or probe debug visualization into <paramref name="output"/>.</summary>
    /// <returns><c>false</c> when the view has no indirect texture yet, and <paramref name="output"/> is left unwritten.</returns>
    public bool DrawDebugView(RenderDrawContext context, RenderView renderView, ProbeClipmap clipmap, Texture depthTexture, Texture normalTexture,
                              in Matrix inverseViewProjection, RayTracingDebugView mode, Color4 missColor, Texture output)
    {
        if (Targets(renderView)?.Full is not { } fullIndirect)
            return false;
        var isMsaa = depthTexture.IsMultiSampled;
        var effect = isMsaa
            ? (debugViewMSEffect ??= NewCompute(renderContext, "SurfelGIDebugViewMS", 8, 8))
            : (debugViewEffect ??= NewCompute(renderContext, "SurfelGIDebugView", 8, 8));

        var commandList = context.CommandList;
        commandList.ResourceBarrierTransition(normalTexture, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(surfelStates, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(surfelMoments, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(gridHeaders, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(gridSurfels, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(radialDepth, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(fullIndirect, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(output, BarrierLayout.UnorderedAccess);

        SetCommon(effect.Parameters, lastGridOrigin, lastCellSize, lastFrameIndex);
        clipmap.SetSamplingParameters(effect.Parameters);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.InverseViewProjection, inverseViewProjection);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.OutputSize, new Int2(output.ViewWidth, output.ViewHeight));
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.DebugMode, (int)mode);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.MissColor, missColor);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.SurfelStates, surfelStates);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.SurfelMoments, surfelMoments);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.GridHeaders, gridHeaders);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.GridSurfels, gridSurfels);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.SurfelRadialDepth, radialDepth);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.IndirectDiffuseInput, fullIndirect);
        effect.Parameters.Set(SurfelGIDebugViewBaseKeys.Output, output);
        if (isMsaa)
        {
            effect.Parameters.Set(SurfelGIDebugViewMSKeys.DepthInput, depthTexture);
            effect.Parameters.Set(SurfelGIDebugViewMSKeys.NormalInput, normalTexture);
        }
        else
        {
            effect.Parameters.Set(SurfelGIDebugViewKeys.DepthInput, depthTexture);
            effect.Parameters.Set(SurfelGIDebugViewKeys.NormalInput, normalTexture);
        }
        effect.ThreadGroupCounts = new Int3((output.ViewWidth + 7) / 8, (output.ViewHeight + 7) / 8, 1);
        effect.Draw(context);
        commandList.ResourceBarrierTransition(output, BarrierLayout.ShaderResource);
        return true;
    }

    public void Dispose()
    {
        debugViewEffect?.Dispose();
        debugViewMSEffect?.Dispose();
        initEffect.Dispose();
        gridClearEffect.Dispose();
        updateEffect.Dispose();
        gridPrepareEffect.Dispose();
        gridScatterEffect.Dispose();
        spawnEffect.Dispose();
        spawnMSEffect.Dispose();
        prepareRaysEffect.Dispose();
        rayGenEffect.Dispose();
        rayBinPrefixEffect.Dispose();
        rayBinScatterEffect.Dispose();
        traceEffect.Dispose();
        integrateEffect.Dispose();
        shareEffect.Dispose();
        applyQuarterEffect.Dispose();
        applyQuarterMSEffect.Dispose();
        temporalEffect.Dispose();
        temporalMSEffect.Dispose();
        upsampleEffect.Dispose();
        upsampleMSEffect.Dispose();
        foreach (var denoise in denoiseEffects)
            denoise.Dispose();
        surfelStates.Dispose();
        surfelMoments.Dispose();
        surfelShared.Dispose();
        surfelFreeStack.Dispose();
        surfelAliveList.Dispose();
        surfelCounters.Dispose();
        surfelIndirectArgs.Dispose();
        gridHeaders.Dispose();
        gridCellCounts.Dispose();
        gridSurfels.Dispose();
        rayData.Dispose();
        binnedRays.Dispose();
        rayBinHeaders.Dispose();
        rayHits.Dispose();
        radialDepth.Dispose();
        rayGuiding.Dispose();
        foreach (var targets in screenTargets.Values)
            targets.Dispose();
        foreach (var history in viewHistories.Values)
            history.Dispose();
        screenTargets.Clear();
        viewHistories.Clear();
        viewSizes.Clear();
    }

    private void SetCommon(ParameterCollection parameters, Vector3 gridOrigin, float cellSize, int frameIndex)
    {
        parameters.Set(SurfelCommonKeys.SurfelGridOrigin, gridOrigin);
        parameters.Set(SurfelCommonKeys.SurfelGridCellSize, cellSize);
        parameters.Set(SurfelCommonKeys.SurfelCameraPosition, lastCameraPosition);
        parameters.Set(SurfelCommonKeys.MaxSurfels, (uint)MaxSurfels);
        parameters.Set(SurfelCommonKeys.MaxGridEntries, (uint)MaxGridEntries);
        parameters.Set(SurfelCommonKeys.SurfelFrameIndex, (uint)frameIndex);
    }

    // Standard Vulkan and D3D12 sample-0 subpixel offset relative to pixel center
    private static Vector2 DepthSampleOffset(MultisampleCount count) => count switch
    {
        MultisampleCount.X2 => new Vector2(0.25f, 0.25f),
        MultisampleCount.X4 => new Vector2(-0.125f, -0.375f),
        MultisampleCount.X8 => new Vector2(0.0625f, -0.1875f),
        _ => Vector2.Zero,
    };

    private static ComputeEffectShader NewCompute(RenderContext context, string name, int x, int y)
        => new(context) { ShaderSourceName = name, ThreadNumbers = new Int3(x, y, 1) };

    private static void ComputeBarrier(CommandList commandList)
        => commandList.GlobalBarrier(BarrierSync.ComputeShader, BarrierAccess.ShaderWrite,
                                     BarrierSync.ComputeShader, BarrierAccess.ShaderRead | BarrierAccess.ShaderWrite);

    private static void ComputeIndirectBarrier(CommandList commandList)
        => commandList.GlobalBarrier(BarrierSync.ComputeShader, BarrierAccess.ShaderWrite,
                                     BarrierSync.ComputeShader, BarrierAccess.ShaderRead | BarrierAccess.ShaderWrite | BarrierAccess.IndirectArgument);

    private sealed class ScreenTargets(Texture quarterNormal, Texture full) : IDisposable
    {
        public Texture QuarterNormal { get; } = quarterNormal;

        public Texture Full { get; } = full;

        public int LastUsedFrame;

        public void Dispose()
        {
            QuarterNormal.Dispose();
            Full.Dispose();
        }
    }

    // Accumulated light of a view: index 0 holds the previous frame, index 1 is written this frame
    private sealed class ViewHistory(GraphicsDevice device, int width, int height) : IDisposable
    {
        // Indirect diffuse and linear depth
        public readonly Texture[] Light = [New(device, width, height, PixelFormat.R16G16B16A16_Float), New(device, width, height, PixelFormat.R16G16B16A16_Float)];
        // World normal, frame count and drift
        public readonly Texture[] Surface = [New(device, width, height, PixelFormat.R8G8B8A8_UNorm), New(device, width, height, PixelFormat.R8G8B8A8_UNorm)];

        public bool IsValid;
        public int LastFrame;
        public Matrix View = Matrix.Identity;
        public Matrix ViewProjection = Matrix.Identity;

        public void Dispose()
        {
            foreach (var texture in Light)
                texture.Dispose();
            foreach (var texture in Surface)
                texture.Dispose();
        }

        private static Texture New(GraphicsDevice device, int width, int height, PixelFormat format)
            => Texture.New2D(device, width, height, format, TextureFlags.ShaderResource | TextureFlags.UnorderedAccess);
    }
}
