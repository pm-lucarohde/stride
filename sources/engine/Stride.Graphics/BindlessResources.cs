// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Threading;

namespace Stride.Graphics;

/// <summary>The tables of textures and buffers that shaders index with an integer, for <see cref="GraphicsDevice.BindlessResources"/>.</summary>
/// <remarks>An SDSL array without a size, such as <c>Texture2D Textures[]</c> or <c>ByteAddressBuffer Buffers[]</c>, reads the
/// entry at the index <see cref="Add(Texture)"/> or <see cref="Add(Buffer)"/> returned.</remarks>
public sealed partial class BindlessResources
{
    /// <summary>The most entries a table holds, whatever the GPU allows.</summary>
    internal const int MaxTableCapacity = 65536;

    private readonly Table textures, buffers;

    /// <summary>Throws when the backend can't describe the whole buffer in one table entry.</summary>
    partial void CheckBufferSize(Buffer buffer);
    private readonly Lock writeLock = new();
    private bool destroyed;

    internal BindlessResources(GraphicsDevice device)
    {
        GraphicsDevice = device;
        textures = new Table(device.Features.MaxBindlessSampledTextureCount);
        buffers = new Table(GetTableCapacity(device.Features.GpuBindless.MaxBufferCount));
        InitializeImpl();
    }

    /// <summary>The device the tables belong to.</summary>
    public GraphicsDevice GraphicsDevice { get; }

    /// <summary>The number of textures the texture table holds (descriptor set 1 in SDSL).</summary>
    public int TextureCapacity => textures.Capacity;

    /// <summary>The number of buffers the buffer table holds (descriptor set 2 in SDSL).</summary>
    public int BufferCapacity => buffers.Capacity;

    /// <summary>Adds a shader resource texture, which shaders read through the index returned while it is in the ShaderResource layout.</summary>
    /// <remarks>Remove it before disposing it. Throws <see cref="ArgumentException"/> for another kind of texture or another device,
    /// and <see cref="InvalidOperationException"/> when the table holds <see cref="TextureCapacity"/> textures already.</remarks>
    public int Add(Texture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        CheckDevice(texture);
        if (!texture.IsShaderResource || texture.Usage == GraphicsResourceUsage.Staging)
            throw new ArgumentException($"Texture '{texture.Name}' is not a shader resource: only textures created with TextureFlags.ShaderResource can be in the bindless table.", nameof(texture));

        lock (writeLock)
        {
            ObjectDisposedException.ThrowIf(destroyed, this);
            var index = textures.Allocate("texture");
            try
            {
                WriteTextureImpl(index, texture);
            }
            catch
            {
                textures.Unallocate(index);
                throw;
            }
            return index;
        }
    }

    /// <summary>Adds a structured, raw, vertex or index buffer, which shaders read through the index returned.</summary>
    /// <remarks>Remove it before disposing it. Throws <see cref="ArgumentException"/> for a Dynamic or Staging buffer or another device,
    /// and <see cref="InvalidOperationException"/> when the table holds <see cref="BufferCapacity"/> buffers already.</remarks>
    public int Add(Buffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        CheckDevice(buffer);
        // A Dynamic buffer gets a new native buffer each time it is mapped with discard
        if (buffer.Usage is GraphicsResourceUsage.Dynamic or GraphicsResourceUsage.Staging)
            throw new ArgumentException($"Buffer '{buffer.Name}' is {buffer.Usage}: the bindless table holds Default and Immutable buffers only.", nameof(buffer));
        if ((buffer.ViewFlags & (BufferFlags.StructuredBuffer | BufferFlags.RawBuffer | BufferFlags.VertexBuffer | BufferFlags.IndexBuffer)) == 0)
            throw new ArgumentException($"Buffer '{buffer.Name}' is not a structured, raw, vertex or index buffer: shaders read the bindless buffer table as ByteAddressBuffer or StructuredBuffer<T>.", nameof(buffer));
        if (buffer.SizeInBytes <= 0)
            throw new ArgumentException($"Buffer '{buffer.Name}' is empty and cannot be added to the bindless buffer table.", nameof(buffer));
        CheckBufferSize(buffer);

        lock (writeLock)
        {
            ObjectDisposedException.ThrowIf(destroyed, this);
            var index = buffers.Allocate("buffer");
            try
            {
                WriteBufferImpl(index, buffer);
            }
            catch
            {
                buffers.Unallocate(index);
                throw;
            }
            return index;
        }
    }

    /// <summary>Removes the texture at an index from the table; the index is reused once the GPU is done with the frames recorded until now.</summary>
    /// <exception cref="ArgumentOutOfRangeException">No texture is at this index.</exception>
    public void RemoveTexture(int index) => Remove(textures, index, nameof(index));

    /// <summary>Removes the buffer at an index from the table; the index is reused once the GPU is done with the frames recorded until now.</summary>
    /// <exception cref="ArgumentOutOfRangeException">No buffer is at this index.</exception>
    public void RemoveBuffer(int index) => Remove(buffers, index, nameof(index));

    /// <summary>The capacity of a table on a GPU that allows <paramref name="gpuLimit"/> entries.</summary>
    /// <remarks>A quarter of it, which leaves room for the other table and the effect's own resources.</remarks>
    internal static int GetTableCapacity(int gpuLimit) => Math.Min(MaxTableCapacity, gpuLimit / 4);

    /// <summary>Returns the removed indices whose frames the GPU has finished to their table.</summary>
    internal void ReleaseRemovedIndices(ulong completedFrameFence)
    {
        lock (writeLock)
        {
            if (destroyed)
                return;
            textures.Release(completedFrameFence);
            buffers.Release(completedFrameFence);
        }
    }

    /// <summary>Destroys the native tables, once the device waited for the GPU.</summary>
    internal void Destroy()
    {
        lock (writeLock)
        {
            if (destroyed)
                return;
            destroyed = true;
            DestroyImpl();
        }
    }

    private void Remove(Table table, int index, string paramName)
    {
        lock (writeLock)
        {
            if (destroyed)
                return;
            table.Free(index, GetNextFrameFenceImpl(), paramName);
        }
    }

    private void CheckDevice(GraphicsResource resource)
    {
        ObjectDisposedException.ThrowIf(resource.LifetimeState == GraphicsResourceLifetimeState.Destroyed, resource);
        if (resource.GraphicsDevice != GraphicsDevice)
            throw new ArgumentException($"'{resource.Name}' belongs to another graphics device.", nameof(resource));
    }

    private partial void InitializeImpl();

    private partial void WriteTextureImpl(int index, Texture texture);

    private partial void WriteBufferImpl(int index, Buffer buffer);

    private partial ulong GetNextFrameFenceImpl();

    private partial void DestroyImpl();

    // The indices of one table: never used ones from the end, freed ones once their frame is done
    private sealed class Table(int capacity)
    {
        private readonly Stack<int> free = new();
        private readonly Queue<(ulong FrameFence, int Index)> removed = new();
        private readonly HashSet<int> used = [];
        private int nextUnused;

        public int Capacity { get; } = capacity;

        public int Allocate(string kind)
        {
            int index;
            if (free.Count > 0)
                index = free.Pop();
            else if (nextUnused < Capacity)
                index = nextUnused++;
            else
                throw new InvalidOperationException($"The bindless {kind} table is full ({Capacity} entries): remove the entries that are no longer read.");
            used.Add(index);
            return index;
        }

        // Takes back an index no caller got, so no recorded frame can read it
        public void Unallocate(int index)
        {
            used.Remove(index);
            free.Push(index);
        }

        public void Free(int index, ulong frameFence, string paramName)
        {
            if (!used.Remove(index))
                throw new ArgumentOutOfRangeException(paramName, index, "No entry of the bindless table is at this index.");
            removed.Enqueue((frameFence, index));
        }

        public void Release(ulong completedFrameFence)
        {
            while (removed.Count > 0 && removed.Peek().FrameFence <= completedFrameFence)
                free.Push(removed.Dequeue().Index);
        }
    }
}
