// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Assigns persistent 1-based transform indices (plus per-bone slots for skinned meshes) and uploads delta matrices.</summary>
internal sealed class SurfelTransformTable : IDisposable
{
    private const int FramesBeforeRelease = 120;
    private const int RowsPerTransform = 3;

    private readonly GraphicsDevice device;
    private readonly Dictionary<RenderMesh, Entry> entries = [];
    private readonly Stack<int> freeIds = new();
    private readonly List<(int Start, int Count)> freeBlocks = [];
    private readonly List<RenderMesh> expired = [];
    // Index 0 is reserved for background; each transform occupies 3 float4 rows (transposed 3x4 delta)
    private Vector4[] deltaRows = new Vector4[64 * RowsPerTransform];
    private int nextId = 1;
    private Buffer gpuBuffer;

    public SurfelTransformTable(GraphicsDevice device)
    {
        this.device = device;
        WriteIdentity(0);
    }

    /// <summary>Gets the GPU buffer of per-transform 3x4 delta matrices (3 float4 rows per transform ID).</summary>
    public Buffer Buffer => gpuBuffer;

    /// <summary>Gets the number of allocated transform slots (including index 0).</summary>
    public int Count => nextId;

    /// <summary>Gets the persistent 1-based transform ID of <paramref name="renderMesh"/>, or 0 if not tracked.</summary>
    public uint GetTransformId(RenderMesh renderMesh)
        => renderMesh is not null && entries.TryGetValue(renderMesh, out var entry) ? (uint)entry.Id : 0u;

    /// <summary>Gets whether <paramref name="renderMesh"/> has per-bone transform slots allocated after its base ID.</summary>
    public bool HasBones(RenderMesh renderMesh)
        => renderMesh is not null && entries.TryGetValue(renderMesh, out var entry) && entry.Count > 1;

    /// <summary>Updates transform IDs and per-frame delta matrices for all enabled meshes (including skeleton bones).</summary>
    public void Update(IReadOnlyDictionary<ModelComponent, RenderModel> renderModels, int frame)
    {
        WriteIdentity(0);
        if (renderModels is not null)
        {
            foreach (var (component, renderModel) in renderModels)
            {
                if (renderModel.Meshes is null || renderModel.Materials is null)
                    continue;
                var sourceMeshes = component?.Model?.Meshes;
                var nodes = component?.Skeleton?.NodeTransformations;
                for (int sourceIndex = 0; sourceIndex < renderModel.Materials.Length; sourceIndex++)
                {
                    var materialInfo = renderModel.Materials[sourceIndex];
                    var bones = sourceMeshes is not null && sourceIndex < sourceMeshes.Count && nodes is not null
                        ? sourceMeshes[sourceIndex].Skinning?.Bones
                        : null;
                    for (int pass = 0; pass < materialInfo.MeshCount; pass++)
                    {
                        var renderMesh = renderModel.Meshes[materialInfo.MeshStartIndex + pass];
                        if (!renderMesh.Enabled)
                            continue;
                        UpdateMesh(renderMesh, bones, nodes, frame);
                    }
                }
            }
        }

        foreach (var (mesh, entry) in entries)
        {
            if (frame - entry.LastUsedFrame > FramesBeforeRelease)
                expired.Add(mesh);
        }
        foreach (var mesh in expired)
        {
            ReleaseEntry(entries[mesh]);
            entries.Remove(mesh);
        }
        expired.Clear();
    }

    /// <summary>Uploads the delta matrices computed during <see cref="Update"/> to <see cref="Buffer"/>.</summary>
    public void Upload(CommandList commandList)
    {
        var rowCount = Math.Max(nextId, 2) * RowsPerTransform;
        if (gpuBuffer is null || gpuBuffer.ElementCount < rowCount)
        {
            gpuBuffer?.Dispose();
            var capacity = Math.Max(rowCount, deltaRows.Length);
            gpuBuffer = Buffer.Structured.New<Vector4>(device, capacity);
        }
        gpuBuffer.SetData(commandList, (ReadOnlySpan<Vector4>)deltaRows.AsSpan(0, rowCount));
    }

    public void Dispose()
    {
        gpuBuffer?.Dispose();
        gpuBuffer = null;
    }

    private void UpdateMesh(RenderMesh renderMesh, MeshBoneDefinition[] bones, ModelNodeTransformation[] nodes, int frame)
    {
        var world = renderMesh.World;
        var boneCount = bones is { Length: > 0 } && nodes is not null ? bones.Length : 0;
        var requiredSlots = 1 + boneCount;

        if (entries.TryGetValue(renderMesh, out var entry) && entry.Count != requiredSlots)
        {
            ReleaseEntry(entry);
            entries.Remove(renderMesh);
            entry = null;
        }

        if (entry is null)
        {
            var id = AllocateSlots(requiredSlots);
            EnsureCapacity(id + requiredSlots);
            entry = new Entry
            {
                Id = id,
                Count = requiredSlots,
                PreviousWorld = world,
                PreviousBones = boneCount > 0 ? new Matrix[boneCount] : null,
                LastUsedFrame = frame,
            };
            entries.Add(renderMesh, entry);
            WriteIdentity(id);
            for (int b = 0; b < boneCount; b++)
            {
                entry.PreviousBones[b] = BoneWorld(bones[b], nodes, in world);
                WriteIdentity(id + 1 + b);
            }
            return;
        }

        if (entry.LastUsedFrame == frame)
            return;

        WriteTransformDelta(entry.Id, ref entry.PreviousWorld, in world);
        for (int b = 0; b < boneCount; b++)
        {
            var boneWorld = BoneWorld(bones[b], nodes, in world);
            WriteTransformDelta(entry.Id + 1 + b, ref entry.PreviousBones[b], in boneWorld);
        }
        entry.LastUsedFrame = frame;
    }

    private int AllocateSlots(int count)
    {
        if (count == 1 && freeIds.Count > 0)
            return freeIds.Pop();
        if (count > 1)
        {
            for (int i = freeBlocks.Count - 1; i >= 0; i--)
            {
                if (freeBlocks[i].Count == count)
                {
                    var start = freeBlocks[i].Start;
                    freeBlocks.RemoveAt(i);
                    return start;
                }
            }
        }
        var allocated = nextId;
        nextId += count;
        return allocated;
    }

    private void ReleaseEntry(Entry entry)
    {
        for (int i = 0; i < entry.Count; i++)
            WriteIdentity(entry.Id + i);
        if (entry.Count == 1)
            freeIds.Push(entry.Id);
        else
            freeBlocks.Add((entry.Id, entry.Count));
    }

    private static Matrix BoneWorld(in MeshBoneDefinition bone, ModelNodeTransformation[] nodes, in Matrix fallbackWorld)
        => (uint)bone.NodeIndex < (uint)nodes.Length ? nodes[bone.NodeIndex].WorldMatrix : fallbackWorld;

    private void WriteTransformDelta(int id, ref Matrix previous, in Matrix current)
    {
        // Row-vector delta: p_new = (p_old * invPrev) * current
        var delta = Matrix.Identity;
        if (MathF.Abs(previous.Determinant()) > 1e-12f)
        {
            Matrix.Invert(ref previous, out var invPrev);
            var cur = current;
            Matrix.Multiply(ref invPrev, ref cur, out delta);
        }
        WriteDelta(id, in delta);
        previous = current;
    }

    private void EnsureCapacity(int count)
    {
        var needed = count * RowsPerTransform;
        if (needed <= deltaRows.Length)
            return;
        Array.Resize(ref deltaRows, Math.Max(needed, deltaRows.Length * 2));
    }

    private void WriteIdentity(int id) => WriteDelta(id, in Matrix.Identity);

    private void WriteDelta(int id, in Matrix m)
    {
        var offset = id * RowsPerTransform;
        deltaRows[offset] = new Vector4(m.M11, m.M21, m.M31, m.M41);
        deltaRows[offset + 1] = new Vector4(m.M12, m.M22, m.M32, m.M42);
        deltaRows[offset + 2] = new Vector4(m.M13, m.M23, m.M33, m.M43);
    }

    private sealed class Entry
    {
        public int Id;
        public int Count;
        public Matrix PreviousWorld;
        public Matrix[] PreviousBones;
        public int LastUsedFrame;
    }
}
