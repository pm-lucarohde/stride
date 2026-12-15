// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Assigns persistent 1-based transform indices to render meshes and uploads per-frame delta matrices.</summary>
internal sealed class SurfelTransformTable : IDisposable
{
    private const int FramesBeforeRelease = 120;
    private const int RowsPerTransform = 3;

    private readonly GraphicsDevice device;
    private readonly Dictionary<RenderMesh, Entry> entries = [];
    private readonly Stack<int> freeIds = new();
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

    /// <summary>Updates transform IDs and per-frame delta matrices for all enabled meshes in <paramref name="renderModels"/>.</summary>
    public void Update(IEnumerable<RenderModel> renderModels, int frame)
    {
        WriteIdentity(0);
        if (renderModels is not null)
        {
            foreach (var renderModel in renderModels)
            {
                if (renderModel.Meshes is null)
                    continue;
                foreach (var renderMesh in renderModel.Meshes)
                {
                    if (!renderMesh.Enabled)
                        continue;
                    UpdateMesh(renderMesh, frame);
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
            var entry = entries[mesh];
            WriteIdentity(entry.Id);
            freeIds.Push(entry.Id);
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

    private void UpdateMesh(RenderMesh renderMesh, int frame)
    {
        var world = renderMesh.World;
        if (!entries.TryGetValue(renderMesh, out var entry))
        {
            var id = freeIds.Count > 0 ? freeIds.Pop() : nextId++;
            EnsureCapacity(id + 1);
            entry = new Entry { Id = id, PreviousWorld = world, LastUsedFrame = frame };
            entries.Add(renderMesh, entry);
            WriteIdentity(id);
            return;
        }

        if (entry.LastUsedFrame == frame)
            return;

        // Row-vector delta: p_new = (p_old * invPrev) * world
        var delta = Matrix.Identity;
        if (MathF.Abs(entry.PreviousWorld.Determinant()) > 1e-12f)
        {
            Matrix.Invert(ref entry.PreviousWorld, out var invPrev);
            Matrix.Multiply(ref invPrev, ref world, out delta);
        }
        WriteDelta(entry.Id, in delta);
        entry.PreviousWorld = world;
        entry.LastUsedFrame = frame;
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
        public Matrix PreviousWorld;
        public int LastUsedFrame;
    }
}
