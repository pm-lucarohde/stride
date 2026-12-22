// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Core.Storage;
using Stride.Shaders;
using D3D12Range = Silk.NET.Direct3D12.Range;
using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics
{
    public unsafe partial class AccelerationStructure
    {
        private bool memoryUsageRegistered;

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
            GraphicsDevice.RegisterBufferMemoryUsage(SizeInBytes);
            memoryUsageRegistered = true;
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

        /// <inheritdoc/>
        protected internal override void OnDestroyed(bool immediately = false)
        {
            if (memoryUsageRegistered)
            {
                GraphicsDevice.RegisterBufferMemoryUsage(-SizeInBytes);
                memoryUsageRegistered = false;
            }
            base.OnDestroyed(immediately);
        }
    }

    public unsafe partial class GraphicsDevice
    {
        internal bool HasAccelerationStructures => nativeDevice5 != null && Features.RayTracing != RayTracingSupport.None;

        private unsafe partial AccelerationStructureBuildSizes GetAccelerationStructureBuildSizesImpl(in AccelerationStructureInputs inputs)
        {
            var geometryCount = NativeGeometryCount(in inputs);
            RaytracingGeometryDesc[] rented = null;
            Span<RaytracingGeometryDesc> geometries = geometryCount <= MaxStackGeometries
                ? stackalloc RaytracingGeometryDesc[geometryCount]
                : (rented = ArrayPool<RaytracingGeometryDesc>.Shared.Rent(geometryCount)).AsSpan(0, geometryCount);
            try
            {
                ConvertRayTracingGeometries(inputs.Geometries, geometries);
                fixed (RaytracingGeometryDesc* pGeometries = geometries)
                {
                    var nativeInputs = BuildRayTracingInputs(in inputs, pGeometries, geometryCount);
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
            finally
            {
                if (rented is not null)
                    ArrayPool<RaytracingGeometryDesc>.Shared.Return(rented);
            }
        }

        // Builds and size queries convert their geometries on the stack up to this count, and in a pooled array beyond it
        internal const int MaxStackGeometries = 16;

        internal static int NativeGeometryCount(in AccelerationStructureInputs inputs)
            => inputs.Level == AccelerationStructureLevel.Bottom ? inputs.Geometries?.Length ?? 0 : 0;

        internal static void ConvertRayTracingGeometries(RayTracingGeometryDescription[] geometries, Span<RaytracingGeometryDesc> native)
        {
            for (int i = 0; i < native.Length; i++)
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
                    var hasIndices = tri.IndexCount > 0;
                    var indexFormat = !hasIndices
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
                            IndexCount = (uint)(hasIndices ? tri.IndexCount : 0),
                            VertexCount = (uint)tri.VertexCount,
                            IndexBuffer = hasIndices && tri.IndexBuffer is not null ? tri.IndexBuffer.GPUVirtualAddress + (ulong)tri.IndexOffset : 0UL,
                            VertexBuffer = new GpuVirtualAddressAndStride
                            {
                                StartAddress = tri.VertexBuffer is not null ? tri.VertexBuffer.GPUVirtualAddress + (ulong)tri.VertexOffset : 0UL,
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
                                StartAddress = aabbs.Buffer is not null ? aabbs.Buffer.GPUVirtualAddress + (ulong)aabbs.Offset : 0UL,
                                StrideInBytes = (ulong)aabbs.Stride,
                            },
                        },
                    };
                }
            }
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
            BeginAccelerationStructureCommand();
            var maxGeometryCount = 0;
            foreach (ref readonly var build in builds)
                maxGeometryCount = Math.Max(maxGeometryCount, GraphicsDevice.NativeGeometryCount(in build.Inputs));

            // One buffer for every build of the call, as large as the build with the most geometries
            RaytracingGeometryDesc[] rented = null;
            Span<RaytracingGeometryDesc> geometryBuffer = maxGeometryCount <= GraphicsDevice.MaxStackGeometries
                ? stackalloc RaytracingGeometryDesc[maxGeometryCount]
                : (rented = ArrayPool<RaytracingGeometryDesc>.Shared.Rent(maxGeometryCount)).AsSpan(0, maxGeometryCount);
            try
            {
                foreach (ref readonly var build in builds)
                {
                    var isUpdate = build.UpdateSource is not null;
                    var geometryCount = GraphicsDevice.NativeGeometryCount(in build.Inputs);
                    var geometries = geometryBuffer[..geometryCount];
                    GraphicsDevice.ConvertRayTracingGeometries(build.Inputs.Geometries, geometries);
                    fixed (RaytracingGeometryDesc* pGeometries = geometries)
                    {
                        var desc = new BuildRaytracingAccelerationStructureDesc
                        {
                            DestAccelerationStructureData = build.Destination.DeviceAddress,
                            Inputs = GraphicsDevice.BuildRayTracingInputs(in build.Inputs, pGeometries, geometryCount, isUpdate),
                            SourceAccelerationStructureData = isUpdate ? build.UpdateSource.DeviceAddress : 0UL,
                            ScratchAccelerationStructureData = build.ScratchBuffer.GPUVirtualAddress + (ulong)build.ScratchOffset,
                        };
                        NativeCommandList.BuildRaytracingAccelerationStructure(in desc, 0, (RaytracingAccelerationStructurePostbuildInfoDesc*)null);
                    }
                }
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<RaytracingGeometryDesc>.Shared.Return(rented);
            }
        }

        private unsafe partial void CopyAccelerationStructureImpl(AccelerationStructure destination, AccelerationStructure source, AccelerationStructureCopyMode mode)
        {
            BeginAccelerationStructureCommand();
            var nativeMode = mode == AccelerationStructureCopyMode.Compact
                ? RaytracingAccelerationStructureCopyMode.Compact
                : RaytracingAccelerationStructureCopyMode.Clone;
            NativeCommandList.CopyRaytracingAccelerationStructure(destination.DeviceAddress, source.DeviceAddress, nativeMode);
        }

        private unsafe partial void WriteAccelerationStructureCompactedSizesImpl(ReadOnlySpan<AccelerationStructure> structures, Buffer destination, int destinationOffset)
        {
            // Post-build info goes to a UAV in the default heap: a copy then writes it to any Buffer a copy can write to
            var byteLength = structures.Length * sizeof(ulong);
            if (postbuildInfoBuffer is null || postbuildInfoBuffer.SizeInBytes < byteLength)
            {
                postbuildInfoBuffer?.Dispose();
                postbuildInfoBuffer = Buffer.New(GraphicsDevice, Math.Max(byteLength, 256), BufferFlags.RawBuffer | BufferFlags.UnorderedAccess, GraphicsResourceUsage.Default);
                postbuildInfoBuffer.Name = "Acceleration structure post-build info";
            }
            var scratch = postbuildInfoBuffer.NativeResource.Handle;

            ResourceBarrierTransition(destination, BarrierLayout.CopyDest);
            BeginAccelerationStructureCommand();
            EnhancedBarriers.BufferBarrier(NativeCommandList.Handle, scratch,
                                           D3D12BarrierSync.Copy, D3D12BarrierSync.EmitRaytracingAccelerationStructurePostbuildInfo,
                                           D3D12BarrierAccess.CopySource, D3D12BarrierAccess.UnorderedAccess);
            const int MaxStackStructures = 64;
            ulong[] rentedAddresses = null;
            Span<ulong> addresses = structures.Length <= MaxStackStructures
                ? stackalloc ulong[structures.Length]
                : (rentedAddresses = ArrayPool<ulong>.Shared.Rent(structures.Length)).AsSpan(0, structures.Length);
            try
            {
                for (int i = 0; i < structures.Length; i++)
                    addresses[i] = structures[i].DeviceAddress;
                var postbuild = new RaytracingAccelerationStructurePostbuildInfoDesc
                {
                    DestBuffer = postbuildInfoBuffer.GPUVirtualAddress,
                    InfoType = RaytracingAccelerationStructurePostbuildInfoType.CompactedSize,
                };
                fixed (ulong* pAddresses = addresses)
                    NativeCommandList.EmitRaytracingAccelerationStructurePostbuildInfo(in postbuild, (uint)structures.Length, pAddresses);
            }
            finally
            {
                if (rentedAddresses is not null)
                    ArrayPool<ulong>.Shared.Return(rentedAddresses);
            }
            // All instead of the emit stage: a translation layer to Vulkan writes the info with a copy, which that stage misses
            EnhancedBarriers.BufferBarrier(NativeCommandList.Handle, scratch,
                                           D3D12BarrierSync.All, D3D12BarrierSync.Copy,
                                           D3D12BarrierAccess.UnorderedAccess, D3D12BarrierAccess.CopySource);
            NativeCommandList.CopyBufferRegion(destination.NativeResource, (ulong)destinationOffset,
                                               postbuildInfoBuffer.NativeResource, 0, (ulong)byteLength);
            if (destination.Usage == GraphicsResourceUsage.Staging)
            {
                // Fence for host access
                destination.CommandListFenceValue = null;
                destination.UpdatingCommandList = this;
                OpenCommandList.StagingResources.Add(destination);
            }
        }

        private unsafe partial void GlobalBarrierImpl(BarrierSync syncBefore, BarrierAccess accessBefore, BarrierSync syncAfter, BarrierAccess accessAfter)
        {
            FlushResourceBarriers();
            var nativeSyncBefore = BarrierMapping.ToEnhancedSync(syncBefore, accessBefore);
            var nativeSyncAfter = BarrierMapping.ToEnhancedSync(syncAfter, accessAfter);
            var nativeAccessBefore = nativeSyncBefore == D3D12BarrierSync.None ? D3D12BarrierAccess.NoAccess : BarrierMapping.ToEnhancedAccess(accessBefore);
            var nativeAccessAfter = nativeSyncAfter == D3D12BarrierSync.None ? D3D12BarrierAccess.NoAccess : BarrierMapping.ToEnhancedAccess(accessAfter);
            EnhancedBarriers.GlobalBarrier(NativeCommandList.Handle, nativeSyncBefore, nativeSyncAfter, nativeAccessBefore, nativeAccessAfter);
        }

        // Orders an acceleration structure command after earlier builds, copies (such as an upload of its inputs), scratch writes
        // and shader reads; a build reads its vertex, index and instance inputs as shader resources
        private void BeginAccelerationStructureCommand()
        {
            FlushResourceBarriers();
            EnhancedBarriers.GlobalBarrier(
                NativeCommandList.Handle,
                D3D12BarrierSync.BuildRaytracingAccelerationStructure | D3D12BarrierSync.CopyRaytracingAccelerationStructure | D3D12BarrierSync.AllShading | D3D12BarrierSync.Copy,
                D3D12BarrierSync.BuildRaytracingAccelerationStructure | D3D12BarrierSync.CopyRaytracingAccelerationStructure | D3D12BarrierSync.EmitRaytracingAccelerationStructurePostbuildInfo,
                D3D12BarrierAccess.RaytracingAccelerationStructureWrite | D3D12BarrierAccess.UnorderedAccess | D3D12BarrierAccess.CopyDest,
                D3D12BarrierAccess.RaytracingAccelerationStructureRead | D3D12BarrierAccess.RaytracingAccelerationStructureWrite | D3D12BarrierAccess.UnorderedAccess
                    | D3D12BarrierAccess.ShaderResource);
        }

        private partial void SetRayTracingPipelineStateImpl(RayTracingPipelineState pipelineState)
        {
            boundRayTracingPipelineState = pipelineState;
            boundPipelineState = null;
            boundDescriptorSets = null;
            NativeCommandList.SetPipelineState1(pipelineState.NativeStateObject);
            NativeCommandList.SetComputeRootSignature(pipelineState.RootSignature);
            BindBindlessTables(pipelineState.BindlessTexturesRootParam, pipelineState.BindlessBuffersRootParam, isCompute: true);
        }

        private void PrepareDispatchRays(ShaderBindingTable shaderBindingTable)
        {
            if (boundRayTracingPipelineState is null)
                throw new InvalidOperationException("DispatchRays requires a bound RayTracingPipelineState.");
            ObjectDisposedException.ThrowIf(boundRayTracingPipelineState.LifetimeState == GraphicsResourceLifetimeState.Destroyed
                                            || boundRayTracingPipelineState.NativeStateObject.IsNull(), boundRayTracingPipelineState);
            if (shaderBindingTable.PipelineState != boundRayTracingPipelineState)
                throw new ArgumentException("The ShaderBindingTable was created for a different RayTracingPipelineState.", nameof(shaderBindingTable));

            RestoreVoidedDescriptorTables();
            FlushResourceBarriers();
        }

        private unsafe partial void DispatchRaysImpl(ShaderBindingTable shaderBindingTable, int width, int height, int depth)
        {
            PrepareDispatchRays(shaderBindingTable);
            var desc = new DispatchRaysDesc
            {
                RayGenerationShaderRecord = shaderBindingTable.RayGenerationRecord,
                MissShaderTable = shaderBindingTable.MissTable,
                HitGroupTable = shaderBindingTable.HitGroupTable,
                CallableShaderTable = shaderBindingTable.CallableTable,
                Width = (uint)width,
                Height = (uint)height,
                Depth = (uint)depth,
            };
            NativeCommandList.DispatchRays(in desc);
        }

        private unsafe partial void DispatchRaysIndirectImpl(ShaderBindingTable shaderBindingTable, Buffer indirectArgumentsBuffer, int offsetInBytes)
        {
            if (GraphicsDevice.DispatchRaysCommandSignature.IsNull())
                throw new NotSupportedException("Indirect DispatchRays requires DXR Tier 1.1 on this device.");

            PrepareDispatchRays(shaderBindingTable);
            // Each command list fills its own DispatchRaysDesc: the table addresses from the table's template, the size from the caller
            var firstUse = dispatchRaysArguments is null;
            dispatchRaysArguments ??= Buffer.New(GraphicsDevice, 256, BufferFlags.RawBuffer | BufferFlags.UnorderedAccess, GraphicsResourceUsage.Default);
            var desc = dispatchRaysArguments.NativeResource;
            var arguments = indirectArgumentsBuffer.NativeResource;
            var dimensionsOffset = (ulong)ShaderBindingTable.IndirectDimensionsOffset;

            EnhancedBarriers.BufferBarrier(NativeCommandList.Handle, desc.Handle,
                                           firstUse ? D3D12BarrierSync.None : D3D12BarrierSync.ExecuteIndirect, D3D12BarrierSync.Copy,
                                           firstUse ? D3D12BarrierAccess.NoAccess : D3D12BarrierAccess.IndirectArgument, D3D12BarrierAccess.CopyDest);
            // The caller left its buffer as an indirect argument, which the copy reads as a source in between
            EnhancedBarriers.BufferBarrier(NativeCommandList.Handle, arguments.Handle,
                                           D3D12BarrierSync.ExecuteIndirect, D3D12BarrierSync.Copy,
                                           D3D12BarrierAccess.IndirectArgument, D3D12BarrierAccess.CopySource);
            NativeCommandList.CopyBufferRegion(desc, 0, shaderBindingTable.IndirectTemplate, 0, dimensionsOffset);
            NativeCommandList.CopyBufferRegion(desc, dimensionsOffset, arguments, (ulong)offsetInBytes, 12);
            EnhancedBarriers.BufferBarrier(NativeCommandList.Handle, desc.Handle,
                                           D3D12BarrierSync.Copy, D3D12BarrierSync.ExecuteIndirect,
                                           D3D12BarrierAccess.CopyDest, D3D12BarrierAccess.IndirectArgument);
            EnhancedBarriers.BufferBarrier(NativeCommandList.Handle, arguments.Handle,
                                           D3D12BarrierSync.Copy, D3D12BarrierSync.ExecuteIndirect,
                                           D3D12BarrierAccess.CopySource, D3D12BarrierAccess.IndirectArgument);
            NativeCommandList.ExecuteIndirect(GraphicsDevice.DispatchRaysCommandSignature, 1, desc, 0, (ID3D12Resource*)null, 0);
        }
    }

    public unsafe partial class RayTracingPipelineState
    {
        internal const int ShaderIdentifierSize = 32;

        private ID3D12StateObject* nativeStateObject;
        private ID3D12RootSignature* nativeRootSignature;
        private ID3D12RootSignature* nativeLocalRootSignature;
        private int[] srvBindCountPerLayout;
        private int[] samplerBindCountPerLayout;

        internal ComPtr<ID3D12StateObject> NativeStateObject => ToComPtr(nativeStateObject);
        internal ComPtr<ID3D12RootSignature> RootSignature => ToComPtr(nativeRootSignature);
        internal ReadOnlySpan<int> SrvBindCountPerLayout => srvBindCountPerLayout;
        internal ReadOnlySpan<int> SamplerBindCountPerLayout => samplerBindCountPerLayout;
        internal int BindlessTexturesRootParam { get; private set; } = -1;
        internal int BindlessBuffersRootParam { get; private set; } = -1;
        internal byte[] ShaderHandles { get; private set; }

        private unsafe partial void InitializeImpl(in RayTracingPipelineStateDescription description)
        {
            var rootSig = PipelineState.BuildRootSignature(
                GraphicsDevice, description.EffectBytecode, description.RootSignature, allowInputAssembler: false,
                out srvBindCountPerLayout, out samplerBindCountPerLayout,
                out var bindlessTexParam, out var bindlessBufParam);
            nativeRootSignature = rootSig;
            BindlessTexturesRootParam = bindlessTexParam;
            BindlessBuffersRootParam = bindlessBufParam;

            var nativeAllocations = new List<nint>();
            nint AllocWide(string text)
            {
                if (string.IsNullOrEmpty(text))
                    return 0;
                var ptr = Marshal.StringToHGlobalUni(text);
                nativeAllocations.Add(ptr);
                return ptr;
            }

            try
            {
                var shaderRecordSize = description.MaxShaderRecordSize;
                if (shaderRecordSize > 0)
                    nativeLocalRootSignature = CreateShaderRecordLocalRootSignature(GraphicsDevice, shaderRecordSize);

                // The effect compiler writes one DXIL library per ray tracing shader, each exporting that shader only
                var libraries = new List<byte[]>();
                var libraryIds = new HashSet<ObjectId>();
                foreach (var stage in description.EffectBytecode.Stages)
                {
                    if (libraryIds.Add(stage.Id))
                        libraries.Add(stage.Data);
                }
                var hitGroupIndices = new List<int>();
                var groupExportNames = new string[description.ShaderGroups.Length];
                for (int i = 0; i < description.ShaderGroups.Length; i++)
                {
                    ref readonly var g = ref description.ShaderGroups[i];
                    if (g.Type == RayTracingShaderGroupType.General)
                    {
                        groupExportNames[i] = g.GeneralShader;
                    }
                    else
                    {
                        groupExportNames[i] = $"__stride_hitgroup_{i}";
                        hitGroupIndices.Add(i);
                    }
                }
                var hitGroupDescs = new HitGroupDesc[hitGroupIndices.Count];
                for (int h = 0; h < hitGroupIndices.Count; h++)
                {
                    var groupIndex = hitGroupIndices[h];
                    ref readonly var g = ref description.ShaderGroups[groupIndex];
                    hitGroupDescs[h] = new HitGroupDesc
                    {
                        HitGroupExport = (char*)AllocWide(groupExportNames[groupIndex]),
                        Type = g.Type == RayTracingShaderGroupType.ProceduralHitGroup ? HitGroupType.ProceduralPrimitive : HitGroupType.Triangles,
                        ClosestHitShaderImport = (char*)AllocWide(g.ClosestHitShader),
                        AnyHitShaderImport = (char*)AllocWide(g.AnyHitShader),
                        IntersectionShaderImport = (char*)AllocWide(g.IntersectionShader),
                    };
                }

                var dxilLibraries = new DxilLibraryDesc[libraries.Count];
                for (int l = 0; l < libraries.Count; l++)
                {
                    var library = libraries[l];
                    var pLibrary = Marshal.AllocHGlobal(library.Length);
                    nativeAllocations.Add(pLibrary);
                    Marshal.Copy(library, 0, pLibrary, library.Length);
                    dxilLibraries[l] = new DxilLibraryDesc
                    {
                        DXILLibrary = new Silk.NET.Direct3D12.ShaderBytecode
                        {
                            PShaderBytecode = (void*)pLibrary,
                            BytecodeLength = (nuint)library.Length,
                        },
                        NumExports = 0,
                        PExports = null,
                    };
                }

                fixed (DxilLibraryDesc* pLibraries = dxilLibraries)
                fixed (HitGroupDesc* pHitGroups = hitGroupDescs)
                {
                    var shaderConfig = new RaytracingShaderConfig
                    {
                        MaxPayloadSizeInBytes = (uint)Math.Max(MaxPayloadSize, 4),
                        MaxAttributeSizeInBytes = (uint)Math.Max(MaxAttributeSize, 8),
                    };
                    var pipelineConfig = new RaytracingPipelineConfig
                    {
                        MaxTraceRecursionDepth = (uint)MaxRayRecursionDepth,
                    };
                    var globalRootSig = new GlobalRootSignature
                    {
                        PGlobalRootSignature = nativeRootSignature,
                    };
                    var localRootSig = new LocalRootSignature
                    {
                        PLocalRootSignature = nativeLocalRootSignature,
                    };

                    var subobjectCount = dxilLibraries.Length + 3 + hitGroupDescs.Length + (nativeLocalRootSignature != null ? 1 : 0);
                    var subobjects = stackalloc StateSubobject[subobjectCount];
                    int s = 0;
                    for (int l = 0; l < dxilLibraries.Length; l++)
                        subobjects[s++] = new StateSubobject { Type = StateSubobjectType.DxilLibrary, PDesc = &pLibraries[l] };
                    for (int h = 0; h < hitGroupDescs.Length; h++)
                        subobjects[s++] = new StateSubobject { Type = StateSubobjectType.HitGroup, PDesc = &pHitGroups[h] };
                    subobjects[s++] = new StateSubobject { Type = StateSubobjectType.RaytracingShaderConfig, PDesc = &shaderConfig };
                    subobjects[s++] = new StateSubobject { Type = StateSubobjectType.RaytracingPipelineConfig, PDesc = &pipelineConfig };
                    subobjects[s++] = new StateSubobject { Type = StateSubobjectType.GlobalRootSignature, PDesc = &globalRootSig };
                    if (nativeLocalRootSignature != null)
                        subobjects[s++] = new StateSubobject { Type = StateSubobjectType.LocalRootSignature, PDesc = &localRootSig };

                    var stateObjectDesc = new StateObjectDesc
                    {
                        Type = StateObjectType.RaytracingPipeline,
                        NumSubobjects = (uint)subobjectCount,
                        PSubobjects = subobjects,
                    };
                    HResult result = GraphicsDevice.NativeDevice5.CreateStateObject(in stateObjectDesc, out ComPtr<ID3D12StateObject> stateObject);
                    if (result.IsFailure)
                        result.Throw();
                    nativeStateObject = stateObject;
                }

                HResult propsHr = nativeStateObject->QueryInterface(out ComPtr<ID3D12StateObjectProperties> props);
                if (propsHr.IsFailure)
                    propsHr.Throw();
                try
                {
                    ShaderHandles = new byte[ShaderGroupCount * ShaderIdentifierSize];
                    for (int i = 0; i < ShaderGroupCount; i++)
                    {
                        void* idPtr = props.GetShaderIdentifier(groupExportNames[i]);
                        if (idPtr is null)
                            throw new InvalidOperationException($"Ray tracing shader export '{groupExportNames[i]}' was not found in the DXR state object.");
                        new ReadOnlySpan<byte>(idPtr, ShaderIdentifierSize).CopyTo(ShaderHandles.AsSpan(i * ShaderIdentifierSize, ShaderIdentifierSize));
                    }
                }
                finally
                {
                    props.Dispose();
                }
            }
            catch
            {
                OnDestroyed(immediately: true);
                throw;
            }
            finally
            {
                foreach (var ptr in nativeAllocations)
                    Marshal.FreeHGlobal(ptr);
            }
        }

        protected internal override void OnDestroyed(bool immediately = false)
        {
            if (immediately)
            {
                SafeRelease(ref nativeStateObject);
                SafeRelease(ref nativeRootSignature);
                SafeRelease(ref nativeLocalRootSignature);
            }
            else
            {
                if (nativeStateObject is not null)
                    GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.FrameFence.NextFenceValue, ToComPtr(nativeStateObject));
                if (nativeRootSignature is not null)
                    GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.FrameFence.NextFenceValue, ToComPtr(nativeRootSignature));
                if (nativeLocalRootSignature is not null)
                    GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.FrameFence.NextFenceValue, ToComPtr(nativeLocalRootSignature));
                nativeStateObject = null;
                nativeRootSignature = null;
                nativeLocalRootSignature = null;
            }
            base.OnDestroyed(immediately);
        }

        // Binds inline SBT record bytes right after the 32-byte shader identifier to cbuffer register(b0, space30),
        // where the effect compiler puts the shader record (SpirvTranslator.ShaderRecordRegisterSpace)
        private static ComPtr<ID3D12RootSignature> CreateShaderRecordLocalRootSignature(GraphicsDevice device, int byteSize)
        {
            var rootParam = new RootParameter1
            {
                ParameterType = RootParameterType.Type32BitConstants,
                ShaderVisibility = ShaderVisibility.All,
                Constants = new RootConstants
                {
                    ShaderRegister = 0,
                    RegisterSpace = 30,
                    Num32BitValues = (uint)((byteSize + 3) / 4),
                },
            };
            var desc = new RootSignatureDesc1
            {
                Flags = RootSignatureFlags.LocalRootSignature,
                NumParameters = 1,
                PParameters = &rootParam,
            };
            var versioned = new VersionedRootSignatureDesc(D3DRootSignatureVersion.Version11, desc11: desc);
            using ComPtr<ID3D10Blob> bytes = default;
            using ComPtr<ID3D10Blob> errors = default;
            HResult hr = device.NativeDevice.QueryInterface(out ComPtr<ID3D12DeviceConfiguration> config);
            if (hr.IsSuccess)
            {
                using (config)
                    hr = config.SerializeVersionedRootSignature(in versioned, ref bytes.GetPinnableReference(), ref errors.GetPinnableReference());
            }
            else
            {
                hr = D3D12.GetApi().SerializeVersionedRootSignature(in versioned, ref bytes.GetPinnableReference(), ref errors.GetPinnableReference());
            }
            if (hr.IsFailure)
                hr.Throw();
            hr = device.NativeDevice.CreateRootSignature(0, bytes.GetBufferPointer(), bytes.GetBufferSize(), out ComPtr<ID3D12RootSignature> localSig);
            if (hr.IsFailure)
                hr.Throw();
            return localSig;
        }
    }

    public unsafe partial class ShaderBindingTable
    {
        private const int RecordAlignment = 32;
        private const int TableAlignment = 64;
        internal static readonly int IndirectDimensionsOffset = (int)Marshal.OffsetOf<DispatchRaysDesc>(nameof(DispatchRaysDesc.Width));

        private ID3D12Resource* indirectTemplate;

        internal GpuVirtualAddressRange RayGenerationRecord { get; private set; }
        internal GpuVirtualAddressRangeAndStride MissTable { get; private set; }
        internal GpuVirtualAddressRangeAndStride HitGroupTable { get; private set; }
        internal GpuVirtualAddressRangeAndStride CallableTable { get; private set; }
        /// <summary>A DispatchRaysDesc with the addresses of the table, which command lists only read.</summary>
        internal ID3D12Resource* IndirectTemplate => indirectTemplate;

        private unsafe partial void InitializeImpl(in ShaderBindingTableDescription description)
        {
            // The local root signature of the shader record applies to every shader: each record has room for its arguments
            var handleSize = RayTracingPipelineState.ShaderIdentifierSize;
            var recordStride = MathUtil.AlignUp(handleSize + PipelineState.MaxShaderRecordSize, RecordAlignment);
            var rayGenStride = recordStride;
            var missStride = recordStride;
            var hitStride = recordStride;
            var callableStride = recordStride;

            var rayGenOffset = 0;
            var missOffset = MathUtil.AlignUp(rayGenOffset + rayGenStride, TableAlignment);
            var missSize = missStride * (description.MissRecords?.Length ?? 0);
            var hitOffset = MathUtil.AlignUp(missOffset + missSize, TableAlignment);
            var hitSize = hitStride * (description.HitGroupRecords?.Length ?? 0);
            var callableOffset = MathUtil.AlignUp(hitOffset + hitSize, TableAlignment);
            var callableSize = callableStride * (description.CallableRecords?.Length ?? 0);
            var totalSize = Math.Max(callableOffset + callableSize, TableAlignment);

            var heap = new HeapProperties { Type = HeapType.Upload };
            var desc = new ResourceDesc
            {
                Dimension = ResourceDimension.Buffer,
                Alignment = D3D12.DefaultResourcePlacementAlignment,
                Width = (ulong)MathUtil.AlignUp(totalSize, D3D12.DefaultResourcePlacementAlignment),
                Height = 1,
                DepthOrArraySize = 1,
                MipLevels = 1,
                Format = Format.FormatUnknown,
                SampleDesc = { Count = 1, Quality = 0 },
                Layout = TextureLayout.LayoutRowMajor,
                Flags = ResourceFlags.None,
            };
            HResult result = GraphicsDevice.NativeDevice.CreateCommittedResource(
                in heap, HeapFlags.None, in desc, ResourceStates.GenericRead, pOptimizedClearValue: null,
                out ComPtr<ID3D12Resource> resource);
            if (result.IsFailure)
                result.Throw();

            void* mapped = null;
            result = resource.Map(0, ref Unsafe.NullRef<D3D12Range>(), ref mapped);
            if (result.IsFailure)
            {
                resource.Dispose();
                result.Throw();
            }
            var dst = new Span<byte>(mapped, totalSize);
            dst.Clear();
            WriteRecord(dst, rayGenOffset, in description.RayGeneration, PipelineState.ShaderHandles, handleSize);
            WriteSection(dst, missOffset, missStride, description.MissRecords, PipelineState.ShaderHandles, handleSize);
            WriteSection(dst, hitOffset, hitStride, description.HitGroupRecords, PipelineState.ShaderHandles, handleSize);
            WriteSection(dst, callableOffset, callableStride, description.CallableRecords, PipelineState.ShaderHandles, handleSize);
            resource.Unmap(0, ref Unsafe.NullRef<D3D12Range>());

            SetNativeDeviceChild(resource.AsDeviceChild());
            var baseAddr = resource.GetGPUVirtualAddress();
            RayGenerationRecord = new GpuVirtualAddressRange { StartAddress = baseAddr + (ulong)rayGenOffset, SizeInBytes = (ulong)rayGenStride };
            MissTable = missSize > 0 ? new GpuVirtualAddressRangeAndStride { StartAddress = baseAddr + (ulong)missOffset, SizeInBytes = (ulong)missSize, StrideInBytes = (ulong)missStride } : default;
            HitGroupTable = hitSize > 0 ? new GpuVirtualAddressRangeAndStride { StartAddress = baseAddr + (ulong)hitOffset, SizeInBytes = (ulong)hitSize, StrideInBytes = (ulong)hitStride } : default;
            CallableTable = callableSize > 0 ? new GpuVirtualAddressRangeAndStride { StartAddress = baseAddr + (ulong)callableOffset, SizeInBytes = (ulong)callableSize, StrideInBytes = (ulong)callableStride } : default;

            if (GraphicsDevice.DispatchRaysCommandSignature.IsNotNull())
                CreateIndirectTemplate();
        }

        private void CreateIndirectTemplate()
        {
            var defaultHeap = new HeapProperties { Type = HeapType.Default };
            var desc = new ResourceDesc
            {
                Dimension = ResourceDimension.Buffer,
                Alignment = D3D12.DefaultResourcePlacementAlignment,
                Width = (ulong)MathUtil.AlignUp(sizeof(DispatchRaysDesc), D3D12.DefaultResourcePlacementAlignment),
                Height = 1,
                DepthOrArraySize = 1,
                MipLevels = 1,
                Format = Format.FormatUnknown,
                SampleDesc = { Count = 1, Quality = 0 },
                Layout = TextureLayout.LayoutRowMajor,
                Flags = ResourceFlags.None,
            };
            HResult hr = GraphicsDevice.NativeDevice.CreateCommittedResource(
                in defaultHeap, HeapFlags.None, in desc, ResourceStates.Common, pOptimizedClearValue: null,
                out ComPtr<ID3D12Resource> buffer);
            if (hr.IsFailure)
                hr.Throw();

            try
            {
                var template = new DispatchRaysDesc
                {
                    RayGenerationShaderRecord = RayGenerationRecord,
                    MissShaderTable = MissTable,
                    HitGroupTable = HitGroupTable,
                    CallableShaderTable = CallableTable,
                    Width = 1,
                    Height = 1,
                    Depth = 1,
                };
                var uploadPtr = GraphicsDevice.AllocateUploadBuffer(sizeof(DispatchRaysDesc), out var uploadRes, out var uploadOff, out var lease);
                try
                {
                    *(DispatchRaysDesc*)uploadPtr = template;
                    lock (GraphicsDevice.NativeCopyCommandListLock)
                    {
                        GraphicsDevice.ResetCopyCommandList();
                        GraphicsDevice.NativeCopyCommandList.CopyBufferRegion(buffer, 0, uploadRes, (ulong)uploadOff, (ulong)sizeof(DispatchRaysDesc));
                        hr = GraphicsDevice.NativeCopyCommandList.Close();
                        if (hr.IsFailure)
                            hr.Throw();
                        GraphicsDevice.ExecuteAndWaitCopyQueueGPU();
                    }
                }
                finally
                {
                    GraphicsDevice.ReleaseUploadBuffer(lease);
                }
                indirectTemplate = buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        protected internal override void OnDestroyed(bool immediately = false)
        {
            if (immediately)
            {
                SafeRelease(ref indirectTemplate);
            }
            else if (indirectTemplate is not null)
            {
                GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.FrameFence.NextFenceValue, ToComPtr(indirectTemplate));
                indirectTemplate = null;
            }
            base.OnDestroyed(immediately);
        }

        private static void WriteSection(Span<byte> dst, int offset, int stride, ShaderBindingTableRecord[] records, byte[] handles, int handleSize)
        {
            if (records is null)
                return;
            for (int i = 0; i < records.Length; i++)
                WriteRecord(dst, offset + i * stride, in records[i], handles, handleSize);
        }

        private static void WriteRecord(Span<byte> dst, int offset, in ShaderBindingTableRecord record, byte[] handles, int handleSize)
        {
            handles.AsSpan(record.GroupIndex * handleSize, handleSize).CopyTo(dst.Slice(offset, handleSize));
            if (!record.InlineData.IsEmpty)
                record.InlineData.Span.CopyTo(dst.Slice(offset + handleSize, record.InlineData.Length));
        }
    }
}

#endif
