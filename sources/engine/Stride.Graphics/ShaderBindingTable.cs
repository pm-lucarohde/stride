// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>A GPU shader binding table with aligned shader group handles and optional inline record data.</summary>
public sealed partial class ShaderBindingTable : GraphicsResource
{
    /// <summary>The pipeline whose shader group handles this table holds.</summary>
    public RayTracingPipelineState PipelineState { get; }

    /// <summary>Creates a shader binding table for <paramref name="pipelineState"/>.</summary>
    /// <exception cref="NotSupportedException">The device has no ray tracing pipeline support.</exception>
    public static ShaderBindingTable New(GraphicsDevice graphicsDevice, RayTracingPipelineState pipelineState, in ShaderBindingTableDescription description)
    {
        ArgumentNullException.ThrowIfNull(graphicsDevice);
        graphicsDevice.CheckRayTracingPipelineSupport();
        AccelerationStructureValidation.CheckResource(pipelineState, graphicsDevice, nameof(pipelineState));

        ValidateRecord(pipelineState, in description.RayGeneration, RayTracingGroupRole.RayGeneration, nameof(description.RayGeneration));
        ValidateRecords(pipelineState, description.MissRecords, RayTracingGroupRole.Miss, nameof(description.MissRecords));
        ValidateRecords(pipelineState, description.HitGroupRecords, RayTracingGroupRole.HitGroup, nameof(description.HitGroupRecords));
        ValidateRecords(pipelineState, description.CallableRecords, RayTracingGroupRole.Callable, nameof(description.CallableRecords));

        return new ShaderBindingTable(graphicsDevice, pipelineState, in description);
    }

    private ShaderBindingTable(GraphicsDevice graphicsDevice, RayTracingPipelineState pipelineState, in ShaderBindingTableDescription description)
        : base(graphicsDevice)
    {
        PipelineState = pipelineState;
        InitializeImpl(in description);
    }

    private static void ValidateRecords(RayTracingPipelineState pipelineState, ShaderBindingTableRecord[] records, RayTracingGroupRole expectedRole, string section)
    {
        if (records is null)
            return;
        for (int i = 0; i < records.Length; i++)
            ValidateRecord(pipelineState, in records[i], expectedRole, section);
    }

    private static void ValidateRecord(RayTracingPipelineState pipelineState, in ShaderBindingTableRecord record, RayTracingGroupRole expectedRole, string section)
    {
        if ((uint)record.GroupIndex >= (uint)pipelineState.ShaderGroupCount)
            throw new ArgumentOutOfRangeException(section, record.GroupIndex, $"GroupIndex must be between 0 and {pipelineState.ShaderGroupCount - 1}.");
        var actualRole = pipelineState.GroupRoles[record.GroupIndex];
        if (actualRole != expectedRole)
            throw new ArgumentException($"Group {record.GroupIndex} is {actualRole}, expected {expectedRole} in {section}.", section);
        if (record.InlineData.Length > pipelineState.MaxShaderRecordSize)
            throw new ArgumentException($"A record of group {record.GroupIndex} in {section} has {record.InlineData.Length} bytes of inline data, more than the {pipelineState.MaxShaderRecordSize} of the pipeline's {nameof(RayTracingPipelineStateDescription.MaxShaderRecordSize)}.", section);
    }

    private unsafe partial void InitializeImpl(in ShaderBindingTableDescription description);
}
