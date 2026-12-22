// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Graphics;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Stamps each mesh's persistent surfel transform index and sets the effect permutations of the prepass.</summary>
public sealed class SurfelTransformIdRenderFeature : SubRenderFeature
{
    private StaticObjectPropertyKey<RenderEffect> renderEffectKey;
    private ConstantBufferOffsetReference transformIdOffset;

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
        // Every renderer tracks all models of the scene, so any table knows which meshes have bones
        var views = RayTracingViews.Find(context.RenderContext);
        var table = views?.AnyTransforms(RenderSystem.FrameCounter);
        // Traced shadows change the compiler of the opaque pass on Direct3D 12, and the prepass has to give the same depths
        var useDxc = GraphicsDevice.Platform == GraphicsPlatform.Direct3D12 && views is not null && views.AnyTracedShadows(RenderSystem.FrameCounter, out _);
        if (table is null && !useDxc)
            return;

        var root = (RootEffectRenderFeature)RootRenderFeature;
        var renderEffects = root.RenderData.GetData(renderEffectKey);
        var slotCount = root.EffectPermutationSlotCount;
        foreach (var objectNodeReference in root.ObjectNodeReferences.Items.AsSpan(0, root.ObjectNodeReferences.Count))
        {
            if (root.GetObjectNode(objectNodeReference).RenderObject is not RenderMesh renderMesh)
                continue;
            var hasBones = table is not null && table.HasBones(renderMesh);
            var staticNode = renderMesh.StaticObjectNode;
            for (int i = 0; i < slotCount; i++)
            {
                var renderEffect = renderEffects[staticNode * slotCount + i];
                if (renderEffect is null || !renderEffect.IsUsedDuringThisFrame(RenderSystem))
                    continue;
                if (useDxc)
                    renderEffect.EffectValidator.ValidateParameter(StrideEffectBaseKeys.UseDxc, true);
                if (renderEffect.EffectSelector.EffectName == "SurfelPrepassEffect")
                    renderEffect.EffectValidator.ValidateParameter(SurfelPrepassKeys.HasBoneTransforms, hasBones);
            }
        }
    }

    /// <inheritdoc/>
    public override unsafe void Prepare(RenderDrawContext context)
    {
        var views = RayTracingViews.Find(context.RenderContext);
        if (views is null)
            return;

        var frame = RenderSystem.FrameCounter;
        var renderNodes = ((RootEffectRenderFeature)RootRenderFeature).RenderNodes;
        foreach (ref var renderNode in renderNodes.Items.AsSpan(0, renderNodes.Count))
        {
            var perDrawLayout = renderNode.RenderEffect.Reflection?.PerDrawLayout;
            if (perDrawLayout is null)
                continue;
            var offset = perDrawLayout.GetConstantBufferOffset(transformIdOffset);
            if (offset == -1)
                continue;
            var table = views.TryGet(renderNode.RenderView, frame, out var state) ? state.Transforms : null;
            var transformId = table?.GetTransformId(renderNode.RenderObject as RenderMesh) ?? 0u;
            *(uint*)((byte*)renderNode.Resources.ConstantBuffer.Data + offset) = transformId;
        }
    }
}
