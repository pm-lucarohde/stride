// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Stamps each mesh's persistent surfel transform index into its PerDraw constant buffer for the prepass.</summary>
public sealed class SurfelTransformIdRenderFeature : SubRenderFeature
{
    private static readonly PropertyKey<SurfelTransformTable> CurrentKey = new("SurfelGI.TransformTable", typeof(SurfelTransformTable));

    private ConstantBufferOffsetReference transformIdOffset;

    internal static void SetCurrent(RenderContext context, SurfelTransformTable table) => context.Tags.Set(CurrentKey, table);

    /// <inheritdoc/>
    protected override void InitializeCore()
    {
        base.InitializeCore();
        transformIdOffset = ((RootEffectRenderFeature)RootRenderFeature).CreateDrawCBufferOffsetSlot(SurfelPrepassOutputKeys.SurfelTransformId.Name);
    }

    /// <inheritdoc/>
    public override unsafe void Prepare(RenderDrawContext context)
    {
        var table = context.RenderContext.Tags.Get(CurrentKey);
        if (table is null)
            return;

        var renderNodes = ((RootEffectRenderFeature)RootRenderFeature).RenderNodes;
        foreach (ref var renderNode in renderNodes.Items.AsSpan(0, renderNodes.Count))
        {
            var perDrawLayout = renderNode.RenderEffect.Reflection?.PerDrawLayout;
            if (perDrawLayout is null)
                continue;
            var offset = perDrawLayout.GetConstantBufferOffset(transformIdOffset);
            if (offset == -1)
                continue;
            var renderMesh = renderNode.RenderObject as RenderMesh;
            *(uint*)((byte*)renderNode.Resources.ConstantBuffer.Data + offset) = table.GetTransformId(renderMesh);
        }
    }
}
