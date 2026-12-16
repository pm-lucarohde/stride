// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks that each view finds only the ray tracing state its own renderer registered in the current frame.</summary>
public class RayTracingViewsTest
{
    [Fact]
    public void ViewsFindOnlyTheirOwnStateOfThisFrame()
    {
        var views = new RayTracingViews();
        var ownerA = new object();
        var ownerB = new object();
        var viewA = new RenderView();
        var viewB = new RenderView();
        var plainView = new RenderView();
        var eye = new RenderView { LightingView = viewA };
        views.Set(viewA, new RayTracingViews.State(ownerA, 5, null, null, null, null, null));
        views.Set(viewB, new RayTracingViews.State(ownerB, 5, null, null, null, null, null));

        Assert.True(views.TryGet(viewA, 5, out var state));
        Assert.Same(ownerA, state.Owner);
        Assert.True(views.TryGet(eye, 5, out state));
        Assert.Same(ownerA, state.Owner);
        Assert.False(views.TryGet(plainView, 5, out _));
        Assert.False(views.TryGet(viewA, 6, out state));
        Assert.Null(state.Owner);

        // Collecting frame 6 drops the views no renderer refreshed since frame 5
        views.Set(viewA, new RayTracingViews.State(ownerA, 6, null, null, null, null, null));
        views.RemoveBefore(6);
        Assert.True(views.TryGet(viewA, 6, out _));
        Assert.False(views.TryGet(viewB, 5, out _));

        // A renderer that draws a second view in the same frame keeps the first one
        views.RemoveBefore(6);
        views.Set(viewB, new RayTracingViews.State(ownerA, 6, null, null, null, null, null));
        Assert.True(views.TryGet(viewA, 6, out _));
        Assert.True(views.TryGet(viewB, 6, out _));

        views.Remove(ownerA);
        Assert.False(views.TryGet(viewA, 6, out _));
        Assert.False(views.TryGet(viewB, 6, out _));
    }
}
