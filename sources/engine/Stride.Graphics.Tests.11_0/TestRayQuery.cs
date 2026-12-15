// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Threading.Tasks;

using Xunit;

using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Rendering;
using Stride.Rendering.ComputeEffect;

namespace Stride.Graphics.Tests;

/// <summary>
/// A compute shader traces rays with RayQuery against a top-level structure of two instances of one triangle.
/// </summary>
public class TestRayQuery : GraphicTestGameBase
{
    private ComputeEffectShader effect;

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(RaysHitTheInstancesTheyCross);
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        if (!GraphicsDevice.Features.RayTracing.HasFlag(RayTracingSupport.Inline))
            return;

        effect = new ComputeEffectShader(RenderContext.GetShared(Services))
        {
            ShaderSourceName = "RayQueryTestShader",
            ThreadNumbers = new Int3(4, 1, 1),
            ThreadGroupCounts = new Int3(1, 1, 1),
        };
        effect.DisposeBy(this);
    }

    private void RaysHitTheInstancesTheyCross()
    {
        Skip.IfNot(GraphicsDevice.Features.RayTracing.HasFlag(RayTracingSupport.Inline), "The device has no inline ray tracing.");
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

        // The second instance is non-opaque, so a query declared with RAY_FLAG_CULL_NON_OPAQUE misses it
        var instances = new[]
        {
            new RayTracingInstance(Matrix.Translation(0, 0, 5), bottomLevel, instanceId: 7),
            new RayTracingInstance(Matrix.Translation(10, 0, 5), bottomLevel, instanceId: 9) { Flags = RayTracingInstanceFlags.ForceNonOpaque },
        };
        using var instanceBuffer = Buffer.New(device, instances, BufferFlags.AccelerationStructureInput, GraphicsResourceUsage.Default);
        var topInputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.PreferFastTrace, instanceBuffer, instances.Length);
        var topSizes = device.GetAccelerationStructureBuildSizes(in topInputs);
        using var topLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Top, topSizes.AccelerationStructureSize);

        var scratchSize = System.Math.Max(bottomSizes.BuildScratchSize, topSizes.BuildScratchSize);
        using var scratch = Buffer.Structured.New(device, (int)((scratchSize + 3) / 4), sizeof(uint), unorderedAccess: true);
        commandList.BuildAccelerationStructure(new AccelerationStructureBuildDescription { Inputs = bottomInputs, Destination = bottomLevel, ScratchBuffer = scratch });
        commandList.BuildAccelerationStructure(new AccelerationStructureBuildDescription { Inputs = topInputs, Destination = topLevel, ScratchBuffer = scratch });
        commandList.GlobalBarrier(BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite, BarrierSync.ComputeShader, BarrierAccess.AccelerationStructureRead);

        using var hits = Buffer.Structured.New<Vector4>(device, 4, unorderedAccess: true);
        commandList.ResourceBarrierTransition(hits, BarrierLayout.UnorderedAccess);
        effect.Parameters.Set(RayQueryTestShaderKeys.Scene, topLevel);
        effect.Parameters.Set(RayQueryTestShaderKeys.Hits, hits);
        ((RendererBase)effect).Draw(new RenderDrawContext(Services, RenderContext.GetShared(Services), GraphicsContext));

        var values = hits.GetData<Vector4>(commandList);
        Assert.Equal(new Vector4(5, 7, 0, 0), values[0]);
        Assert.Equal(-1, values[1].X);
        Assert.Equal(new Vector4(5, 9, 0, 1), values[2]);
        Assert.Equal(-1, values[3].X);
    }

    [SkippableFact]
    public void RayQueryFindsTheClosestHit()
    {
        RunGameTest(new TestRayQuery());
    }
}
