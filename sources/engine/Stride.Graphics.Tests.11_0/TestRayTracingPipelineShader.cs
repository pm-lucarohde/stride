// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Threading.Tasks;

using Xunit;

using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Rendering;

namespace Stride.Graphics.Tests;

/// <summary>End-to-end ray tracing pipeline test: RayGen, Miss, ClosestHit, AnyHit, Callable, SBT inline data and indirect DispatchRays.</summary>
public class TestRayTracingPipelineShader : GraphicTestGameBase
{
    private Effect effect;

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(DispatchRaysDirectAndIndirect);
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        if (!GraphicsDevice.Features.RayTracing.HasFlag(RayTracingSupport.Pipeline))
            return;

        effect = EffectSystem.LoadEffect("RayTracingPipelineTestShader").WaitForResult();
    }

    private void DispatchRaysDirectAndIndirect()
    {
        Skip.IfNot(GraphicsDevice.Features.RayTracing.HasFlag(RayTracingSupport.Pipeline), "The device has no ray tracing pipelines.");
        var device = GraphicsDevice;
        var commandList = GraphicsContext.CommandList;

        using var vertices = Buffer.New(device, new Vector3[] { new(0, 0, 0), new(1, 0, 0), new(0, 1, 0) }, BufferFlags.VertexBuffer, GraphicsResourceUsage.Default);
        var bottomInputs = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.PreferFastTrace,
            RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles
            {
                VertexBuffer = vertices, VertexStride = 12, VertexCount = 3, VertexFormat = PixelFormat.R32G32B32_Float,
            }));
        var bottomSizes = device.GetAccelerationStructureBuildSizes(in bottomInputs);
        using var bottomLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, bottomSizes.AccelerationStructureSize);

        // Instance 0 uses hit group record 0 (opaque, red tint); instance 1 uses hit group record 1 (non-opaque with AnyHit, green tint)
        var instances = new[]
        {
            new RayTracingInstance(Matrix.Translation(0, 0, 5), bottomLevel, instanceId: 1) { HitGroupOffset = 0, Flags = RayTracingInstanceFlags.ForceOpaque },
            new RayTracingInstance(Matrix.Translation(10, 0, 5), bottomLevel, instanceId: 2) { HitGroupOffset = 1, Flags = RayTracingInstanceFlags.ForceNonOpaque },
        };
        using var instanceBuffer = Buffer.New(device, instances, BufferFlags.AccelerationStructureInput, GraphicsResourceUsage.Default);
        var topInputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.PreferFastTrace, instanceBuffer, instances.Length);
        var topSizes = device.GetAccelerationStructureBuildSizes(in topInputs);
        using var topLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Top, topSizes.AccelerationStructureSize);

        var scratchSize = System.Math.Max(bottomSizes.BuildScratchSize, topSizes.BuildScratchSize);
        using var scratch = Buffer.Structured.New(device, (int)((scratchSize + 3) / 4), sizeof(uint), unorderedAccess: true);
        commandList.BuildAccelerationStructure(new AccelerationStructureBuildDescription { Inputs = bottomInputs, Destination = bottomLevel, ScratchBuffer = scratch });
        commandList.BuildAccelerationStructure(new AccelerationStructureBuildDescription { Inputs = topInputs, Destination = topLevel, ScratchBuffer = scratch });
        commandList.GlobalBarrier(BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite, BarrierSync.RayTracing, BarrierAccess.AccelerationStructureRead);

        var effectInstance = new EffectInstance(effect);
        effectInstance.UpdateEffect(device);
        var pipelineDesc = new RayTracingPipelineStateDescription
        {
            EffectBytecode = effect.Bytecode,
            RootSignature = effectInstance.RootSignature,
            MaxRayRecursionDepth = 1,
            MaxPayloadSize = 16,
            MaxAttributeSize = 8,
            MaxShaderRecordSize = 16,
            ShaderGroups =
            [
                RayTracingShaderGroupDescription.General("RayGen"),
                RayTracingShaderGroupDescription.General("Miss"),
                RayTracingShaderGroupDescription.TrianglesHitGroup("ClosestHit"),
                RayTracingShaderGroupDescription.TrianglesHitGroup("ClosestHit", "AnyHit"),
                RayTracingShaderGroupDescription.General("ScaleAlpha"),
            ],
        };
        using var rtPipeline = RayTracingPipelineState.New(device, in pipelineDesc);
        Assert.Throws<ArgumentOutOfRangeException>(() => RayTracingPipelineState.New(device, pipelineDesc with { MaxShaderRecordSize = RayTracingPipelineState.ShaderRecordSizeLimit + 4 }));
        // A hit group's shaders must be in the library, with the stage their role needs
        Assert.Throws<ArgumentException>(() => RayTracingPipelineState.New(device, pipelineDesc with { ShaderGroups = [RayTracingShaderGroupDescription.General("RayGen"), RayTracingShaderGroupDescription.TrianglesHitGroup("Missing")] }));
        Assert.Throws<ArgumentException>(() => RayTracingPipelineState.New(device, pipelineDesc with { ShaderGroups = [RayTracingShaderGroupDescription.General("RayGen"), RayTracingShaderGroupDescription.TrianglesHitGroup("Miss")] }));

        var redTint = new Vector4(1, 0, 0, 1);
        var greenTint = new Vector4(0, 1, 0, 1);
        var sbtDesc = new ShaderBindingTableDescription
        {
            RayGeneration = new ShaderBindingTableRecord(0),
            MissRecords = [new ShaderBindingTableRecord(1)],
            HitGroupRecords =
            [
                ShaderBindingTableRecord.From(2, in redTint),
                ShaderBindingTableRecord.From(3, in greenTint),
            ],
            CallableRecords = [new ShaderBindingTableRecord(4)],
        };
        using var sbt = ShaderBindingTable.New(device, rtPipeline, in sbtDesc);

        // A record may not carry more inline data than the pipeline declared
        var oversized = sbtDesc with { HitGroupRecords = [new ShaderBindingTableRecord(2, new byte[20])] };
        Assert.Throws<ArgumentException>(() => ShaderBindingTable.New(device, rtPipeline, in oversized));

        using var output = Buffer.Structured.New<Vector4>(device, 4, unorderedAccess: true);
        commandList.ResourceBarrierTransition(output, BarrierLayout.UnorderedAccess);
        effectInstance.Parameters.Set(RayTracingPipelineTestShaderKeys.Scene, topLevel);
        effectInstance.Parameters.Set(RayTracingPipelineTestShaderKeys.Output, output);

        commandList.SetRayTracingPipelineState(rtPipeline);
        effectInstance.Apply(GraphicsContext);
        commandList.DispatchRays(sbt, 4, 1, 1);

        var values = output.GetData<Vector4>(commandList);
        Assert.Equal(new Vector4(1, 0, 0, 10), values[0]);
        Assert.Equal(new Vector4(0, 0, 1, 2), values[1]);
        Assert.Equal(new Vector4(0, 1, 0, 10), values[2]);
        Assert.Equal(new Vector4(0, 0, 1, 2), values[3]);

        // Indirect DispatchRays with (4, 1, 1)
        using var indirectArgs = Buffer.Argument.New(device, new uint[] { 4, 1, 1 });
        commandList.ClearReadWrite(output, UInt4.Zero);
        commandList.UnorderedAccessBarrier(output);
        commandList.ResourceBarrierTransition(indirectArgs, BarrierLayout.IndirectArgument);
        commandList.SetRayTracingPipelineState(rtPipeline);
        effectInstance.Apply(GraphicsContext);
        commandList.DispatchRays(sbt, indirectArgs);

        var indirectValues = output.GetData<Vector4>(commandList);
        Assert.Equal(new Vector4(1, 0, 0, 10), indirectValues[0]);
        Assert.Equal(new Vector4(0, 0, 1, 2), indirectValues[1]);
        Assert.Equal(new Vector4(0, 1, 0, 10), indirectValues[2]);
        Assert.Equal(new Vector4(0, 0, 1, 2), indirectValues[3]);
    }

    [SkippableFact]
    public void RayTracingPipelineTracesDirectAndIndirect()
    {
        RunGameTest(new TestRayTracingPipelineShader());
    }
}
