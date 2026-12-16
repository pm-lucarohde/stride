// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Core.Collections;
using Stride.Core.Mathematics;
using Stride.Rendering.Lights;
using Stride.Rendering.Shadows;
using Stride.Shaders;

namespace Stride.Rendering.RayTracing;

/// <summary>Lights the shadowed lights of the views that trace their shadows, ahead of the light renderers that use shadow maps.</summary>
/// <remarks>In other views every light goes on to the next renderer of its type.</remarks>
public abstract class RayTracedShadowLightRenderer : LightGroupRendererShadow
{
    private readonly List<int> tracedLights = [];
    private readonly List<int> otherLights = [];
    private List<RenderView> views = [];

    /// <summary>Gets a value indicating whether a light's shadow can be traced: directional, point and spot lights without a projected texture.</summary>
    public static bool CanTrace(IDirectLight light) => light is LightDirectional or LightPoint or LightSpot { ProjectiveTexture: null };

    /// <inheritdoc/>
    public override void SetViews(List<RenderView> views)
    {
        base.SetViews(views);
        this.views = views;
    }

    /// <inheritdoc/>
    public override void ProcessLights(ProcessLightsParameters parameters)
    {
        if (!TryGetState(parameters.Context.RenderContext, parameters.View, out _))
            return;

        tracedLights.Clear();
        otherLights.Clear();
        foreach (var index in parameters.LightIndices)
        {
            var traced = parameters.LightCollection[index].Type is IDirectLight { Shadow.Enabled: true } light && CanTrace(light);
            (traced ? tracedLights : otherLights).Add(index);
        }
        if (tracedLights.Count == 0)
            return;
        parameters.LightIndices.Clear();
        parameters.LightIndices.AddRange(otherLights);

        // As the last renderer of the chain without shadow maps, the base groups every traced light into one shader group
        var tracedParameters = parameters;
        tracedParameters.LightIndices = tracedLights;
        tracedParameters.ShadowMapRenderer = null;
        tracedParameters.RendererIndex = parameters.Renderers.Length - 1;
        base.ProcessLights(tracedParameters);
    }

    private static bool TryGetState(RenderContext context, RenderView view, out RayTracingViews.State state)
    {
        if (RayTracingViews.Find(context) is { } rayTracingViews && rayTracingViews.TryGet(view, context.RenderSystem.FrameCounter, out state)
            && state is { Shadows: not null, Scene.TopLevel: not null })
        {
            return true;
        }
        state = default;
        return false;
    }

    /// <summary>The scene and settings keys of one light group.</summary>
    private protected readonly struct TracingKeys(string compositionName)
    {
        public readonly RayTracingScene.SceneKeys Scene = RayTracingScene.CreateSceneKeys(compositionName);
        public readonly ValueParameterKey<float> MaxDistance = RayTracedShadowKeys.MaxDistance.ComposeWith(compositionName);
        public readonly ValueParameterKey<float> NormalOffset = RayTracedShadowKeys.NormalOffset.ComposeWith(compositionName);
    }

    // Views share the shader of the light groups: a view without traced lights still binds a scene, which its empty loop never reads
    private protected void ApplyTracingParameters(RenderDrawContext context, int viewIndex, ParameterCollection parameters, in TracingKeys keys)
    {
        var view = (uint)viewIndex < (uint)views.Count ? views[viewIndex] : null;
        var renderContext = context.RenderContext;
        if (!TryGetState(renderContext, view, out var state)
            && RayTracingViews.Find(renderContext)?.AnyTracedShadows(renderContext.RenderSystem.FrameCounter, out state) != true)
            return;
        state.Scene.SetParameters(parameters, in keys.Scene);
        parameters.Set(keys.MaxDistance, state.Shadows.MaxDistance);
        parameters.Set(keys.NormalOffset, state.Shadows.NormalOffset);
    }
}

/// <summary>Lights directional lights with ray-traced shadows in the views that trace them.</summary>
public class LightDirectionalRayTracedShadowRenderer : RayTracedShadowLightRenderer
{
    /// <inheritdoc/>
    public override Type[] LightTypes { get; } = [typeof(LightDirectional)];

    /// <inheritdoc/>
    public override LightShaderGroupDynamic CreateLightShaderGroup(RenderDrawContext context, ILightShadowMapShaderGroupData shadowShaderGroupData)
        => new DirectionalGroup(this, context.RenderContext);

    private sealed class DirectionalGroup(LightDirectionalRayTracedShadowRenderer renderer, RenderContext renderContext)
        : LightShaderGroupDynamic(renderContext, null)
    {
        private FastListStruct<DirectionalLightData> lightsData = new(8);
        private ValueParameterKey<int> countKey;
        private ValueParameterKey<DirectionalLightData> lightsKey;
        private TracingKeys tracingKeys;

        public override void UpdateLayout(string compositionName)
        {
            base.UpdateLayout(compositionName);
            countKey = DirectLightGroupPerViewKeys.LightCount.ComposeWith(compositionName);
            lightsKey = LightDirectionalGroupKeys.Lights.ComposeWith(compositionName);
            tracingKeys = new TracingKeys(compositionName);
        }

        protected override void UpdateLightCount()
        {
            base.UpdateLightCount();
            var mixin = new ShaderMixinSource();
            mixin.Mixins.Add(new ShaderClassSource("LightDirectionalGroup", LightCurrentCount));
            mixin.Mixins.Add(new ShaderClassSource("RayTracedShadow", false));
            ShaderSource = mixin;
        }

        public override void ApplyViewParameters(RenderDrawContext context, int viewIndex, ParameterCollection parameters)
        {
            currentLights.Clear();
            var lightRange = lightRanges[viewIndex];
            for (int i = lightRange.Start; i < lightRange.End; ++i)
                currentLights.Add(lights[i]);
            base.ApplyViewParameters(context, viewIndex, parameters);

            foreach (var lightEntry in currentLights)
                lightsData.Add(new DirectionalLightData { DirectionWS = lightEntry.Light.Direction, Color = lightEntry.Light.Color });
            parameters.Set(countKey, lightsData.Count);
            parameters.Set(lightsKey, lightsData.Count, ref lightsData.Items[0]);
            lightsData.Clear();
            renderer.ApplyTracingParameters(context, viewIndex, parameters, in tracingKeys);
        }
    }
}

/// <summary>Lights point lights with ray-traced shadows in the views that trace them.</summary>
public class LightPointRayTracedShadowRenderer : RayTracedShadowLightRenderer
{
    /// <inheritdoc/>
    public override Type[] LightTypes { get; } = [typeof(LightPoint)];

    /// <inheritdoc/>
    public override LightShaderGroupDynamic CreateLightShaderGroup(RenderDrawContext context, ILightShadowMapShaderGroupData shadowShaderGroupData)
        => new PointGroup(this, context.RenderContext);

    private sealed class PointGroup(LightPointRayTracedShadowRenderer renderer, RenderContext renderContext)
        : LightShaderGroupDynamic(renderContext, null)
    {
        private readonly object applyLock = new();
        private FastListStruct<PointLightData> lightsData = new(8);
        private ValueParameterKey<int> countKey;
        private ValueParameterKey<PointLightData> lightsKey;
        private TracingKeys tracingKeys;

        public override void UpdateLayout(string compositionName)
        {
            base.UpdateLayout(compositionName);
            countKey = DirectLightGroupPerDrawKeys.LightCount.ComposeWith(compositionName);
            lightsKey = LightPointGroupKeys.Lights.ComposeWith(compositionName);
            tracingKeys = new TracingKeys(compositionName);
        }

        protected override void UpdateLightCount()
        {
            base.UpdateLightCount();
            var mixin = new ShaderMixinSource();
            mixin.Mixins.Add(new ShaderClassSource("LightPointGroup", LightCurrentCount));
            mixin.Mixins.Add(new ShaderClassSource("RayTracedShadow", true));
            ShaderSource = mixin;
        }

        // More lights than the shader takes are accepted: each draw keeps the ones that reach it
        public override int AddView(int viewIndex, RenderView renderView, int lightCount)
        {
            base.AddView(viewIndex, renderView, lightCount);
            return lightCount;
        }

        public override void ApplyViewParameters(RenderDrawContext context, int viewIndex, ParameterCollection parameters)
        {
            base.ApplyViewParameters(context, viewIndex, parameters);
            renderer.ApplyTracingParameters(context, viewIndex, parameters, in tracingKeys);
        }

        public override void ApplyDrawParameters(RenderDrawContext context, int viewIndex, ParameterCollection parameters, ref BoundingBoxExt boundingBox)
        {
            lock (applyLock)
            {
                currentLights.Clear();
                var lightRange = lightRanges[viewIndex];
                for (int i = lightRange.Start; i < lightRange.End; ++i)
                    currentLights.Add(lights[i]);
                base.ApplyDrawParameters(context, viewIndex, parameters, ref boundingBox);

                var box = (BoundingBox)boundingBox;
                foreach (var lightEntry in currentLights)
                {
                    var light = lightEntry.Light;
                    if (!light.BoundingBox.Intersects(ref box))
                        continue;
                    // The same range as the shadow-map point light renderer gives its lights
                    var range = Math.Max(0.001f, ((LightPoint)light.Type).Radius);
                    lightsData.Add(new PointLightData { PositionWS = light.Position, InvSquareRadius = 1.0f / (range * range), Color = light.Color });
                    if (lightsData.Count >= LightCurrentCount)
                        break;
                }
                parameters.Set(countKey, lightsData.Count);
                parameters.Set(lightsKey, lightsData.Count, ref lightsData.Items[0]);
                lightsData.Clear();
            }
        }
    }
}

/// <summary>Lights spot lights without a projected texture with ray-traced shadows in the views that trace them.</summary>
public class LightSpotRayTracedShadowRenderer : RayTracedShadowLightRenderer
{
    /// <inheritdoc/>
    public override Type[] LightTypes { get; } = [typeof(LightSpot)];

    /// <inheritdoc/>
    public override LightShaderGroupDynamic CreateLightShaderGroup(RenderDrawContext context, ILightShadowMapShaderGroupData shadowShaderGroupData)
        => new SpotGroup(this, context.RenderContext);

    private sealed class SpotGroup(LightSpotRayTracedShadowRenderer renderer, RenderContext renderContext)
        : LightShaderGroupDynamic(renderContext, null)
    {
        private readonly object applyLock = new();
        private FastListStruct<SpotLightData> lightsData = new(8);
        private ValueParameterKey<int> countKey;
        private ValueParameterKey<SpotLightData> lightsKey;
        private TracingKeys tracingKeys;

        public override void UpdateLayout(string compositionName)
        {
            base.UpdateLayout(compositionName);
            countKey = DirectLightGroupPerDrawKeys.LightCount.ComposeWith(compositionName);
            lightsKey = LightSpotGroupKeys.Lights.ComposeWith(compositionName);
            tracingKeys = new TracingKeys(compositionName);
        }

        protected override void UpdateLightCount()
        {
            base.UpdateLightCount();
            var mixin = new ShaderMixinSource();
            mixin.Mixins.Add(new ShaderClassSource("LightSpotGroupRayTraced", LightCurrentCount));
            mixin.Mixins.Add(new ShaderClassSource("RayTracedShadow", true));
            ShaderSource = mixin;
        }

        // More lights than the shader takes are accepted: each draw keeps the ones that reach it
        public override int AddView(int viewIndex, RenderView renderView, int lightCount)
        {
            base.AddView(viewIndex, renderView, lightCount);
            return lightCount;
        }

        public override void ApplyViewParameters(RenderDrawContext context, int viewIndex, ParameterCollection parameters)
        {
            base.ApplyViewParameters(context, viewIndex, parameters);
            renderer.ApplyTracingParameters(context, viewIndex, parameters, in tracingKeys);
        }

        public override void ApplyDrawParameters(RenderDrawContext context, int viewIndex, ParameterCollection parameters, ref BoundingBoxExt boundingBox)
        {
            lock (applyLock)
            {
                currentLights.Clear();
                var lightRange = lightRanges[viewIndex];
                for (int i = lightRange.Start; i < lightRange.End; ++i)
                    currentLights.Add(lights[i]);
                base.ApplyDrawParameters(context, viewIndex, parameters, ref boundingBox);

                var box = (BoundingBox)boundingBox;
                foreach (var lightEntry in currentLights)
                {
                    var light = lightEntry.Light;
                    if (!light.BoundingBox.Intersects(ref box))
                        continue;
                    lightsData.Add(new SpotLightData
                    {
                        PositionWS = light.Position,
                        DirectionWS = light.Direction,
                        AngleOffsetAndInvSquareRadius = SpotConstants((LightSpot)light.Type),
                        Color = light.Color,
                    });
                    if (lightsData.Count >= LightCurrentCount)
                        break;
                }
                parameters.Set(countKey, lightsData.Count);
                parameters.Set(lightsKey, lightsData.Count, ref lightsData.Items[0]);
                lightsData.Clear();
            }
        }

        // The cone and range constants the shadow-map spot light renderer gives its lights
        private static Vector3 SpotConstants(LightSpot spot)
        {
            var range = MathF.Max(0.001f, spot.Range);
            var cosInner = MathF.Cos(MathUtil.DegreesToRadians(MathF.Min(spot.AngleInner, spot.AngleOuter) / 2));
            var cosOuter = MathF.Cos(MathUtil.DegreesToRadians(MathF.Max(spot.AngleInner, spot.AngleOuter) / 2));
            var scale = 1.0f / MathF.Max(0.001f, cosInner - cosOuter);
            return new Vector3(scale, -cosOuter * scale, 1.0f / (range * range));
        }
    }
}
