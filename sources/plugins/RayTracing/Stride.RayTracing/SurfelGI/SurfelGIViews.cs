// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Generic;
using Stride.Core;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Maps each render view to the surfel GI state of the renderer that collected it this frame.</summary>
internal sealed class SurfelGIViews
{
    private static readonly PropertyKey<SurfelGIViews> Key = new("SurfelGI.Views", typeof(SurfelGIViews));

    private readonly Dictionary<RenderView, State> states = [];
    private readonly List<RenderView> removed = [];

    /// <summary>The surfel GI state one renderer gives a view.</summary>
    internal readonly record struct State(object Owner, int Frame, ProbeClipmap Clipmap, SurfelGIPipeline Surfels, SurfelTransformTable Transforms);

    /// <summary>Gets the views of <paramref name="context"/>, created on first use.</summary>
    public static SurfelGIViews Get(RenderContext context)
    {
        var views = context.Tags.Get(Key);
        if (views is null)
            context.Tags.Set(Key, views = new SurfelGIViews());
        return views;
    }

    /// <summary>Gets the views of <paramref name="context"/>, or <c>null</c> when no renderer registered one.</summary>
    public static SurfelGIViews Find(RenderContext context) => context.Tags.Get(Key);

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

    /// <summary>Removes the views of <paramref name="owner"/>, and those of every renderer older than <paramref name="oldestFrame"/>.</summary>
    public void Remove(object owner, int oldestFrame)
    {
        foreach (var (view, state) in states)
        {
            if (state.Owner == owner || state.Frame < oldestFrame)
                removed.Add(view);
        }
        foreach (var view in removed)
            states.Remove(view);
        removed.Clear();
    }
}
