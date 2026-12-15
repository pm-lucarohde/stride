// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Text;
using Vortice.Vulkan;
using Stride.Shaders;

namespace Stride.Graphics;

public partial class RayTracingPipelineState
{
    internal VkDescriptorSetLayout NativeDescriptorSetLayout;
    internal uint[] DescriptorTypeCounts;
    internal List<PipelineState.DescriptorSetInfo> DescriptorBindingMapping;
    internal VkPipelineLayout NativeLayout;
    internal VkPipeline NativePipeline;
    internal bool UsesBindlessResources;
    internal byte[] ShaderGroupHandles;

    private unsafe partial void InitializeImpl(in RayTracingPipelineStateDescription description)
    {
        try
        {
            PipelineState.CreatePipelineLayout(GraphicsDevice, description.EffectBytecode, description.RootSignature,
                out NativeDescriptorSetLayout, out DescriptorTypeCounts, out DescriptorBindingMapping, out _,
                out UsesBindlessResources, out NativeLayout);

            var stages = PipelineState.CreateShaderStages(GraphicsDevice, description.EffectBytecode, out _);
            try
            {
                var stageIndexByName = new Dictionary<string, (uint Index, ShaderStage Stage)>(description.EffectBytecode.Stages.Length);
                for (int i = 0; i < description.EffectBytecode.Stages.Length; i++)
                {
                    var stage = description.EffectBytecode.Stages[i];
                    var name = Encoding.UTF8.GetString(stage.EntryPoint).TrimEnd('\0');
                    stageIndexByName[name] = ((uint)i, stage.Stage);
                }

                uint FindStage(string shaderName, ShaderStage expected, string role)
                {
                    if (string.IsNullOrEmpty(shaderName))
                        return Vulkan.VK_SHADER_UNUSED_KHR;
                    if (!stageIndexByName.TryGetValue(shaderName, out var found))
                        throw new ArgumentException($"Ray tracing shader '{shaderName}' ({role}) was not found in the effect library.");
                    if (expected == ShaderStage.None)
                    {
                        if (found.Stage is not (ShaderStage.RayGeneration or ShaderStage.Miss or ShaderStage.Callable))
                            throw new ArgumentException($"General shader '{shaderName}' has stage {found.Stage}; expected RayGeneration, Miss or Callable.");
                    }
                    else if (found.Stage != expected)
                    {
                        throw new ArgumentException($"Shader '{shaderName}' ({role}) has stage {found.Stage}; expected {expected}.");
                    }
                    return found.Index;
                }

                var groups = new VkRayTracingShaderGroupCreateInfoKHR[description.ShaderGroups.Length];
                for (int i = 0; i < description.ShaderGroups.Length; i++)
                {
                    ref readonly var group = ref description.ShaderGroups[i];
                    groups[i] = new VkRayTracingShaderGroupCreateInfoKHR
                    {
                        sType = VkStructureType.RayTracingShaderGroupCreateInfoKHR,
                        type = group.Type switch
                        {
                            RayTracingShaderGroupType.General => VkRayTracingShaderGroupTypeKHR.General,
                            RayTracingShaderGroupType.TrianglesHitGroup => VkRayTracingShaderGroupTypeKHR.TrianglesHitGroup,
                            RayTracingShaderGroupType.ProceduralHitGroup => VkRayTracingShaderGroupTypeKHR.ProceduralHitGroup,
                            _ => throw new ArgumentOutOfRangeException(nameof(description)),
                        },
                        generalShader = group.Type == RayTracingShaderGroupType.General ? FindStage(group.GeneralShader, ShaderStage.None, "General") : Vulkan.VK_SHADER_UNUSED_KHR,
                        closestHitShader = group.Type != RayTracingShaderGroupType.General ? FindStage(group.ClosestHitShader, ShaderStage.ClosestHit, "ClosestHit") : Vulkan.VK_SHADER_UNUSED_KHR,
                        anyHitShader = group.Type != RayTracingShaderGroupType.General ? FindStage(group.AnyHitShader, ShaderStage.AnyHit, "AnyHit") : Vulkan.VK_SHADER_UNUSED_KHR,
                        intersectionShader = group.Type == RayTracingShaderGroupType.ProceduralHitGroup ? FindStage(group.IntersectionShader, ShaderStage.Intersection, "Intersection") : Vulkan.VK_SHADER_UNUSED_KHR,
                    };
                }

                fixed (VkPipelineShaderStageCreateInfo* stagesPtr = stages)
                fixed (VkRayTracingShaderGroupCreateInfoKHR* groupsPtr = groups)
                fixed (VkPipeline* pipelinePtr = &NativePipeline)
                {
                    var createInfo = new VkRayTracingPipelineCreateInfoKHR
                    {
                        sType = VkStructureType.RayTracingPipelineCreateInfoKHR,
                        stageCount = (uint)stages.Length,
                        pStages = stagesPtr,
                        groupCount = (uint)groups.Length,
                        pGroups = groupsPtr,
                        maxPipelineRayRecursionDepth = (uint)description.MaxRayRecursionDepth,
                        layout = NativeLayout,
                    };
                    GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateRayTracingPipelinesKHR(
                        GraphicsDevice.NativeDevice, VkDeferredOperationKHR.Null, GraphicsDevice.NativePipelineCache, 1, &createInfo, null, pipelinePtr));
                }

                var handleSize = (int)GraphicsDevice.ShaderGroupHandleSize;
                ShaderGroupHandles = new byte[handleSize * ShaderGroupCount];
                fixed (byte* handlesPtr = ShaderGroupHandles)
                {
                    GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkGetRayTracingShaderGroupHandlesKHR(
                        GraphicsDevice.NativeDevice, NativePipeline, 0, (uint)ShaderGroupCount, (nuint)ShaderGroupHandles.Length, handlesPtr));
                }
            }
            finally
            {
                GraphicsDevice.NativeDeviceApi.vkDestroyShaderModule(GraphicsDevice.NativeDevice, stages[0].module, allocator: null);
                PipelineState.FreeShaderStages(stages);
            }
        }
        catch
        {
            Destroy();
            throw;
        }
    }

    /// <inheritdoc/>
    protected internal override void OnDestroyed(bool immediately = false)
    {
        if (NativePipeline != VkPipeline.Null)
        {
            GraphicsDevice.Collect(NativePipeline);
            NativePipeline = VkPipeline.Null;
        }
        if (NativeLayout != VkPipelineLayout.Null)
        {
            GraphicsDevice.Collect(NativeLayout);
            NativeLayout = VkPipelineLayout.Null;
        }
        if (NativeDescriptorSetLayout != VkDescriptorSetLayout.Null)
        {
            GraphicsDevice.Collect(NativeDescriptorSetLayout);
            NativeDescriptorSetLayout = VkDescriptorSetLayout.Null;
        }
        ShaderGroupHandles = null;

        base.OnDestroyed(immediately);
    }
}

#endif
