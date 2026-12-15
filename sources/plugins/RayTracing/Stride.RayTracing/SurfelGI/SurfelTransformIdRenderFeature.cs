// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Stamps each mesh's persistent surfel transform index and validates bone prepass permutations.</summary>
public sealed class SurfelTransformIdRenderFeature : SubRenderFeature
{
    private static readonly PropertyKey<SurfelTransformTable> CurrentKey = new("SurfelGI.TransformTable", typeof(SurfelTransformTable));

    private StaticObjectPropertyKey<RenderEffect> renderEffectKey;
    private ConstantBufferOffsetReference transformIdOffset;

    internal static void SetCurrent(RenderContext context, SurfelTransformTable table) => context.Tags.Set(CurrentKey, table);

    /// <inheritdoc/>
    protected override void InitializeCore()
    {
        base.InitializeCore();
        var root = (RootEffectRenderFeature)RootRenderFeature;
        renderEffectKey = root.RenderEffectKey;
        transformIdOffset = root.CreateDrawCBufferOffsetSlot(SurfelPrepassOutputKeys.SurfelTransformId.Name);
    }

    /// <inheritdoc/>
    public override void PrepareEffectPermutations(RenderDrawContext context)
    {
        var table = context.RenderContext.Tags.Get(CurrentKey);
        if (table is null)
            return;

        var root = (RootEffectRenderFeature)RootRenderFeature;
        var renderEffects = root.RenderData.GetData(renderEffectKey);
        var slotCount = root.EffectPermutationSlotCount;
        foreach (var objectNodeReference in root.ObjectNodeReferences.Items.AsSpan(0, root.ObjectNodeReferences.Count))
        {
            if (root.GetObjectNode(objectNodeReference).RenderObject is not RenderMesh renderMesh)
                continue;
            var hasBones = table.HasBones(renderMesh);
            var staticNode = renderMesh.StaticObjectNode;
            for (int i = 0; i < slotCount; i++)
            {
                var renderEffect = renderEffects[staticNode * slotCount + i];
                if (renderEffect is null || !renderEffect.IsUsedDuringThisFrame(RenderSystem))
                    continue;
                if (renderEffect.EffectSelector.EffectName == "SurfelPrepassEffect")
                    renderEffect.EffectValidator.ValidateParameter(SurfelPrepassKeys.HasBoneTransforms, hasBones);
            }
        }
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
