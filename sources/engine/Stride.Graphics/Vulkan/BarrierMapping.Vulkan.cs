// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using Vortice.Vulkan;

namespace Stride.Graphics;

/// <summary>
///   Provides mapping between cross-platform barrier enums and Vulkan-specific types.
/// </summary>
internal static class BarrierMapping
{
    /// <summary>
    ///   Converts a <see cref="BarrierLayout"/> to a <see cref="VkImageLayout"/>.
    /// </summary>
    internal static VkImageLayout ToVkImageLayout(BarrierLayout layout) => layout switch
    {
        BarrierLayout.Undefined => VkImageLayout.Undefined,
        BarrierLayout.Common => VkImageLayout.General,
        BarrierLayout.RenderTarget => VkImageLayout.ColorAttachmentOptimal,
        BarrierLayout.DepthStencilWrite => VkImageLayout.DepthStencilAttachmentOptimal,
        BarrierLayout.DepthStencilRead => VkImageLayout.DepthStencilReadOnlyOptimal,
        BarrierLayout.ShaderResource => VkImageLayout.ShaderReadOnlyOptimal,
        BarrierLayout.UnorderedAccess => VkImageLayout.General,
        BarrierLayout.CopySource => VkImageLayout.TransferSrcOptimal,
        BarrierLayout.CopyDest => VkImageLayout.TransferDstOptimal,
        BarrierLayout.Present => VkImageLayout.PresentSrcKHR,
        BarrierLayout.ResolveSource => VkImageLayout.TransferSrcOptimal,
        BarrierLayout.ResolveDest => VkImageLayout.TransferDstOptimal,
        _ => VkImageLayout.General,
    };

    /// <summary>
    ///   Converts a <see cref="VkImageLayout"/> to a <see cref="BarrierLayout"/>.
    /// </summary>
    internal static BarrierLayout ToBarrierLayout(VkImageLayout layout) => layout switch
    {
        VkImageLayout.Undefined => BarrierLayout.Undefined,
        VkImageLayout.General => BarrierLayout.Common,
        VkImageLayout.ColorAttachmentOptimal => BarrierLayout.RenderTarget,
        VkImageLayout.DepthStencilAttachmentOptimal => BarrierLayout.DepthStencilWrite,
        VkImageLayout.DepthStencilReadOnlyOptimal => BarrierLayout.DepthStencilRead,
        VkImageLayout.ShaderReadOnlyOptimal => BarrierLayout.ShaderResource,
        VkImageLayout.TransferSrcOptimal => BarrierLayout.CopySource,
        VkImageLayout.TransferDstOptimal => BarrierLayout.CopyDest,
        VkImageLayout.PresentSrcKHR => BarrierLayout.Present,
        _ => BarrierLayout.Common,
    };

    /// <summary>
    ///   Derives the Vulkan access flags from a <see cref="BarrierLayout"/>.
    /// </summary>
    internal static VkAccessFlags ToVkAccessFlags(BarrierLayout layout) => layout switch
    {
        BarrierLayout.RenderTarget => VkAccessFlags.ColorAttachmentWrite | VkAccessFlags.ColorAttachmentRead,
        BarrierLayout.DepthStencilWrite => VkAccessFlags.DepthStencilAttachmentWrite | VkAccessFlags.DepthStencilAttachmentRead,
        BarrierLayout.DepthStencilRead => VkAccessFlags.DepthStencilAttachmentRead | VkAccessFlags.ShaderRead,
        BarrierLayout.ShaderResource => VkAccessFlags.ShaderRead,
        BarrierLayout.UnorderedAccess => VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite,
        BarrierLayout.CopySource => VkAccessFlags.TransferRead,
        BarrierLayout.CopyDest => VkAccessFlags.TransferWrite,
        BarrierLayout.Common => VkAccessFlags.MemoryRead | VkAccessFlags.MemoryWrite,
        BarrierLayout.Present => VkAccessFlags.MemoryRead,
        BarrierLayout.ResolveSource => VkAccessFlags.TransferRead,
        BarrierLayout.ResolveDest => VkAccessFlags.TransferWrite,
        BarrierLayout.IndirectArgument => VkAccessFlags.IndirectCommandRead,
        _ => VkAccessFlags.None,
    };

    /// <summary>
    ///   Derives the Vulkan pipeline stage flags from a <see cref="BarrierLayout"/>.
    /// </summary>
    /// <param name="layout">The layout of the resource.</param>
    /// <param name="shaderStages">The stages that run shaders on the device, <see cref="GraphicsDevice.ShaderStages"/>.</param>
    internal static VkPipelineStageFlags ToVkPipelineStageFlags(BarrierLayout layout, VkPipelineStageFlags shaderStages) => layout switch
    {
        BarrierLayout.RenderTarget => VkPipelineStageFlags.ColorAttachmentOutput,
        BarrierLayout.DepthStencilWrite => VkPipelineStageFlags.ColorAttachmentOutput | VkPipelineStageFlags.EarlyFragmentTests | VkPipelineStageFlags.LateFragmentTests,
        BarrierLayout.DepthStencilRead => VkPipelineStageFlags.EarlyFragmentTests | VkPipelineStageFlags.LateFragmentTests | shaderStages,
        BarrierLayout.ShaderResource => shaderStages,
        // As Direct3D 12 (all shading): pixel shaders write unordered access views too
        BarrierLayout.UnorderedAccess => shaderStages,
        BarrierLayout.CopySource => VkPipelineStageFlags.Transfer,
        BarrierLayout.CopyDest => VkPipelineStageFlags.Transfer,
        BarrierLayout.Common => VkPipelineStageFlags.AllCommands,
        BarrierLayout.Present => VkPipelineStageFlags.BottomOfPipe,
        BarrierLayout.ResolveSource => VkPipelineStageFlags.Transfer,
        BarrierLayout.ResolveDest => VkPipelineStageFlags.Transfer,
        BarrierLayout.IndirectArgument => VkPipelineStageFlags.DrawIndirect,
        _ => VkPipelineStageFlags.TopOfPipe,
    };

    /// <summary>
    ///   Converts <see cref="BarrierSync"/> flags to Vulkan pipeline stages; <paramref name="access"/> adds the stages its accesses need.
    /// </summary>
    internal static VkPipelineStageFlags ToVkPipelineStageFlags(BarrierSync sync, BarrierAccess access, VkPipelineStageFlags shaderStages,
                                                                bool hasAccelerationStructures = false, bool hasRayTracingPipeline = false)
    {
        if ((sync & BarrierSync.All) != 0)
            return VkPipelineStageFlags.AllCommands;

        var stages = VkPipelineStageFlags.None;
        if ((sync & BarrierSync.Draw) != 0)
            stages |= VkPipelineStageFlags.AllGraphics;
        if ((sync & BarrierSync.VertexInput) != 0)
            stages |= VkPipelineStageFlags.VertexInput;
        if ((sync & BarrierSync.PixelShader) != 0)
            stages |= VkPipelineStageFlags.FragmentShader;
        if ((sync & BarrierSync.NonPixelShader) != 0)
            stages |= shaderStages & ~(VkPipelineStageFlags.FragmentShader | VkPipelineStageFlags.ComputeShader | VkPipelineStageFlags.RayTracingShaderKHR);
        if ((sync & BarrierSync.ComputeShader) != 0)
            stages |= VkPipelineStageFlags.ComputeShader;
        if ((sync & BarrierSync.DepthStencil) != 0)
            stages |= VkPipelineStageFlags.EarlyFragmentTests | VkPipelineStageFlags.LateFragmentTests;
        if ((sync & BarrierSync.RenderTarget) != 0)
            stages |= VkPipelineStageFlags.ColorAttachmentOutput;
        if ((sync & (BarrierSync.Copy | BarrierSync.Resolve)) != 0)
            stages |= VkPipelineStageFlags.Transfer;
        if (hasAccelerationStructures && (sync & BarrierSync.AccelerationStructureBuild) != 0)
            stages |= VkPipelineStageFlags.AccelerationStructureBuildKHR;
        if (hasRayTracingPipeline && (sync & BarrierSync.RayTracing) != 0)
            stages |= VkPipelineStageFlags.RayTracingShaderKHR;

        // Indirect arguments are read in a stage of their own, which no BarrierSync value names
        if ((access & BarrierAccess.IndirectArgument) != 0)
            stages |= VkPipelineStageFlags.DrawIndirect;
        return stages;
    }

    /// <summary>
    ///   Converts <see cref="BarrierAccess"/> flags to Vulkan access flags.
    /// </summary>
    internal static VkAccessFlags ToVkAccessFlags(BarrierAccess access, bool hasAccelerationStructures = false)
    {
        var flags = VkAccessFlags.None;
        if ((access & BarrierAccess.VertexBuffer) != 0)
            flags |= VkAccessFlags.VertexAttributeRead;
        if ((access & BarrierAccess.IndexBuffer) != 0)
            flags |= VkAccessFlags.IndexRead;
        if ((access & BarrierAccess.ConstantBuffer) != 0)
            flags |= VkAccessFlags.UniformRead;
        if ((access & BarrierAccess.ShaderRead) != 0)
            flags |= VkAccessFlags.ShaderRead;
        if ((access & BarrierAccess.ShaderWrite) != 0)
            flags |= VkAccessFlags.ShaderWrite;
        if ((access & BarrierAccess.RenderTarget) != 0)
            flags |= VkAccessFlags.ColorAttachmentRead | VkAccessFlags.ColorAttachmentWrite;
        if ((access & BarrierAccess.DepthStencilRead) != 0)
            flags |= VkAccessFlags.DepthStencilAttachmentRead;
        if ((access & BarrierAccess.DepthStencilWrite) != 0)
            flags |= VkAccessFlags.DepthStencilAttachmentRead | VkAccessFlags.DepthStencilAttachmentWrite;
        if ((access & (BarrierAccess.CopyRead | BarrierAccess.ResolveRead)) != 0)
            flags |= VkAccessFlags.TransferRead;
        if ((access & (BarrierAccess.CopyWrite | BarrierAccess.ResolveWrite)) != 0)
            flags |= VkAccessFlags.TransferWrite;
        if ((access & BarrierAccess.IndirectArgument) != 0)
            flags |= VkAccessFlags.IndirectCommandRead;
        if ((access & BarrierAccess.Present) != 0)
            flags |= VkAccessFlags.MemoryRead;
        if (hasAccelerationStructures && (access & BarrierAccess.AccelerationStructureRead) != 0)
            flags |= VkAccessFlags.AccelerationStructureReadKHR;
        if (hasAccelerationStructures && (access & BarrierAccess.AccelerationStructureWrite) != 0)
            flags |= VkAccessFlags.AccelerationStructureWriteKHR;
        return flags;
    }
}

#endif
