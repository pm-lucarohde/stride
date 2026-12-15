// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Shaders;
using D3D12Range = Silk.NET.Direct3D12.Range;
using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics
{
    public unsafe partial class AccelerationStructure
    {
        private unsafe partial ulong InitializeImpl()
        {
            var heap = new HeapProperties { Type = HeapType.Default };
            var desc = new ResourceDesc
            {
                Dimension = ResourceDimension.Buffer,
                Alignment = D3D12.DefaultResourcePlacementAlignment,
                Width = (ulong)SizeInBytes,
                Height = 1,
                DepthOrArraySize = 1,
                MipLevels = 1,
                Format = Format.FormatUnknown,
                SampleDesc = { Count = 1, Quality = 0 },
                Layout = TextureLayout.LayoutRowMajor,
                Flags = ResourceFlags.AllowUnorderedAccess,
            };

            HResult result = GraphicsDevice.NativeDevice.CreateCommittedResource(
                in heap, HeapFlags.None, in desc,
                ResourceStates.RaytracingAccelerationStructure, pOptimizedClearValue: null,
                out ComPtr<ID3D12Resource> resource);
            if (result.IsFailure)
                result.Throw();

            SetNativeDeviceChild(resource.AsDeviceChild());
            var gpuAddress = resource.GetGPUVirtualAddress();

            // Top-level structures are bound as SRVs through DescriptorSet.SetShaderResourceView
            if (Level == AccelerationStructureLevel.Top)
            {
                var srvDesc = new ShaderResourceViewDesc
                {
                    Format = Format.FormatUnknown,
                    ViewDimension = SrvDimension.RaytracingAccelerationStructure,
                    Shader4ComponentMapping = 0x00001688,
                    RaytracingAccelerationStructure = new RaytracingAccelerationStructureSrv { Location = gpuAddress },
                };
                var srv = GraphicsDevice.ShaderResourceViewAllocator.Allocate();
                GraphicsDevice.NativeDevice.CreateShaderResourceView((ID3D12Resource*)null, in srvDesc, srv);
                NativeShaderResourceView = srv;
            }
            return gpuAddress;
        }
    }

    public unsafe partial class GraphicsDevice
    {
        internal bool HasAccelerationStructures => nativeDevice5 != null && Features.RayTracing != RayTracingSupport.None;

        private unsafe partial AccelerationStructureBuildSizes GetAccelerationStructureBuildSizesImpl(in AccelerationStructureInputs inputs)
        {
            var geometries = inputs.Level == AccelerationStructureLevel.Bottom && inputs.Geometries is { Length: > 0 }
                ? ConvertRayTracingGeometries(inputs.Geometries)
                : null;
            fixed (RaytracingGeometryDesc* pGeometries = geometries)
            {
                var nativeInputs = BuildRayTracingInputs(in inputs, pGeometries, geometries?.Length ?? 0);
                RaytracingAccelerationStructurePrebuildInfo info;
                nativeDevice5->GetRaytracingAccelerationStructurePrebuildInfo(&nativeInputs, &info);
                return new AccelerationStructureBuildSizes
                {
                    AccelerationStructureSize = (long)info.ResultDataMaxSizeInBytes,
                    BuildScratchSize = (long)info.ScratchDataSizeInBytes,
                    UpdateScratchSize = (long)info.UpdateScratchDataSizeInBytes,
                };
            }
        }

        internal static RaytracingGeometryDesc[] ConvertRayTracingGeometries(RayTracingGeometryDescription[] geometries)
        {
            var native = new RaytracingGeometryDesc[geometries.Length];
            for (int i = 0; i < geometries.Length; i++)
            {
                ref readonly var src = ref geometries[i];
                var flags = RaytracingGeometryFlags.None;
                if ((src.Flags & RayTracingGeometryFlags.Opaque) != 0)
                    flags |= RaytracingGeometryFlags.Opaque;
                if ((src.Flags & RayTracingGeometryFlags.NoDuplicateAnyHitInvocation) != 0)
                    flags |= RaytracingGeometryFlags.NoDuplicateAnyhitInvocation;

                if (src.Type == RayTracingGeometryType.Triangles)
                {
                    ref readonly var tri = ref src.Triangles;
                    var indexFormat = tri.IndexBuffer is null
                        ? Format.FormatUnknown
                        : tri.IndexFormat == IndexElementSize.Int32 ? Format.FormatR32Uint : Format.FormatR16Uint;
                    native[i] = new RaytracingGeometryDesc
                    {
                        Type = RaytracingGeometryType.Triangles,
                        Flags = flags,
                        Triangles = new RaytracingGeometryTrianglesDesc
                        {
                            Transform3x4 = tri.TransformBuffer is not null ? tri.TransformBuffer.GPUVirtualAddress + (ulong)tri.TransformOffset : 0UL,
                            IndexFormat = indexFormat,
                            VertexFormat = (Format)tri.VertexFormat,
                            IndexCount = (uint)(tri.IndexBuffer is not null ? tri.IndexCount : 0),
                            VertexCount = (uint)tri.VertexCount,
                            IndexBuffer = tri.IndexBuffer is not null ? tri.IndexBuffer.GPUVirtualAddress + (ulong)tri.IndexOffset : 0UL,
                            VertexBuffer = new GpuVirtualAddressAndStride
                            {
                                StartAddress = tri.VertexBuffer.GPUVirtualAddress + (ulong)tri.VertexOffset,
                                StrideInBytes = (ulong)tri.VertexStride,
                            },
                        },
                    };
                }
                else
                {
                    ref readonly var aabbs = ref src.Aabbs;
                    native[i] = new RaytracingGeometryDesc
                    {
                        Type = RaytracingGeometryType.ProceduralPrimitiveAabbs,
                        Flags = flags,
                        AABBs = new RaytracingGeometryAabbsDesc
                        {
                            AABBCount = (ulong)aabbs.Count,
                            AABBs = new GpuVirtualAddressAndStride
                            {
                                StartAddress = aabbs.Buffer.GPUVirtualAddress + (ulong)aabbs.Offset,
                                StrideInBytes = (ulong)aabbs.Stride,
                            },
                        },
                    };
                }
            }
            return native;
        }

        internal static BuildRaytracingAccelerationStructureInputs BuildRayTracingInputs(
            in AccelerationStructureInputs inputs, RaytracingGeometryDesc* pGeometries, int geometryCount, bool isUpdate = false)
        {
            var flags = RaytracingAccelerationStructureBuildFlags.None;
            if ((inputs.Flags & AccelerationStructureBuildFlags.AllowUpdate) != 0)
                flags |= RaytracingAccelerationStructureBuildFlags.AllowUpdate;
            if ((inputs.Flags & AccelerationStructureBuildFlags.AllowCompaction) != 0)
                flags |= RaytracingAccelerationStructureBuildFlags.AllowCompaction;
            if ((inputs.Flags & AccelerationStructureBuildFlags.PreferFastTrace) != 0)
                flags |= RaytracingAccelerationStructureBuildFlags.PreferFastTrace;
            if ((inputs.Flags & AccelerationStructureBuildFlags.PreferFastBuild) != 0)
                flags |= RaytracingAccelerationStructureBuildFlags.PreferFastBuild;
            if ((inputs.Flags & AccelerationStructureBuildFlags.MinimizeMemory) != 0)
                flags |= RaytracingAccelerationStructureBuildFlags.MinimizeMemory;
            if (isUpdate)
                flags |= RaytracingAccelerationStructureBuildFlags.PerformUpdate;

            var native = new BuildRaytracingAccelerationStructureInputs
            {
                Type = inputs.Level == AccelerationStructureLevel.Top
                    ? RaytracingAccelerationStructureType.TopLevel
                    : RaytracingAccelerationStructureType.BottomLevel,
                Flags = flags,
                DescsLayout = ElementsLayout.Array,
            };
            if (inputs.Level == AccelerationStructureLevel.Top)
            {
                native.NumDescs = (uint)inputs.InstanceCount;
                native.InstanceDescs = inputs.InstanceBuffer is not null
                    ? inputs.InstanceBuffer.GPUVirtualAddress + (ulong)inputs.InstanceOffset
                    : 0UL;
            }
            else
            {
                native.NumDescs = (uint)geometryCount;
                native.PGeometryDescs = pGeometries;
            }
            return native;
        }
    }

    public unsafe partial class CommandList
    {
        private unsafe partial void BuildAccelerationStructuresImpl(ReadOnlySpan<AccelerationStructureBuildDescription> builds)
        {
            FlushResourceBarriers();
            for (int i = 0; i < builds.Length; i++)
            {
                ref readonly var build = ref builds[i];
                var isUpdate = build.UpdateSource is not null;
                var geometries = build.Inputs.Level == AccelerationStructureLevel.Bottom && build.Inputs.Geometries is { Length: > 0 }
                    ? GraphicsDevice.ConvertRayTracingGeometries(build.Inputs.Geometries)
                    : null;
                fixed (RaytracingGeometryDesc* pGeometries = geometries)
                {
                    var desc = new BuildRaytracingAccelerationStructureDesc
                    {
                        DestAccelerationStructureData = build.Destination.DeviceAddress,
                        Inputs = GraphicsDevice.BuildRayTracingInputs(in build.Inputs, pGeometries, geometries?.Length ?? 0, isUpdate),
                        SourceAccelerationStructureData = isUpdate ? build.UpdateSource.DeviceAddress : 0UL,
                        ScratchAccelerationStructureData = build.ScratchBuffer.GPUVirtualAddress + (ulong)build.ScratchOffset,
                    };
                    NativeCommandList.BuildRaytracingAccelerationStructure(in desc, 0, (RaytracingAccelerationStructurePostbuildInfoDesc*)null);
                }
            }
        }

        private unsafe partial void CopyAccelerationStructureImpl(AccelerationStructure destination, AccelerationStructure source, AccelerationStructureCopyMode mode)
        {
            FlushResourceBarriers();
            var nativeMode = mode == AccelerationStructureCopyMode.Compact
                ? RaytracingAccelerationStructureCopyMode.Compact
                : RaytracingAccelerationStructureCopyMode.Clone;
            NativeCommandList.CopyRaytracingAccelerationStructure(destination.DeviceAddress, source.DeviceAddress, nativeMode);
        }

        private unsafe partial void WriteAccelerationStructureCompactedSizesImpl(ReadOnlySpan<AccelerationStructure> structures, Buffer destination, int destinationOffset)
        {
            FlushResourceBarriers();
            var addresses = stackalloc ulong[structures.Length];
            for (int i = 0; i < structures.Length; i++)
                addresses[i] = structures[i].DeviceAddress;
            var postbuild = new RaytracingAccelerationStructurePostbuildInfoDesc
            {
                DestBuffer = destination.GPUVirtualAddress + (ulong)destinationOffset,
                InfoType = RaytracingAccelerationStructurePostbuildInfoType.CompactedSize,
            };
            NativeCommandList.EmitRaytracingAccelerationStructurePostbuildInfo(in postbuild, (uint)structures.Length, addresses);
        }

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
