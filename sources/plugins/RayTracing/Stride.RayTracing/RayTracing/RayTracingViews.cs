// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Generic;
using Stride.Core;

using Stride.Rendering.RayTracing.SurfelGI;

namespace Stride.Rendering.RayTracing;

/// <summary>Maps each render view to the ray tracing state of the renderer that collected it this frame.</summary>
internal sealed class RayTracingViews
{
    private static readonly PropertyKey<RayTracingViews> Key = new("RayTracing.Views", typeof(RayTracingViews));

    private readonly Dictionary<RenderView, State> states = [];
    private readonly List<RenderView> removed = [];

    /// <summary>The ray tracing state one renderer gives a view; <see cref="Shadows"/> is null when its lights keep shadow maps.</summary>
    internal readonly record struct State(object Owner, int Frame, RayTracingScene Scene, RayTracedShadowSettings Shadows,
                                          ProbeClipmap Clipmap, SurfelGIPipeline Surfels, SurfelTransformTable Transforms);

    /// <summary>Gets the views of <paramref name="context"/>, created on first use.</summary>
    public static RayTracingViews Get(RenderContext context)
    {
        var views = context.Tags.Get(Key);
        if (views is null)
            context.Tags.Set(Key, views = new RayTracingViews());
        return views;
    }

    /// <summary>Gets the views of <paramref name="context"/>, or <c>null</c> when no renderer registered one.</summary>
    public static RayTracingViews Find(RenderContext context) => context.Tags.Get(Key);

    public void Set(RenderView view, in State state) => states[view] = state;

    /// <summary>Gets the state registered this frame for <paramref name="view"/> or the view it takes its lighting from.</summary>
    public bool TryGet(RenderView view, int frame, out State state)
    {
        if (view is not null && (states.TryGetValue(view, out state) || (view.LightingView is { } lightingView && states.TryGetValue(lightingView, out state)))
            && state.Frame == frame)
        {
            return true;
        }
        state = default;
        return false;
    }

    /// <summary>Gets the state of any view registered this frame that traces its shadows.</summary>
    public bool AnyTracedShadows(int frame, out State state)
    {
        foreach (var candidate in states.Values)
        {
            if (candidate is { Shadows: not null, Scene.TopLevel: not null } && candidate.Frame == frame)
            {
                state = candidate;
                return true;
            }
        }
        state = default;
        return false;
    }

    /// <summary>Gets the transform table of any renderer registered this frame.</summary>
    public SurfelTransformTable AnyTransforms(int frame)
    {
        foreach (var state in states.Values)
        {
            if (state.Frame == frame && state.Transforms is not null)
                return state.Transforms;
        }
        return null;
    }

    /// <summary>Removes the views that no renderer registered since <paramref name="frame"/>.</summary>
    /// <remarks>Views registered in <paramref name="frame"/> stay, so one renderer can draw several views per frame.</remarks>
    public void RemoveBefore(int frame)
    {
        foreach (var (view, state) in states)
        {
            if (state.Frame < frame)
                removed.Add(view);
        }
        RemoveCollected();
    }

    /// <summary>Removes all views of <paramref name="owner"/>.</summary>
    public void Remove(object owner)
    {
        foreach (var (view, state) in states)
        {
            if (state.Owner == owner)
                removed.Add(view);
        }
        RemoveCollected();
    }

    private void RemoveCollected()
    {
        foreach (var view in removed)
            states.Remove(view);
        removed.Clear();
    }
}
