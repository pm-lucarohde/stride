// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Text;
using Stride.Shaders;

namespace Stride.Graphics;

internal enum RayTracingGroupRole
{
    RayGeneration,
    Miss,
    HitGroup,
    Callable,
}

/// <summary>A compiled ray tracing pipeline with shader groups used by a <see cref="ShaderBindingTable"/>.</summary>
public sealed partial class RayTracingPipelineState : GraphicsResourceBase
{
    internal RayTracingGroupRole[] GroupRoles { get; }

    /// <summary>Number of shader groups in this pipeline.</summary>
    public int ShaderGroupCount { get; }

    /// <summary>Deepest ray recursion depth this pipeline was compiled for.</summary>
    public int MaxRayRecursionDepth { get; }

    /// <summary>Largest ray payload size in bytes.</summary>
    public int MaxPayloadSize { get; }

    /// <summary>Largest hit attribute size in bytes.</summary>
    public int MaxAttributeSize { get; }

    /// <summary>Largest inline data in bytes that a shader binding table record may give its shader.</summary>
    public int MaxShaderRecordSize { get; }

    /// <summary>The most inline data in bytes a record can hold on every backend: the 64 root constants of a Direct3D 12 local root signature.</summary>
    public const int ShaderRecordSizeLimit = 256;

    /// <summary>Creates a ray tracing pipeline from a compiled ray tracing effect library and its shader groups.</summary>
    /// <exception cref="NotSupportedException">The device has no ray tracing pipeline support, or on Direct3D 12 no bindless
    /// support: a Direct3D 12 library always gets the bindless tables, since it has no binding list to read.</exception>
    public static RayTracingPipelineState New(GraphicsDevice graphicsDevice, in RayTracingPipelineStateDescription description)
    {
        ArgumentNullException.ThrowIfNull(graphicsDevice);
        graphicsDevice.CheckRayTracingPipelineSupport();
        var groupRoles = ValidateDescription(graphicsDevice, in description);
        return new RayTracingPipelineState(graphicsDevice, in description, groupRoles);
    }

    private RayTracingPipelineState(GraphicsDevice graphicsDevice, in RayTracingPipelineStateDescription description, RayTracingGroupRole[] groupRoles)
        : base(graphicsDevice)
    {
        GroupRoles = groupRoles;
        ShaderGroupCount = description.ShaderGroups.Length;
        MaxRayRecursionDepth = description.MaxRayRecursionDepth;
        MaxPayloadSize = description.MaxPayloadSize;
        MaxAttributeSize = description.MaxAttributeSize;
        MaxShaderRecordSize = description.MaxShaderRecordSize;
        InitializeImpl(in description);
    }

    internal static RayTracingGroupRole[] ValidateDescription(GraphicsDevice device, in RayTracingPipelineStateDescription description)
    {
        if (description.EffectBytecode is null || description.EffectBytecode.Stages is not { Length: > 0 } stages)
            throw new ArgumentException("RayTracingPipelineStateDescription requires an EffectBytecode with at least one ray tracing stage.", nameof(description));
        if (description.RootSignature is null)
            throw new ArgumentException("RayTracingPipelineStateDescription requires a RootSignature.", nameof(description));
        if (description.RootSignature.GraphicsDevice != device)
            throw new ArgumentException("The RootSignature belongs to another GraphicsDevice.", nameof(description));
        if (description.ShaderGroups is not { Length: > 0 })
            throw new ArgumentException("RayTracingPipelineStateDescription requires at least one shader group.", nameof(description));
        if (description.MaxRayRecursionDepth < 1 || description.MaxRayRecursionDepth > device.Features.MaxRayRecursionDepth)
            throw new ArgumentOutOfRangeException(nameof(description), $"MaxRayRecursionDepth ({description.MaxRayRecursionDepth}) must be between 1 and {device.Features.MaxRayRecursionDepth}.");
        if (description.MaxPayloadSize < 0)
            throw new ArgumentOutOfRangeException(nameof(description), "MaxPayloadSize cannot be negative.");
        if (description.MaxAttributeSize < 0)
            throw new ArgumentOutOfRangeException(nameof(description), "MaxAttributeSize cannot be negative.");
        if (description.MaxShaderRecordSize is < 0 or > ShaderRecordSizeLimit)
            throw new ArgumentOutOfRangeException(nameof(description), $"MaxShaderRecordSize ({description.MaxShaderRecordSize}) must be between 0 and {ShaderRecordSizeLimit}.");

        var stageByName = new Dictionary<string, ShaderStage>(stages.Length);
        for (int i = 0; i < stages.Length; i++)
        {
            var stage = stages[i];
            if (stage.Stage is not (ShaderStage.RayGeneration or ShaderStage.Intersection or ShaderStage.AnyHit or ShaderStage.ClosestHit or ShaderStage.Miss or ShaderStage.Callable))
                throw new ArgumentException($"Effect stage {i} has non-ray-tracing stage {stage.Stage}.", nameof(description));
            if (stage.EntryPoint is { Length: > 0 })
                stageByName[Encoding.UTF8.GetString(stage.EntryPoint).TrimEnd('\0')] = stage.Stage;
        }

        var roles = new RayTracingGroupRole[description.ShaderGroups.Length];
        for (int i = 0; i < description.ShaderGroups.Length; i++)
        {
            ref readonly var group = ref description.ShaderGroups[i];
            switch (group.Type)
            {
                case RayTracingShaderGroupType.General:
                    if (string.IsNullOrEmpty(group.GeneralShader))
                        throw new ArgumentException($"Shader group {i} is General and requires GeneralShader.", nameof(description));
                    if (!stageByName.TryGetValue(group.GeneralShader, out var generalStage))
                        throw new ArgumentException($"Ray tracing shader '{group.GeneralShader}' (General) was not found in the effect library.", nameof(description));
                    roles[i] = generalStage switch
                    {
                        ShaderStage.RayGeneration => RayTracingGroupRole.RayGeneration,
                        ShaderStage.Miss => RayTracingGroupRole.Miss,
                        ShaderStage.Callable => RayTracingGroupRole.Callable,
                        _ => throw new ArgumentException($"General shader '{group.GeneralShader}' has stage {generalStage}; expected RayGeneration, Miss or Callable.", nameof(description)),
                    };
                    break;
                case RayTracingShaderGroupType.TrianglesHitGroup:
                    CheckHitShader(stageByName, group.ClosestHitShader, ShaderStage.ClosestHit);
                    CheckHitShader(stageByName, group.AnyHitShader, ShaderStage.AnyHit);
                    roles[i] = RayTracingGroupRole.HitGroup;
                    break;
                case RayTracingShaderGroupType.ProceduralHitGroup:
                    if (string.IsNullOrEmpty(group.IntersectionShader))
                        throw new ArgumentException($"Shader group {i} is ProceduralHitGroup and requires IntersectionShader.", nameof(description));
                    CheckHitShader(stageByName, group.IntersectionShader, ShaderStage.Intersection);
                    CheckHitShader(stageByName, group.ClosestHitShader, ShaderStage.ClosestHit);
                    CheckHitShader(stageByName, group.AnyHitShader, ShaderStage.AnyHit);
                    roles[i] = RayTracingGroupRole.HitGroup;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(description), group.Type, $"Invalid shader group type at index {i}.");
            }
        }
        return roles;
    }

    // A hit group names its shaders optionally, but a named one must be in the library with that stage
    private static void CheckHitShader(Dictionary<string, ShaderStage> stageByName, string name, ShaderStage expected)
    {
        if (string.IsNullOrEmpty(name))
            return;
        if (!stageByName.TryGetValue(name, out var stage))
            throw new ArgumentException($"Ray tracing shader '{name}' ({expected}) was not found in the effect library.", "description");
        if (stage != expected)
            throw new ArgumentException($"Ray tracing shader '{name}' has stage {stage}; its hit group expects {expected}.", "description");
    }

    private unsafe partial void InitializeImpl(in RayTracingPipelineStateDescription description);
}
