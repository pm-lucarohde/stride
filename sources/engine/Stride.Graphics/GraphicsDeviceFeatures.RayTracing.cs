// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Generic;

namespace Stride.Graphics;

/// <summary>
///   The hardware ray tracing a GPU supports, and what limits it (<paramref name="Detail"/>, or <see langword="null"/>).
/// </summary>
internal readonly record struct RayTracingCapabilities(RayTracingSupport Support, int MaxRecursionDepth, string Detail);

/// <summary>
///   The Vulkan extensions, features and limits that decide the ray tracing support.
/// </summary>
internal readonly record struct VulkanRayTracingSupport(
    bool AccelerationStructureExtension,
    bool DeferredHostOperationsExtension,
    bool RayQueryExtension,
    bool RayTracingPipelineExtension,
    bool AccelerationStructure,
    bool BufferDeviceAddress,
    bool RayQuery,
    bool RayTracingPipeline,
    uint MaxRayRecursionDepth);

public partial struct GraphicsDeviceFeatures
{
    /// <summary>
    ///   The deepest recursion that D3D12 ray tracing pipelines can declare.
    /// </summary>
    internal const int D3D12MaxRayRecursionDepth = 31;

    internal static RayTracingCapabilities GetVulkanRayTracingSupport(in VulkanRayTracingSupport support)
    {
        var missing = new List<string>();
        if (!support.AccelerationStructureExtension)
            missing.Add("VK_KHR_acceleration_structure");
        if (!support.DeferredHostOperationsExtension)
            missing.Add("VK_KHR_deferred_host_operations");
        if (!support.AccelerationStructure)
            missing.Add("accelerationStructure");
        if (!support.BufferDeviceAddress)
            missing.Add("bufferDeviceAddress");
        var hasAccelerationStructures = missing.Count == 0;

        var hasInline = support.RayQueryExtension && support.RayQuery;
        if (!support.RayQueryExtension)
            missing.Add("VK_KHR_ray_query");
        else if (!support.RayQuery)
            missing.Add("rayQuery");

        var hasPipeline = support.RayTracingPipelineExtension && support.RayTracingPipeline;
        if (!support.RayTracingPipelineExtension)
            missing.Add("VK_KHR_ray_tracing_pipeline");
        else if (!support.RayTracingPipeline)
            missing.Add("rayTracingPipeline");

        var result = RayTracingSupport.None;
        if (hasAccelerationStructures && hasInline)
            result |= RayTracingSupport.Inline;
        if (hasAccelerationStructures && hasPipeline)
            result |= RayTracingSupport.Pipeline;

        // Recursion beyond int.MaxValue means no practical limit
        var maxRecursionDepth = (result & RayTracingSupport.Pipeline) != 0 ? (int)uint.Min(support.MaxRayRecursionDepth, int.MaxValue) : 0;
        var detail = missing.Count > 0 ? $"missing {string.Join(", ", missing)}" : null;
        return new RayTracingCapabilities(result, maxRecursionDepth, detail);
    }

    /// <summary>
    ///   Maps a D3D12 raytracing tier (0, or 10 for tier 1.0, 11 for 1.1, 12 for 1.2) to the ray tracing support.
    /// </summary>
    internal static RayTracingCapabilities GetD3D12RayTracingSupport(int raytracingTier)
    {
        var detail = raytracingTier == 0 ? "raytracing tier not supported" : $"raytracing tier {raytracingTier / 10}.{raytracingTier % 10}";
        return raytracingTier switch
        {
            >= 11 => new RayTracingCapabilities(RayTracingSupport.Inline | RayTracingSupport.Pipeline, D3D12MaxRayRecursionDepth, detail),
            10 => new RayTracingCapabilities(RayTracingSupport.Pipeline, D3D12MaxRayRecursionDepth, detail),
            _ => new RayTracingCapabilities(RayTracingSupport.None, 0, detail),
        };
    }
}
