// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;

namespace Stride.Graphics
{
    // No hardware ray tracing on this backend yet: GraphicsDevice.HasAccelerationStructures is false, the public API throws first
    public partial class AccelerationStructure
    {
        private unsafe partial ulong InitializeImpl() => throw new NotSupportedException();
    }

    public partial class GraphicsDevice
    {
        internal bool HasAccelerationStructures => false;

        private unsafe partial AccelerationStructureBuildSizes GetAccelerationStructureBuildSizesImpl(in AccelerationStructureInputs inputs) => throw new NotSupportedException();
    }

    public partial class CommandList
    {
        private unsafe partial void BuildAccelerationStructuresImpl(ReadOnlySpan<AccelerationStructureBuildDescription> builds) => throw new NotSupportedException();

        private unsafe partial void CopyAccelerationStructureImpl(AccelerationStructure destination, AccelerationStructure source, AccelerationStructureCopyMode mode) => throw new NotSupportedException();

        private unsafe partial void WriteAccelerationStructureCompactedSizesImpl(ReadOnlySpan<AccelerationStructure> structures, Buffer destination, int destinationOffset) => throw new NotSupportedException();

        private unsafe partial void GlobalBarrierImpl(BarrierSync syncBefore, BarrierAccess accessBefore, BarrierSync syncAfter, BarrierAccess accessAfter)
        {
            FlushResourceBarriers();
            EnhancedBarriers.GlobalBarrier(NativeCommandList.Handle, BarrierMapping.ToEnhancedSync(syncBefore, accessBefore), BarrierMapping.ToEnhancedSync(syncAfter, accessAfter),
                                           BarrierMapping.ToEnhancedAccess(accessBefore), BarrierMapping.ToEnhancedAccess(accessAfter));
        }

        private partial void SetRayTracingPipelineStateImpl(RayTracingPipelineState pipelineState) => throw new NotSupportedException();

        private unsafe partial void DispatchRaysImpl(ShaderBindingTable shaderBindingTable, int width, int height, int depth) => throw new NotSupportedException();

        private unsafe partial void DispatchRaysIndirectImpl(ShaderBindingTable shaderBindingTable, Buffer indirectArgumentsBuffer, int offsetInBytes) => throw new NotSupportedException();
    }

    public partial class RayTracingPipelineState
    {
        private unsafe partial void InitializeImpl(in RayTracingPipelineStateDescription description) => throw new NotSupportedException();
    }

    public partial class ShaderBindingTable
    {
        private unsafe partial void InitializeImpl(in ShaderBindingTableDescription description) => throw new NotSupportedException();
    }
}

#endif
