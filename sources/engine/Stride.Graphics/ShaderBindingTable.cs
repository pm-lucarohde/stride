// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>A GPU shader binding table with aligned shader group handles and optional inline record data.</summary>
public partial class ShaderBindingTable : GraphicsResource
{
    /// <summary>The pipeline whose shader group handles this table holds.</summary>
    public RayTracingPipelineState PipelineState { get; }

    /// <summary>Creates a shader binding table for <paramref name="pipelineState"/>.</summary>
    /// <exception cref="NotSupportedException">The device has no ray tracing pipeline support.</exception>
    public static ShaderBindingTable New(GraphicsDevice graphicsDevice, RayTracingPipelineState pipelineState, in ShaderBindingTableDescription description)
    {
        ArgumentNullException.ThrowIfNull(graphicsDevice);
        graphicsDevice.CheckRayTracingPipelineSupport();
        ArgumentNullException.ThrowIfNull(pipelineState);
        if (pipelineState.GraphicsDevice != graphicsDevice)
            throw new ArgumentException("The pipeline state belongs to another graphics device.", nameof(pipelineState));

        ValidateRecord(pipelineState, in description.RayGeneration, nameof(description.RayGeneration));
        ValidateRecords(pipelineState, description.MissRecords, nameof(description.MissRecords));
        ValidateRecords(pipelineState, description.HitGroupRecords, nameof(description.HitGroupRecords));
        ValidateRecords(pipelineState, description.CallableRecords, nameof(description.CallableRecords));

        return new ShaderBindingTable(graphicsDevice, pipelineState, in description);
    }

    private ShaderBindingTable(GraphicsDevice graphicsDevice, RayTracingPipelineState pipelineState, in ShaderBindingTableDescription description)
        : base(graphicsDevice)
    {
        PipelineState = pipelineState;
        InitializeImpl(in description);
    }

    private static void ValidateRecords(RayTracingPipelineState pipelineState, ShaderBindingTableRecord[] records, string section)
    {
        if (records is null)
            return;
        for (int i = 0; i < records.Length; i++)
            ValidateRecord(pipelineState, in records[i], section);
    }

    private static void ValidateRecord(RayTracingPipelineState pipelineState, in ShaderBindingTableRecord record, string section)
    {
        if ((uint)record.GroupIndex >= (uint)pipelineState.ShaderGroupCount)
            throw new ArgumentOutOfRangeException(section, record.GroupIndex, $"GroupIndex must be between 0 and {pipelineState.ShaderGroupCount - 1}.");
    }

    private unsafe partial void InitializeImpl(in ShaderBindingTableDescription description);
}
