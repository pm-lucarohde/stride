// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Rendering.Lights;
using Stride.Shaders;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Adds <see cref="LightSurfelGI"/> lights to forward lighting, in frames where a renderer updates the probe clipmap.</summary>
public class LightSurfelGIRenderer : LightGroupRendererBase
{
    private readonly Dictionary<RenderLight, LightSurfelGIShaderGroup> groups = [];
    private readonly List<RenderLight> unusedLights = [];

    public LightSurfelGIRenderer()
    {
        IsEnvironmentLight = true;
    }

    public override Type[] LightTypes { get; } = [typeof(LightSurfelGI)];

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

    public override void ProcessLights(ProcessLightsParameters parameters)
    {
        if (ProbeClipmap.GetCurrent(parameters.Context.RenderContext) is not null)
        {
            foreach (var index in parameters.LightIndices)
            {
                var light = parameters.LightCollection[index];
                if (!groups.TryGetValue(light, out var group))
                    groups.Add(light, group = new LightSurfelGIShaderGroup(light));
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

    private sealed class LightSurfelGIShaderGroup(RenderLight light) : LightShaderGroup(new ShaderClassSource("LightSurfelGIShader"))
    {
        private ProbeClipmap.SamplingKeys probeKeys;
        private ValueParameterKey<float> intensityKey;
        private ValueParameterKey<int> useSurfelIndirectKey;
        private ObjectParameterKey<Graphics.Texture> surfelIndirectKey;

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
            surfelIndirectKey = LightSurfelGIShaderKeys.SurfelIndirectTexture.ComposeWith(compositionName);
        }

        public override void ApplyViewParameters(RenderDrawContext context, int viewIndex, ParameterCollection parameters)
        {
            base.ApplyViewParameters(context, viewIndex, parameters);
            var clipmap = ProbeClipmap.GetCurrent(context.RenderContext);
            var surfelGI = SurfelGIPipeline.GetCurrent(context.RenderContext);
            parameters.Set(intensityKey, clipmap is not null && ViewIndices.Contains(viewIndex) ? light.Intensity : 0);
            clipmap?.SetSamplingParameters(parameters, in probeKeys);
            var indirect = surfelGI?.IndirectDiffuse;
            parameters.Set(useSurfelIndirectKey, indirect is not null ? 1 : 0);
            if (indirect is not null)
                parameters.Set(surfelIndirectKey, indirect);
        }
    }
}
