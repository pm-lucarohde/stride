// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.Materials;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing;

/// <summary>Keeps the top-level acceleration structure of the models of a scene and the tables its hits are shaded from.</summary>
/// <remarks>Bottom-level structures are cached per mesh; the top level and the tables are rebuilt each frame.</remarks>
internal sealed class RayTracingScene : IDisposable
{
    private const int FramesBeforeRelease = 120;
    private const AccelerationStructureBuildFlags BottomLevelFlags = AccelerationStructureBuildFlags.PreferFastTrace | AccelerationStructureBuildFlags.AllowCompaction;
    private const int TableStride = 16;
    private static readonly Color4 FallbackAlbedo = new(0.5f, 0.5f, 0.5f, 1);
    private static readonly Logger Log = GlobalLogger.GetLogger(nameof(RayTracingScene));

    private readonly GraphicsDevice device;
    private readonly Dictionary<MeshDraw, Geometry> geometries = [];
    private readonly Dictionary<MaterialPass, SceneMaterial> materials = [];
    private readonly Dictionary<GraphicsResource, BindlessEntry> bindlessEntries = [];
    private readonly HashSet<MeshDraw> unsupportedDraws = [];
    private readonly Slots geometrySlots = new();
    private readonly Slots materialSlots = new();
    private readonly List<RayTracingInstance> instances = [];
    private readonly List<RayTracingInstanceData> instanceData = [];
    private readonly List<Geometry> pendingBuilds = [];
    private readonly List<AccelerationStructureBuildDescription> builds = [];
    private readonly List<AccelerationStructure> builtStructures = [];
    private readonly List<CompactedSizes> pendingCompactions = [];
    private readonly List<MeshDraw> releasedDraws = [];
    private readonly List<MaterialPass> releasedMaterials = [];
    private RayTracingGeometryData[] geometryTable = new RayTracingGeometryData[16];
    private RayTracingMaterialData[] materialTable = new RayTracingMaterialData[16];

    private Buffer instanceBuffer, instanceTableBuffer, geometryTableBuffer, materialTableBuffer;
    private Buffer bottomLevelScratch, topLevelScratch;
    private AccelerationStructure topLevel;
    private int instanceCapacity;
    private int lastFrame = -1;

    public RayTracingScene(GraphicsDevice device)
    {
        this.device = device;
    }

    /// <summary>Gets the top-level structure of the last <see cref="Update"/>.</summary>
    public AccelerationStructure TopLevel => topLevel;

    /// <summary>Gets the number of instances in <see cref="TopLevel"/>.</summary>
    public int InstanceCount => instances.Count;

    /// <summary>Gets the number of cached bottom-level structures, how many are compacted and how many wait for their compacted size.</summary>
    /// <remarks>A structure whose compacted size is not smaller stays as built.</remarks>
    internal (int Total, int Compacted, int Waiting) BottomLevelCount
    {
        get
        {
            int compacted = 0, waiting = 0;
            foreach (var geometry in geometries.Values)
                compacted += geometry.IsCompacted ? 1 : 0;
            foreach (var pending in pendingCompactions)
                waiting += pending.Structures.Length;
            return (geometries.Count, compacted, waiting);
        }
    }

    /// <summary>Gets or sets the smallest bounding radius over view distance of a mesh in the scene; smaller meshes are left out.</summary>
    public float MinimumAngularSize { get; set; } = 0.01f;

    /// <summary>Checks that <paramref name="device"/> can trace rays inline and read the bindless tables the scene needs.</summary>
    public static bool IsSupported(GraphicsDevice device, out string reason)
    {
        var features = device.Features;
        reason = (features.RayTracing & RayTracingSupport.Inline) == 0 ? "the device cannot trace rays inline"
            : features.BindlessTier < BindlessTier.NonUniform ? "the device cannot index bindless tables non-uniformly"
            : null;
        return reason is null;
    }

    /// <summary>Builds the structures and tables of the enabled meshes of <paramref name="renderModels"/>, once per frame.</summary>
    /// <remarks>Commands recorded after it can trace <see cref="TopLevel"/> from compute shaders.</remarks>
    public void Update(CommandList commandList, IEnumerable<RenderModel> renderModels, Vector3 viewPosition, int frame)
    {
        if (frame == lastFrame)
            return;
        lastFrame = frame;

        // Instances take the address of their bottom level, so compaction swaps the structures first
        var bottomLevelsChanged = CompactBottomLevels(commandList);
        instances.Clear();
        instanceData.Clear();
        foreach (var renderModel in renderModels)
            AddModel(renderModel, viewPosition, frame);
        ReleaseUnused(frame);

        // The previous frame traced the top level and built into the same scratch memory
        commandList.GlobalBarrier(BarrierSync.ComputeShader | BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite,
                                  BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureRead | BarrierAccess.AccelerationStructureWrite);
        bottomLevelsChanged |= BuildBottomLevels(commandList);
        if (bottomLevelsChanged)
        {
            commandList.GlobalBarrier(BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite,
                                      BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureRead);
        }
        UploadTables(commandList);
        BuildTopLevel(commandList);
        commandList.GlobalBarrier(BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite,
                                  BarrierSync.ComputeShader, BarrierAccess.AccelerationStructureRead);
    }

    /// <summary>Sets the structure, tables and sampler that <c>RayTracingSceneBase</c> reads.</summary>
    public void SetParameters(ParameterCollection parameters)
    {
        parameters.Set(RayTracingSceneBaseKeys.Scene, topLevel);
        parameters.Set(RayTracingSceneBaseKeys.SceneInstances, instanceTableBuffer);
        parameters.Set(RayTracingSceneBaseKeys.SceneGeometries, geometryTableBuffer);
        parameters.Set(RayTracingSceneBaseKeys.SceneMaterials, materialTableBuffer);
        parameters.Set(RayTracingSceneBaseKeys.SceneSampler, device.SamplerStates.LinearWrap);
    }

    public void Dispose()
    {
        foreach (var geometry in geometries.Values)
            ReleaseGeometry(geometry);
        geometries.Clear();
        foreach (var pending in pendingCompactions)
            pending.Staging.Dispose();
        pendingCompactions.Clear();
        foreach (var material in materials.Values)
            ReleaseTexture(material.AlbedoTexture);
        materials.Clear();
        topLevel?.Dispose();
        instanceBuffer?.Dispose();
        instanceTableBuffer?.Dispose();
        geometryTableBuffer?.Dispose();
        materialTableBuffer?.Dispose();
        bottomLevelScratch?.Dispose();
        topLevelScratch?.Dispose();
    }

    private void AddModel(RenderModel renderModel, Vector3 viewPosition, int frame)
    {
        if (renderModel.Meshes is null || renderModel.Materials is null)
            return;

        // A mesh with several material passes has one render mesh per pass: the first one shades the hits
        foreach (var materialInfo in renderModel.Materials)
        {
            if (materialInfo.MeshCount == 0)
                continue;
            var renderMesh = renderModel.Meshes[materialInfo.MeshStartIndex];
            var materialPass = renderMesh.MaterialPass;
            if (!renderMesh.Enabled || renderMesh.Mesh?.Draw is not { } draw || materialPass is null || materialPass.HasTransparency)
                continue;
            // Skinned meshes need their deformed vertices
            if (renderMesh.Mesh.Skinning is not null)
                continue;

            var bounds = renderMesh.BoundingBox;
            var distance = Vector3.Distance(bounds.Center, viewPosition);
            if (distance > 0 && bounds.Extent.Length() < MinimumAngularSize * distance)
                continue;

            if (GetGeometry(draw, renderMesh.Mesh.Name, frame) is not { } geometry)
                continue;
            var material = GetMaterial(materialPass, frame);

            var mask = (byte)(1 << Math.Min((int)renderMesh.RenderGroup, 7));
            instances.Add(new RayTracingInstance(renderMesh.World, geometry.BottomLevel, (uint)instanceData.Count, mask));
            instanceData.Add(new RayTracingInstanceData { Geometry = (uint)geometry.Slot, Material = (uint)material.Slot });
        }
    }

    private Geometry GetGeometry(MeshDraw draw, string name, int frame)
    {
        if (geometries.TryGetValue(draw, out var geometry))
        {
            if (geometry.Matches(draw))
            {
                geometry.LastUsedFrame = frame;
                return geometry;
            }
            // The mesh draw got new buffers or a new range
            ReleaseGeometry(geometry);
            geometries.Remove(draw);
        }
        else if (unsupportedDraws.Contains(draw))
        {
            return null;
        }

        geometry = CreateGeometry(draw, name);
        if (geometry is null)
        {
            unsupportedDraws.Add(draw);
            return null;
        }
        geometry.LastUsedFrame = frame;
        geometries.Add(draw, geometry);
        pendingBuilds.Add(geometry);
        return geometry;
    }

    private Geometry CreateGeometry(MeshDraw draw, string name)
    {
        var position = FindElement(draw, "POSITION");
        string problem = draw.PrimitiveType != PrimitiveType.TriangleList ? $"its primitive type is {draw.PrimitiveType}, not TriangleList"
            : position.Buffer is null ? "it has no POSITION element"
            : position.Format != PixelFormat.R32G32B32_Float ? $"its positions are {position.Format}, not R32G32B32_Float"
            : !IsStatic(position.Buffer) || (draw.IndexBuffer?.Buffer is { } indices && !IsStatic(indices)) ? "its vertex or index buffer is Dynamic or Staging"
            : null;
        if (problem is not null)
        {
            Log.Warning($"Mesh '{name}' is left out of the ray tracing scene: {problem}.");
            return null;
        }

        var normal = FindElement(draw, "NORMAL");
        if (normal.Format != PixelFormat.R32G32B32_Float || !IsStatic(normal.Buffer))
            normal = default;
        var texcoord = FindElement(draw, "TEXCOORD");
        if (texcoord.Format != PixelFormat.R32G32_Float || !IsStatic(texcoord.Buffer))
            texcoord = default;

        var geometry = new Geometry(draw) { Slot = geometrySlots.Allocate() };
        var indexBinding = draw.IndexBuffer;
        var indexSize = indexBinding is null ? 0 : indexBinding.Is32Bit ? 4 : 2;
        // A non-indexed draw starts at a vertex, an indexed one at an index
        var firstVertex = indexBinding is null ? draw.StartLocation : 0;
        var data = new RayTracingGeometryData
        {
            PositionBuffer = AcquireBuffer(position.Buffer),
            PositionBase = (uint)(position.Offset + firstVertex * position.Stride),
            PositionStride = (uint)position.Stride,
            NormalBuffer = AcquireBuffer(normal.Buffer),
            NormalBase = (uint)(normal.Offset + firstVertex * normal.Stride),
            NormalStride = (uint)normal.Stride,
            TexcoordBuffer = AcquireBuffer(texcoord.Buffer),
            TexcoordBase = (uint)(texcoord.Offset + firstVertex * texcoord.Stride),
            TexcoordStride = (uint)texcoord.Stride,
            IndexBuffer = AcquireBuffer(indexBinding?.Buffer),
            IndexBase = indexBinding is null ? 0 : (uint)(indexBinding.Offset + draw.StartLocation * indexSize),
            IndexSize = (uint)indexSize,
        };
        geometry.Buffers = [position.Buffer, normal.Buffer, texcoord.Buffer, indexBinding?.Buffer];
        SetTableEntry(ref geometryTable, geometry.Slot, data);

        var triangles = new RayTracingTriangles
        {
            VertexBuffer = position.Buffer,
            VertexOffset = (int)data.PositionBase,
            VertexStride = position.Stride,
            VertexCount = indexBinding is null ? draw.DrawCount : position.VertexCount,
            VertexFormat = PixelFormat.R32G32B32_Float,
        };
        if (indexBinding is not null)
        {
            triangles.IndexBuffer = indexBinding.Buffer;
            triangles.IndexOffset = (int)data.IndexBase;
            triangles.IndexCount = draw.DrawCount;
            triangles.IndexFormat = indexBinding.Is32Bit ? IndexElementSize.Int32 : IndexElementSize.Int16;
        }
        geometry.Inputs = AccelerationStructureInputs.BottomLevel(BottomLevelFlags,
                                                                  RayTracingGeometryDescription.FromTriangles(in triangles));
        geometry.Sizes = device.GetAccelerationStructureBuildSizes(in geometry.Inputs);
        geometry.BottomLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, geometry.Sizes.AccelerationStructureSize);
        return geometry;
    }

    private SceneMaterial GetMaterial(MaterialPass pass, int frame)
    {
        if (!materials.TryGetValue(pass, out var material))
        {
            material = new SceneMaterial { Slot = materialSlots.Allocate() };
            materials.Add(pass, material);
        }
        material.LastUsedFrame = frame;

        // Parameters can change at run time, so they are read each frame
        var parameters = pass.Parameters;
        var albedoTexture = parameters.Get(MaterialKeys.DiffuseMap);
        if (!CanSample(albedoTexture))
            albedoTexture = null;
        var baseColor = parameters.ContainsKey(MaterialKeys.DiffuseValue) ? parameters.Get(MaterialKeys.DiffuseValue)
            : albedoTexture is not null ? Color4.White
            : FallbackAlbedo;
        if (albedoTexture != material.AlbedoTexture)
        {
            ReleaseTexture(material.AlbedoTexture);
            material.AlbedoTexture = albedoTexture;
            material.AlbedoIndex = albedoTexture is null ? RayTracingGeometryData.None : Acquire(albedoTexture);
        }

        var emissive = parameters.ContainsKey(MaterialKeys.EmissiveValue) ? parameters.Get(MaterialKeys.EmissiveValue).ToVector3() : Vector3.Zero;
        if (parameters.ContainsKey(MaterialKeys.EmissiveIntensity))
            emissive *= parameters.Get(MaterialKeys.EmissiveIntensity);

        SetTableEntry(ref materialTable, material.Slot, new RayTracingMaterialData
        {
            BaseColor = baseColor,
            Emissive = emissive,
            AlbedoTexture = material.AlbedoIndex,
            EmissiveTexture = RayTracingGeometryData.None,
        });
        return material;
    }

    private void ReleaseUnused(int frame)
    {
        foreach (var (draw, geometry) in geometries)
        {
            if (frame - geometry.LastUsedFrame > FramesBeforeRelease)
                releasedDraws.Add(draw);
        }
        foreach (var draw in releasedDraws)
        {
            ReleaseGeometry(geometries[draw]);
            geometries.Remove(draw);
        }
        releasedDraws.Clear();

        foreach (var (pass, material) in materials)
        {
            if (frame - material.LastUsedFrame > FramesBeforeRelease)
                releasedMaterials.Add(pass);
        }
        foreach (var pass in releasedMaterials)
        {
            var material = materials[pass];
            ReleaseTexture(material.AlbedoTexture);
            materialSlots.Free(material.Slot);
            materials.Remove(pass);
        }
        releasedMaterials.Clear();
    }

    private void ReleaseGeometry(Geometry geometry)
    {
        foreach (var buffer in geometry.Buffers)
        {
            if (buffer is not null)
                Release(buffer);
        }
        geometry.BottomLevel.Dispose();
        geometry.BottomLevel = null;
        geometrySlots.Free(geometry.Slot);
        pendingBuilds.Remove(geometry);
    }

    private bool BuildBottomLevels(CommandList commandList)
    {
        if (pendingBuilds.Count == 0)
            return false;

        // Each build of the batch gets its own range of scratch memory
        long scratchSize = 0;
        foreach (var geometry in pendingBuilds)
            scratchSize += AlignScratch(geometry.Sizes.BuildScratchSize);
        EnsureScratch(ref bottomLevelScratch, scratchSize);

        long offset = 0;
        foreach (var geometry in pendingBuilds)
        {
            builds.Add(new AccelerationStructureBuildDescription
            {
                Inputs = geometry.Inputs, Destination = geometry.BottomLevel, ScratchBuffer = bottomLevelScratch, ScratchOffset = offset,
            });
            offset += AlignScratch(geometry.Sizes.BuildScratchSize);
        }
        commandList.BuildAccelerationStructures(CollectionsMarshal.AsSpan(builds));
        builds.Clear();

        // The compacted sizes are read back without waiting, a few frames later
        foreach (var geometry in pendingBuilds)
            builtStructures.Add(geometry.BottomLevel);
        var staging = Buffer.New(device, builtStructures.Count * sizeof(ulong), BufferFlags.None, GraphicsResourceUsage.Staging);
        commandList.GlobalBarrier(BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite,
                                  BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureRead);
        commandList.WriteAccelerationStructureCompactedSizes(CollectionsMarshal.AsSpan(builtStructures), staging);
        pendingCompactions.Add(new CompactedSizes(staging, [.. pendingBuilds], [.. builtStructures]));
        builtStructures.Clear();
        pendingBuilds.Clear();
        return true;
    }

    private unsafe bool CompactBottomLevels(CommandList commandList)
    {
        var compacted = false;
        for (int i = pendingCompactions.Count - 1; i >= 0; i--)
        {
            var pending = pendingCompactions[i];
            var mapped = commandList.MapSubResource(pending.Staging, 0, MapMode.Read, doNotWait: true);
            if (mapped.DataBox.DataPointer == IntPtr.Zero)
                continue;
            var sizes = new ReadOnlySpan<ulong>((void*)mapped.DataBox.DataPointer, pending.Structures.Length).ToArray();
            commandList.UnmapSubResource(mapped);
            pending.Staging.Dispose();
            pendingCompactions.RemoveAt(i);

            for (int j = 0; j < pending.Structures.Length; j++)
            {
                // A geometry released or rebuilt since then has another structure, or none
                var geometry = pending.Geometries[j];
                if (geometry.BottomLevel != pending.Structures[j] || sizes[j] == 0 || (long)sizes[j] >= geometry.Sizes.AccelerationStructureSize)
                    continue;
                var compactedLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, (long)sizes[j]);
                commandList.CopyAccelerationStructure(compactedLevel, geometry.BottomLevel, AccelerationStructureCopyMode.Compact);
                geometry.BottomLevel.Dispose();
                geometry.BottomLevel = compactedLevel;
                geometry.IsCompacted = true;
                compacted = true;
            }
        }
        return compacted;
    }

    private void UploadTables(CommandList commandList)
    {
        EnsureTable(ref geometryTableBuffer, geometryTable.Length * Marshal.SizeOf<RayTracingGeometryData>());
        EnsureTable(ref materialTableBuffer, materialTable.Length * Marshal.SizeOf<RayTracingMaterialData>());
        // An empty scene still gets one 16-byte row to bind
        EnsureTable(ref instanceTableBuffer, Math.Max(instanceData.Count, 2) * Marshal.SizeOf<RayTracingInstanceData>());
        if (geometrySlots.Count > 0)
            geometryTableBuffer.SetData(commandList, (ReadOnlySpan<RayTracingGeometryData>)geometryTable.AsSpan(0, geometrySlots.Count));
        if (materialSlots.Count > 0)
            materialTableBuffer.SetData(commandList, (ReadOnlySpan<RayTracingMaterialData>)materialTable.AsSpan(0, materialSlots.Count));
        if (instanceData.Count > 0)
            instanceTableBuffer.SetData(commandList, (ReadOnlySpan<RayTracingInstanceData>)CollectionsMarshal.AsSpan(instanceData));
    }

    private void BuildTopLevel(CommandList commandList)
    {
        if (instances.Count > instanceCapacity || topLevel is null)
        {
            instanceCapacity = Math.Max(64, Math.Max(instanceCapacity * 2, instances.Count));
            instanceBuffer?.Dispose();
            instanceBuffer = Buffer.New(device, instanceCapacity * Marshal.SizeOf<RayTracingInstance>(), BufferFlags.AccelerationStructureInput, GraphicsResourceUsage.Default);
            var capacityInputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.PreferFastTrace, instanceBuffer, instanceCapacity);
            var sizes = device.GetAccelerationStructureBuildSizes(in capacityInputs);
            topLevel?.Dispose();
            topLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Top, sizes.AccelerationStructureSize);
            EnsureScratch(ref topLevelScratch, sizes.BuildScratchSize);
        }

        if (instances.Count > 0)
            instanceBuffer.SetData(commandList, (ReadOnlySpan<RayTracingInstance>)CollectionsMarshal.AsSpan(instances));
        commandList.BuildAccelerationStructure(new AccelerationStructureBuildDescription
        {
            Inputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.PreferFastTrace, instanceBuffer, instances.Count),
            Destination = topLevel,
            ScratchBuffer = topLevelScratch,
        });
    }

    private void EnsureScratch(ref Buffer scratch, long size)
    {
        if (scratch is not null && scratch.SizeInBytes >= size)
            return;
        scratch?.Dispose();
        var words = (int)Math.Max(64, (size + 3) / 4 * 3 / 2);
        scratch = Buffer.Structured.New(device, words, sizeof(uint), unorderedAccess: true);
    }

    private void EnsureTable(ref Buffer table, int size)
    {
        if (table is not null && table.SizeInBytes >= size)
            return;
        table?.Dispose();
        table = Buffer.New(device, size, TableStride, BufferFlags.StructuredBuffer | BufferFlags.ShaderResource, PixelFormat.None);
    }

    private static long AlignScratch(long size) => (size + AccelerationStructure.ScratchAlignment - 1) / AccelerationStructure.ScratchAlignment * AccelerationStructure.ScratchAlignment;

    private static void SetTableEntry<T>(ref T[] table, int slot, in T value)
    {
        if (slot >= table.Length)
            Array.Resize(ref table, Math.Max(slot + 1, table.Length * 2));
        table[slot] = value;
    }

    private static VertexStream FindElement(MeshDraw draw, string semantic)
    {
        foreach (var binding in draw.VertexBuffers)
        {
            foreach (var element in binding.Declaration.EnumerateWithOffsets())
            {
                if (element.VertexElement.SemanticIndex == 0 && string.Equals(element.VertexElement.SemanticName, semantic, StringComparison.OrdinalIgnoreCase))
                    return new VertexStream(binding.Buffer, binding.Offset + element.Offset, binding.Stride, binding.Count, element.VertexElement.Format);
            }
        }
        return default;
    }

    private static bool IsStatic(Buffer buffer) => buffer is { Usage: GraphicsResourceUsage.Default or GraphicsResourceUsage.Immutable };

    // Render targets and storage textures can be in another layout when the scene reads them
    private static bool CanSample(Texture texture)
        => texture is { Dimension: TextureDimension.Texture2D, ArraySize: 1, IsShaderResource: true, IsRenderTarget: false, IsDepthStencil: false, IsUnorderedAccess: false };

    private uint AcquireBuffer(Buffer buffer) => buffer is null ? RayTracingGeometryData.None : Acquire(buffer);

    private uint Acquire(GraphicsResource resource)
    {
        if (!bindlessEntries.TryGetValue(resource, out var entry))
        {
            var bindless = device.BindlessResources;
            entry.Index = resource is Texture texture ? bindless.Add(texture) : bindless.Add((Buffer)resource);
        }
        entry.Users++;
        bindlessEntries[resource] = entry;
        return (uint)entry.Index;
    }

    private void ReleaseTexture(Texture texture)
    {
        if (texture is not null)
            Release(texture);
    }

    private void Release(GraphicsResource resource)
    {
        var entry = bindlessEntries[resource];
        if (--entry.Users > 0)
        {
            bindlessEntries[resource] = entry;
            return;
        }
        bindlessEntries.Remove(resource);
        if (resource is Texture)
            device.BindlessResources.RemoveTexture(entry.Index);
        else
            device.BindlessResources.RemoveBuffer(entry.Index);
    }

    private readonly record struct CompactedSizes(Buffer Staging, Geometry[] Geometries, AccelerationStructure[] Structures);

    private readonly record struct VertexStream(Buffer Buffer, int Offset, int Stride, int VertexCount, PixelFormat Format);

    private struct BindlessEntry
    {
        public int Index;
        public int Users;
    }

    private sealed class Geometry(MeshDraw draw)
    {
        private readonly Buffer firstVertexBuffer = draw.VertexBuffers[0].Buffer;
        private readonly Buffer indexBuffer = draw.IndexBuffer?.Buffer;
        private readonly int drawCount = draw.DrawCount;
        private readonly int startLocation = draw.StartLocation;

        public int Slot;
        public int LastUsedFrame;
        public Buffer[] Buffers;
        public AccelerationStructureInputs Inputs;
        public AccelerationStructureBuildSizes Sizes;
        public AccelerationStructure BottomLevel;
        public bool IsCompacted;

        public bool Matches(MeshDraw current)
            => current.VertexBuffers[0].Buffer == firstVertexBuffer && current.IndexBuffer?.Buffer == indexBuffer
               && current.DrawCount == drawCount && current.StartLocation == startLocation;
    }

    private sealed class SceneMaterial
    {
        public int Slot;
        public int LastUsedFrame;
        public Texture AlbedoTexture;
        public uint AlbedoIndex = RayTracingGeometryData.None;
    }

    /// <summary>Hands out table slots, reusing freed ones first.</summary>
    private sealed class Slots
    {
        private readonly Stack<int> free = new();

        /// <summary>Gets the number of slots in use or freed: the table holds at least this many entries.</summary>
        public int Count { get; private set; }

        public int Allocate() => free.Count > 0 ? free.Pop() : Count++;

        public void Free(int slot) => free.Push(slot);
    }
}
