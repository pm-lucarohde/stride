// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.Lights;
using Stride.Shaders;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Adds <see cref="LightSurfelGI"/> lights to forward lighting, in frames where a renderer updates the probe clipmap.</summary>
public class LightSurfelGIRenderer : LightGroupRendererBase
{
    private readonly Dictionary<RenderLight, LightSurfelGIShaderGroup> groups = [];
    private readonly List<RenderLight> unusedLights = [];
    private List<RenderView> views = [];
    private GraphicsDevice fallbackDevice;
    private Texture fallbackTexture;
    private Buffer fallbackProbeStates;

    public LightSurfelGIRenderer()
    {
        IsEnvironmentLight = true;
    }

    public override Type[] LightTypes { get; } = [typeof(LightSurfelGI)];

    public override void Unload()
    {
        fallbackTexture?.Dispose();
        fallbackTexture = null;
        fallbackProbeStates?.Dispose();
        fallbackProbeStates = null;
        fallbackDevice = null;
        base.Unload();
    }

    private void EnsureFallbackResources(GraphicsDevice device)
    {
        if (ReferenceEquals(fallbackDevice, device) && fallbackTexture is not null && fallbackProbeStates is not null)
            return;
        fallbackTexture?.Dispose();
        fallbackProbeStates?.Dispose();
        fallbackDevice = device;
        fallbackTexture = Texture.New2D(device, 1, 1, PixelFormat.R16G16B16A16_Float, [Half4.Zero], TextureFlags.ShaderResource);
        fallbackProbeStates = Buffer.Structured.New(device, [Int4.Zero]);
    }

    public override void Reset()
    {
        base.Reset();
        // A light that no view lit last frame is gone or disabled
        foreach (var (light, group) in groups)
        {
            if (group.ViewIndices.Count == 0)
                unusedLights.Add(light);
            group.Reset();
        }
        foreach (var light in unusedLights)
            groups.Remove(light);
        unusedLights.Clear();
    }

    public override void SetViews(List<RenderView> views)
    {
        base.SetViews(views);
        this.views = views;
    }

    public override void ProcessLights(ProcessLightsParameters parameters)
    {
        var renderContext = parameters.Context.RenderContext;
        if (RayTracingViews.Find(renderContext) is { } surfelViews
            && surfelViews.TryGet(parameters.View, renderContext.RenderSystem.FrameCounter, out var state) && state.Clipmap is not null)
        {
            foreach (var index in parameters.LightIndices)
            {
                var light = parameters.LightCollection[index];
                if (!groups.TryGetValue(light, out var group))
                    groups.Add(light, group = new LightSurfelGIShaderGroup(this, light));
                group.ViewIndices.Add(parameters.ViewIndex);
            }
        }
        parameters.LightIndices.Clear();
    }

    public override void UpdateShaderPermutationEntry(ForwardLightingRenderFeature.LightShaderPermutationEntry shaderEntry)
    {
        foreach (var group in groups.Values)
        {
            if (group.ViewIndices.Count > 0)
                shaderEntry.EnvironmentLights.Add(group);
        }
    }

    private sealed class LightSurfelGIShaderGroup(LightSurfelGIRenderer renderer, RenderLight light) : LightShaderGroup(new ShaderClassSource("LightSurfelGIShader"))
    {
        private ProbeClipmap.SamplingKeys probeKeys;
        private ValueParameterKey<float> intensityKey;
        private ValueParameterKey<int> useSurfelIndirectKey;
        private ObjectParameterKey<Graphics.Texture> surfelIndirectKey;
        private ObjectParameterKey<Graphics.Texture> surfelNormalsKey;

        public HashSet<int> ViewIndices { get; } = [];

        public override void Reset()
        {
            base.Reset();
            ViewIndices.Clear();
        }

        public override void UpdateLayout(string compositionName)
        {
            base.UpdateLayout(compositionName);
            probeKeys = ProbeClipmap.CreateSamplingKeys(compositionName);
            intensityKey = LightSurfelGIShaderKeys.Intensity.ComposeWith(compositionName);
            useSurfelIndirectKey = LightSurfelGIShaderKeys.UseSurfelIndirect.ComposeWith(compositionName);
            surfelIndirectKey = SurfelIndirectUpsampleKeys.SurfelIndirectTexture.ComposeWith(compositionName);
            surfelNormalsKey = SurfelIndirectUpsampleKeys.SurfelIndirectNormals.ComposeWith(compositionName);
        }

        public override void ApplyViewParameters(RenderDrawContext context, int viewIndex, ParameterCollection parameters)
        {
            base.ApplyViewParameters(context, viewIndex, parameters);
            var renderContext = context.RenderContext;
            var view = (uint)viewIndex < (uint)renderer.views.Count ? renderer.views[viewIndex] : null;
            RayTracingViews.State state = default;
            RayTracingViews.Find(renderContext)?.TryGet(view, renderContext.RenderSystem.FrameCounter, out state);
            renderer.EnsureFallbackResources(context.GraphicsDevice);
            var clipmap = state.Clipmap;
            parameters.Set(intensityKey, clipmap is not null && ViewIndices.Contains(viewIndex) ? light.Intensity : 0);
            if (clipmap is not null)
                clipmap.SetSamplingParameters(parameters, in probeKeys);
            else
                ProbeClipmap.SetFallbackSamplingParameters(parameters, in probeKeys, renderer.fallbackTexture, renderer.fallbackProbeStates, context.GraphicsDevice.SamplerStates.LinearClamp);
            var indirect = state.Surfels?.IndirectDiffuse(view);
            parameters.Set(useSurfelIndirectKey, indirect is not null ? 1 : 0);
            parameters.Set(surfelIndirectKey, indirect ?? renderer.fallbackTexture);
            parameters.Set(surfelNormalsKey, state.Surfels?.IndirectNormals(view) ?? renderer.fallbackTexture);
        }
    }
}
