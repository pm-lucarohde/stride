// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Threading;
using Silk.NET.Direct3D12;

namespace Stride.Graphics;

public sealed unsafe partial class BindlessResources
{
    /// <summary>Register spaces matching Vulkan descriptor sets 1 (textures) and 2 (buffers).</summary>
    internal const uint TextureRegisterSpace = 1, BufferRegisterSpace = 2;
    // A shader declares one table with several resource types: HLSL needs a register space for each, all over the same
    // descriptors. The effect compiler numbers them the same way (SpirvTranslator.BindlessSpaceStride).
    internal const uint RegisterSpaceStride = 10, MaxTypesPerTable = 8;

    /// <summary>Gets whether a register space belongs to one of the two bindless tables.</summary>
    internal static bool IsBindlessSpace(uint space)
        => space < MaxTypesPerTable * RegisterSpaceStride && (space % RegisterSpaceStride) is TextureRegisterSpace or BufferRegisterSpace;

    private CpuDescriptorHandle textureCpuStart;
    private CpuDescriptorHandle bufferCpuStart;

    internal GpuDescriptorHandle TextureGpuHandle { get; private set; }

    internal GpuDescriptorHandle BufferGpuHandle { get; private set; }

    private partial void InitializeImpl()
    {
        GraphicsDevice.EnsureSharedSrvHeap();

        textureCpuStart = GraphicsDevice.BindlessTextureCpuStart;
        bufferCpuStart = GraphicsDevice.BindlessBufferCpuStart;
        TextureGpuHandle = GraphicsDevice.BindlessTextureGpuStart;
        BufferGpuHandle = GraphicsDevice.BindlessBufferGpuStart;
    }

    private partial void WriteTextureImpl(int index, Texture texture)
    {
        var dest = new CpuDescriptorHandle(textureCpuStart.Ptr + (nuint)(index * GraphicsDevice.SrvHandleIncrementSize));
        GraphicsDevice.NativeDevice.CopyDescriptorsSimple(1, dest, texture.NativeShaderResourceView, DescriptorHeapType.CbvSrvUav);
    }

    partial void CheckBufferSize(Buffer buffer)
    {
        if (buffer.NativeShaderResourceView.Ptr == 0)
            throw new ArgumentException($"Buffer '{buffer.Name}' has no shader resource view: create it with {nameof(BufferFlags.ShaderResource)}.", nameof(buffer));
    }

    private partial void WriteBufferImpl(int index, Buffer buffer)
    {
        var dest = new CpuDescriptorHandle(bufferCpuStart.Ptr + (nuint)(index * GraphicsDevice.SrvHandleIncrementSize));
        GraphicsDevice.NativeDevice.CopyDescriptorsSimple(1, dest, buffer.NativeShaderResourceView, DescriptorHeapType.CbvSrvUav);
    }

    private partial ulong GetNextFrameFenceImpl() => Volatile.Read(ref GraphicsDevice.FrameFence.NextFenceValue);

    private partial void DestroyImpl()
    {
        // The shared shader-visible heap is owned and released by GraphicsDevice
        textureCpuStart = default;
        bufferCpuStart = default;
        TextureGpuHandle = default;
        BufferGpuHandle = default;
    }
}

#endif
