// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>A compiled ray tracing pipeline with shader groups used by a <see cref="ShaderBindingTable"/>.</summary>
public partial class RayTracingPipelineState : GraphicsResourceBase
{
    /// <summary>Number of shader groups in this pipeline.</summary>
    public int ShaderGroupCount { get; }

    /// <summary>Deepest ray recursion depth this pipeline was compiled for.</summary>
    public int MaxRayRecursionDepth { get; }

    /// <summary>Largest ray payload size in bytes.</summary>
    public int MaxPayloadSize { get; }

    /// <summary>Largest hit attribute size in bytes.</summary>
    public int MaxAttributeSize { get; }

    /// <summary>Creates a ray tracing pipeline from a compiled ray tracing effect library and its shader groups.</summary>
    /// <exception cref="NotSupportedException">The device has no ray tracing pipeline support.</exception>
    public static RayTracingPipelineState New(GraphicsDevice graphicsDevice, in RayTracingPipelineStateDescription description)
    {
        ArgumentNullException.ThrowIfNull(graphicsDevice);
        graphicsDevice.CheckRayTracingPipelineSupport();
        ValidateDescription(graphicsDevice, in description);
        return new RayTracingPipelineState(graphicsDevice, in description);
    }

    private RayTracingPipelineState(GraphicsDevice graphicsDevice, in RayTracingPipelineStateDescription description)
        : base(graphicsDevice)
    {
        ShaderGroupCount = description.ShaderGroups.Length;
        MaxRayRecursionDepth = description.MaxRayRecursionDepth;
        MaxPayloadSize = description.MaxPayloadSize;
        MaxAttributeSize = description.MaxAttributeSize;
        InitializeImpl(in description);
    }

    internal static void ValidateDescription(GraphicsDevice device, in RayTracingPipelineStateDescription description)
    {
        if (description.EffectBytecode is null || description.EffectBytecode.Stages is not { Length: > 0 })
            throw new ArgumentException("RayTracingPipelineStateDescription requires an EffectBytecode with at least one ray tracing stage.", nameof(description));
        if (description.RootSignature is null)
            throw new ArgumentException("RayTracingPipelineStateDescription requires a RootSignature.", nameof(description));
        if (description.ShaderGroups is not { Length: > 0 })
            throw new ArgumentException("RayTracingPipelineStateDescription requires at least one shader group.", nameof(description));
        if (description.MaxRayRecursionDepth < 1 || description.MaxRayRecursionDepth > device.Features.MaxRayRecursionDepth)
            throw new ArgumentOutOfRangeException(nameof(description), $"MaxRayRecursionDepth ({description.MaxRayRecursionDepth}) must be between 1 and {device.Features.MaxRayRecursionDepth}.");
        if (description.MaxPayloadSize < 0)
            throw new ArgumentOutOfRangeException(nameof(description), "MaxPayloadSize cannot be negative.");
        if (description.MaxAttributeSize < 0)
            throw new ArgumentOutOfRangeException(nameof(description), "MaxAttributeSize cannot be negative.");

        for (int i = 0; i < description.ShaderGroups.Length; i++)
        {
            ref readonly var group = ref description.ShaderGroups[i];
            if (group.Type == RayTracingShaderGroupType.General && string.IsNullOrEmpty(group.GeneralShader))
                throw new ArgumentException($"Shader group {i} is General and requires GeneralShader.", nameof(description));
            if (group.Type == RayTracingShaderGroupType.ProceduralHitGroup && string.IsNullOrEmpty(group.IntersectionShader))
                throw new ArgumentException($"Shader group {i} is ProceduralHitGroup and requires IntersectionShader.", nameof(description));
        }
    }

    private unsafe partial void InitializeImpl(in RayTracingPipelineStateDescription description);
}
