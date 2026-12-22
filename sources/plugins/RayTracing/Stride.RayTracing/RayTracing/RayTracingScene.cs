// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Materials;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing;

/// <summary>Keeps the top-level acceleration structure of the models of a scene and the tables its hits are shaded from.</summary>
/// <remarks>Static BLAS are cached and compacted; deformed meshes refit each frame with periodic rebuilds.</remarks>
internal sealed class RayTracingScene : IDisposable
{
    private const int FramesBeforeRelease = 120;
    private const int DeformedRebuildInterval = 16;
    private const int InstanceBufferRingSize = 3;
    private const AccelerationStructureBuildFlags BottomLevelFlags = AccelerationStructureBuildFlags.PreferFastTrace | AccelerationStructureBuildFlags.AllowCompaction;
    private const AccelerationStructureBuildFlags DeformedBottomLevelFlags = AccelerationStructureBuildFlags.PreferFastBuild | AccelerationStructureBuildFlags.AllowUpdate;
    private const int TableStride = 16;
    private const int MaxEmissiveLights = 256;
    private const int RowsPerEmissiveLight = 5;
    private static readonly Color4 FallbackAlbedo = new(0.5f, 0.5f, 0.5f, 1);
    private static readonly Logger Log = GlobalLogger.GetLogger(nameof(RayTracingScene));

    private readonly GraphicsDevice device;
    private readonly Dictionary<GeometryKey, Geometry> geometries = [];
    private readonly Dictionary<RenderMesh, DeformedGeometry> deformedGeometries = [];
    private readonly Dictionary<MaterialKey, SceneMaterial> materials = [];
    private readonly Dictionary<GraphicsResource, BindlessEntry> bindlessEntries = [];
    private readonly ConditionalWeakTable<Model, Matrix[]> proxyNodeMatrices = [];
    private readonly Dictionary<MeshDraw, RejectedDraw> unsupportedDraws = [];
    private readonly List<MeshDraw> releasedUnsupportedDraws = [];
    private readonly Dictionary<RenderMesh, DeformedLayout> unsupportedDeformed = [];
    private readonly List<RenderMesh> releasedUnsupportedDeformed = [];
    private readonly Slots geometrySlots = new();
    private readonly Slots materialSlots = new();
    private readonly List<RayTracingInstance> instances = [];
    private readonly List<RayTracingInstanceData> instanceData = [];
    private readonly List<Geometry> pendingBuilds = [];
    private readonly List<DeformedGeometry> pendingDeformedBuilds = [];
    private readonly List<DeformedGeometry> pendingDeformedRefits = [];
    private readonly List<AccelerationStructureBuildDescription> builds = [];
    private readonly List<AccelerationStructure> builtStructures = [];
    private readonly List<CompactedSizes> pendingCompactions = [];
    private readonly List<GeometryKey> releasedDraws = [];
    private readonly List<RenderMesh> releasedDeformed = [];
    private readonly List<MaterialKey> releasedMaterials = [];
    private readonly List<EmissiveCandidate> emissiveCandidates = [];
    private readonly Vector4[] emissiveRows = new Vector4[MaxEmissiveLights * RowsPerEmissiveLight];
    private readonly Buffer[] instanceBuffers = new Buffer[InstanceBufferRingSize];
    private RayTracingGeometryData[] geometryTable = new RayTracingGeometryData[16];
    private RayTracingMaterialData[] materialTable = new RayTracingMaterialData[16];

    private Buffer instanceTableBuffer, geometryTableBuffer, materialTableBuffer, emissiveLightBuffer;
    private Buffer bottomLevelScratch, topLevelScratch;
    private AccelerationStructure topLevel;
    private long topLevelSize;
    private int instanceCapacity;
    private int emissiveLightCount;
    private int lastFrame = -1;

    public RayTracingScene(GraphicsDevice device)
    {
        this.device = device;
    }

    /// <summary>Gets the top-level structure of the last <see cref="Update"/>.</summary>
    public AccelerationStructure TopLevel => topLevel;

    /// <summary>Gets the number of instances in <see cref="TopLevel"/>.</summary>
    public int InstanceCount => instances.Count;

    /// <summary>Gets the number of active per-instance deformed bottom-level structures.</summary>
    internal int DeformedCount => deformedGeometries.Count;

    /// <summary>Gets the number of emissive instances in the emissive light table of the last <see cref="Update"/>.</summary>
    internal int EmissiveLightCount => emissiveLightCount;

    /// <summary>Gets GPU memory used by acceleration structures and by scratch/table buffers, in bytes.</summary>
    internal (long AccelerationStructuresBytes, long ScratchAndTablesBytes) GetMemoryUsage()
    {
        long asBytes = topLevelSize;
        foreach (var geometry in geometries.Values)
            asBytes += geometry.AllocatedSize;
        foreach (var deformed in deformedGeometries.Values)
            asBytes += deformed.Sizes.AccelerationStructureSize;

        long auxBytes = (bottomLevelScratch?.SizeInBytes ?? 0L)
            + (topLevelScratch?.SizeInBytes ?? 0L)
            + (instanceTableBuffer?.SizeInBytes ?? 0L)
            + (geometryTableBuffer?.SizeInBytes ?? 0L)
            + (materialTableBuffer?.SizeInBytes ?? 0L)
            + (emissiveLightBuffer?.SizeInBytes ?? 0L);
        for (int i = 0; i < instanceBuffers.Length; i++)
            auxBytes += instanceBuffers[i]?.SizeInBytes ?? 0L;
        return (asBytes, auxBytes);
    }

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

    /// <summary>Grows the top level and the tables for every mesh of the enabled models, so <see cref="Update"/> keeps them.</summary>
    /// <remarks>Light shaders bind them while the frame prepares: call it before, from the renderer's collect.</remarks>
    public void Reserve(ModelRenderProcessor modelProcessor)
    {
        // Each mesh adds at most one instance, one new geometry and one new material in a frame
        var meshes = 0;
        if (modelProcessor is not null)
        {
            foreach (var (component, renderModel) in modelProcessor.RenderModels)
            {
                if (component is { Enabled: true } && renderModel.Meshes is { } renderMeshes)
                    meshes += renderMeshes.Length + (component.Entity?.Get<RayTracingModelSettings>()?.ProxyModel?.Meshes.Count ?? 0);
            }
        }
        EnsureTopLevel(meshes);
        EnsureTable(ref instanceTableBuffer, Math.Max(meshes, 2) * Unsafe.SizeOf<RayTracingInstanceData>(), Unsafe.SizeOf<RayTracingInstanceData>());
        EnsureTable(ref geometryTableBuffer, Math.Max(geometrySlots.Count + meshes, 1) * Unsafe.SizeOf<RayTracingGeometryData>(), TableStride);
        EnsureTable(ref materialTableBuffer, Math.Max(materialSlots.Count + meshes, 1) * Unsafe.SizeOf<RayTracingMaterialData>(), TableStride);
        emissiveLightBuffer ??= Buffer.Structured.New<Vector4>(device, MaxEmissiveLights * RowsPerEmissiveLight);
    }

    /// <summary>Builds the structures and tables of the enabled models of <paramref name="modelProcessor"/>, once per frame.</summary>
    /// <remarks>Commands recorded after it can trace <see cref="TopLevel"/> from compute shaders.</remarks>
    public void Update(CommandList commandList, ModelRenderProcessor modelProcessor, List<Vector3> viewPositions, int frame)
    {
        if (frame == lastFrame)
            return;
        lastFrame = frame;

        // Instances take the address of their bottom level, so compaction swaps the structures first
        var bottomLevelsChanged = CompactBottomLevels(commandList);
        instances.Clear();
        instanceData.Clear();
        emissiveCandidates.Clear();
        if (modelProcessor is not null)
        {
            foreach (var (component, renderModel) in modelProcessor.RenderModels)
                AddModel(component, renderModel, modelProcessor, viewPositions, frame);
        }
        BuildEmissiveTable();
        ReleaseUnused(frame);

        // The previous frame traced the top level (in compute and in light shaders) and built into the same scratch memory
        commandList.GlobalBarrier(BarrierSync.ComputeShader | BarrierSync.PixelShader | BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite,
                                  BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureRead | BarrierAccess.AccelerationStructureWrite);
        bottomLevelsChanged |= BuildBottomLevels(commandList);
        if (bottomLevelsChanged)
        {
            commandList.GlobalBarrier(BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite,
                                      BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureRead);
        }
        UploadTables(commandList);
        BuildTopLevel(commandList, frame);
        commandList.GlobalBarrier(BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite,
                                  BarrierSync.ComputeShader | BarrierSync.PixelShader, BarrierAccess.AccelerationStructureRead);
    }

    /// <summary>The keys of what <c>RayTracingSceneBase</c> reads, in one shader composition.</summary>
    public readonly struct SceneKeys
    {
        public ObjectParameterKey<AccelerationStructure> Scene { get; init; }
        public ObjectParameterKey<Buffer> Instances { get; init; }
        public ObjectParameterKey<Buffer> Geometries { get; init; }
        public ObjectParameterKey<Buffer> Materials { get; init; }
        public ObjectParameterKey<SamplerState> Sampler { get; init; }
    }

    /// <summary>Gets the keys of <c>RayTracingSceneBase</c> composed with a composition name, or the plain keys for null.</summary>
    public static SceneKeys CreateSceneKeys(string compositionName) => new()
    {
        Scene = Compose(RayTracingSceneBaseKeys.Scene, compositionName),
        Instances = Compose(RayTracingSceneBaseKeys.SceneInstances, compositionName),
        Geometries = Compose(RayTracingSceneBaseKeys.SceneGeometries, compositionName),
        Materials = Compose(RayTracingSceneBaseKeys.SceneMaterials, compositionName),
        Sampler = Compose(RayTracingSceneBaseKeys.SceneSampler, compositionName),
    };

    private static readonly SceneKeys DefaultSceneKeys = CreateSceneKeys(null);

    private static ObjectParameterKey<T> Compose<T>(ObjectParameterKey<T> key, string compositionName)
        => compositionName is null ? key : key.ComposeWith(compositionName);

    /// <summary>Sets the structure, tables and sampler that <c>RayTracingSceneBase</c> reads.</summary>
    public void SetParameters(ParameterCollection parameters) => SetParameters(parameters, in DefaultSceneKeys);

    /// <summary>Sets the structure, tables and sampler that <c>RayTracingSceneBase</c> reads, under the given keys.</summary>
    public void SetParameters(ParameterCollection parameters, in SceneKeys keys)
    {
        parameters.Set(keys.Scene, topLevel);
        parameters.Set(keys.Instances, instanceTableBuffer);
        parameters.Set(keys.Geometries, geometryTableBuffer);
        parameters.Set(keys.Materials, materialTableBuffer);
        parameters.Set(keys.Sampler, device.SamplerStates.LinearWrap);
    }

    /// <summary>Sets the emissive area-light table that <c>RayTracingEmissiveBase</c> samples.</summary>
    public void SetEmissiveParameters(ParameterCollection parameters)
    {
        emissiveLightBuffer ??= Buffer.Structured.New<Vector4>(device, MaxEmissiveLights * RowsPerEmissiveLight);
        parameters.Set(RayTracingEmissiveBaseKeys.EmissiveLightCount, emissiveLightCount);
        parameters.Set(RayTracingEmissiveBaseKeys.EmissiveLights, emissiveLightBuffer);
    }

    public void Dispose()
    {
        foreach (var geometry in geometries.Values)
            ReleaseGeometry(geometry);
        geometries.Clear();
        foreach (var deformed in deformedGeometries.Values)
            ReleaseDeformedGeometry(deformed);
        deformedGeometries.Clear();
        unsupportedDeformed.Clear();
        foreach (var pending in pendingCompactions)
            pending.Staging.Dispose();
        pendingCompactions.Clear();
        foreach (var material in materials.Values)
            ReleaseTexture(material.AlbedoTexture);
        materials.Clear();
        topLevel?.Dispose();
        topLevel = null;
        topLevelSize = 0;
        for (int i = 0; i < instanceBuffers.Length; i++)
        {
            instanceBuffers[i]?.Dispose();
            instanceBuffers[i] = null;
        }
        instanceTableBuffer?.Dispose();
        geometryTableBuffer?.Dispose();
        materialTableBuffer?.Dispose();
        emissiveLightBuffer?.Dispose();
        bottomLevelScratch?.Dispose();
        topLevelScratch?.Dispose();
    }

    private void AddModel(ModelComponent component, RenderModel renderModel, ModelRenderProcessor modelProcessor, List<Vector3> viewPositions, int frame)
    {
        if (component is null || !component.Enabled || renderModel.Meshes is null || renderModel.Materials is null)
            return;

        var settings = component.Entity?.Get<RayTracingModelSettings>();
        if (settings is { Enabled: false })
            return;

        var alphaTested = settings is { AlphaTested: true };
        var alphaCutoff = alphaTested ? Math.Clamp(settings.AlphaCutoff, 0.001f, 1.0f) : 0.0f;

        if (settings?.ProxyModel is { Meshes.Count: > 0 } proxyModel)
        {
            AddProxyModel(component, renderModel, proxyModel, alphaTested, alphaCutoff, viewPositions, frame);
            return;
        }

        // A mesh with several material passes has one render mesh per pass: the first one shades the hits
        foreach (var materialInfo in renderModel.Materials)
        {
            if (materialInfo.MeshCount == 0)
                continue;
            var renderMesh = renderModel.Meshes[materialInfo.MeshStartIndex];
            var materialPass = renderMesh.MaterialPass;
            if (!renderMesh.Enabled || renderMesh.Mesh?.Draw is not { } draw || materialPass is null || materialPass.HasTransparency)
                continue;

            var bounds = renderMesh.BoundingBox;
            if (IsTooSmall(in bounds, viewPositions))
                continue;

            AccelerationStructure bottomLevel;
            int geometrySlot;
            if (modelProcessor.TryGetDeformedVertexBuffer(renderMesh, out var deformedBinding))
            {
                if (GetDeformedGeometry(renderMesh, in deformedBinding, draw, alphaTested, frame) is not { } deformed)
                    continue;
                bottomLevel = deformed.BottomLevel;
                geometrySlot = deformed.Slot;
            }
            else
            {
                if (GetGeometry(draw, renderMesh.Mesh.Name, alphaTested, frame) is not { } geometry)
                    continue;
                bottomLevel = geometry.BottomLevel;
                geometrySlot = geometry.Slot;
            }

            var material = GetMaterial(materialPass, alphaCutoff, frame);
            var mask = InstanceMask(renderMesh.RenderGroup);
            var instanceIndex = instanceData.Count;
            instances.Add(new RayTracingInstance(renderMesh.World, bottomLevel, (uint)instanceIndex, mask));
            instanceData.Add(new RayTracingInstanceData { Geometry = (uint)geometrySlot, Material = (uint)material.Slot });
            if (!alphaTested)
                AddEmissiveCandidate(instanceIndex, geometrySlot, draw.DrawCount / 3, renderMesh.World, material, bounds.Extent);
        }
    }

    // One scene serves all cameras, so an object stays while any of them is close enough
    private bool IsTooSmall(in BoundingBoxExt bounds, List<Vector3> viewPositions)
    {
        var nearest = float.MaxValue;
        foreach (var position in viewPositions)
            nearest = MathF.Min(nearest, Vector3.Distance(bounds.Center, position));
        return nearest > 0 && bounds.Extent.Length() < MinimumAngularSize * nearest;
    }

    private void AddProxyModel(ModelComponent component, RenderModel renderModel, Model proxyModel, bool alphaTested, float alphaCutoff, List<Vector3> viewPositions, int frame)
    {
        var bounds = new BoundingBoxExt(component.BoundingBox);
        if (IsTooSmall(in bounds, viewPositions))
            return;

        MaterialPass fallbackPass = null;
        foreach (var materialInfo in renderModel.Materials)
        {
            if (materialInfo.MeshCount == 0)
                continue;
            var candidate = renderModel.Meshes[materialInfo.MeshStartIndex].MaterialPass;
            if (candidate is not null && !candidate.HasTransparency)
            {
                fallbackPass = candidate;
                break;
            }
        }

        var world = component.Entity?.Transform.WorldMatrix ?? Matrix.Identity;
        var mask = InstanceMask(component.RenderGroup);
        var nodeMatrices = proxyNodeMatrices.GetValue(proxyModel, NodeMatricesFromRoot);
        foreach (var mesh in proxyModel.Meshes)
        {
            if (mesh.Draw is not { } draw)
                continue;
            MaterialPass materialPass = null;
            if ((uint)mesh.MaterialIndex < (uint)proxyModel.Materials.Count
                && proxyModel.Materials[mesh.MaterialIndex]?.Material is { Passes.Count: > 0 } proxyMaterial)
            {
                materialPass = proxyMaterial.Passes[0];
            }
            materialPass ??= fallbackPass;
            if (materialPass is null || materialPass.HasTransparency)
                continue;

            if (GetGeometry(draw, mesh.Name, alphaTested, frame) is not { } geometry)
                continue;
            var material = GetMaterial(materialPass, alphaCutoff, frame);
            var meshWorld = (uint)mesh.NodeIndex < (uint)nodeMatrices.Length ? nodeMatrices[mesh.NodeIndex] * world : world;
            var instanceIndex = instanceData.Count;
            instances.Add(new RayTracingInstance(meshWorld, geometry.BottomLevel, (uint)instanceIndex, mask));
            instanceData.Add(new RayTracingInstanceData { Geometry = (uint)geometry.Slot, Material = (uint)material.Slot });
            if (!alphaTested)
                AddEmissiveCandidate(instanceIndex, geometry.Slot, draw.DrawCount / 3, meshWorld, material, bounds.Extent);
        }
    }

    // The root node takes the entity's world matrix in place of its own transform, as rendered models do
    internal static Matrix[] NodeMatricesFromRoot(Model model)
    {
        var nodes = model.Skeleton?.Nodes;
        if (nodes is not { Length: > 0 })
            return [Matrix.Identity];
        var matrices = new Matrix[nodes.Length];
        matrices[0] = Matrix.Identity;
        for (int i = 1; i < nodes.Length; i++)
        {
            ref readonly var transform = ref nodes[i].Transform;
            Matrix.Transformation(in transform.Scale, in transform.Rotation, in transform.Position, out var local);
            var parent = nodes[i].ParentIndex;
            matrices[i] = (uint)parent < (uint)i ? local * matrices[parent] : local;
        }
        return matrices;
    }

    private Geometry GetGeometry(MeshDraw draw, string name, bool alphaTested, int frame)
    {
        var key = new GeometryKey(draw, alphaTested);
        if (geometries.TryGetValue(key, out var geometry))
        {
            if (geometry.Matches(draw))
            {
                geometry.LastUsedFrame = frame;
                return geometry;
            }
            // The mesh draw got new buffers or a new range
            ReleaseGeometry(geometry);
            geometries.Remove(key);
        }
        else if (unsupportedDraws.TryGetValue(draw, out var rejected))
        {
            rejected.LastUsedFrame = frame;
            if (rejected.Matches(draw))
                return null;
            unsupportedDraws.Remove(draw);
        }

        geometry = CreateGeometry(draw, name, alphaTested);
        if (geometry is null)
        {
            // Warned once: tried again only when the draw gets another layout
            unsupportedDraws[draw] = new RejectedDraw(draw) { LastUsedFrame = frame };
            return null;
        }
        geometry.LastUsedFrame = frame;
        geometries.Add(key, geometry);
        pendingBuilds.Add(geometry);
        return geometry;
    }

    private Geometry CreateGeometry(MeshDraw draw, string name, bool alphaTested)
    {
        var position = FindElement(draw, "POSITION");
        string problem = draw.PrimitiveType != PrimitiveType.TriangleList ? $"its primitive type is {draw.PrimitiveType}, not TriangleList"
            : draw.DrawCount <= 0 || draw.DrawCount % 3 != 0 ? $"its draw count ({draw.DrawCount}) is not a positive multiple of 3"
            : position.Buffer is null ? "it has no POSITION element"
            : position.VertexCount <= 0 ? "it has no vertices"
            : position.Format != PixelFormat.R32G32B32_Float ? $"its positions are {position.Format}, not R32G32B32_Float"
            : position.Offset % 4 != 0 || position.Stride % 4 != 0 ? "its position offset or stride is not 4-byte aligned"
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

        var geometry = new Geometry(draw) { Slot = geometrySlots.Allocate(), Buffers = new Buffer[4] };
        try
        {
            var data = BuildGeometryData(position, normal, texcoord, draw, geometry.Buffers, out var triangles);
            SetTableEntry(ref geometryTable, geometry.Slot, data);

            var geomFlags = alphaTested ? RayTracingGeometryFlags.None : RayTracingGeometryFlags.Opaque;
            geometry.Inputs = AccelerationStructureInputs.BottomLevel(BottomLevelFlags,
                                                                      RayTracingGeometryDescription.FromTriangles(in triangles, geomFlags));
            geometry.Sizes = device.GetAccelerationStructureBuildSizes(in geometry.Inputs);
            geometry.AllocatedSize = geometry.Sizes.AccelerationStructureSize;
            geometry.BottomLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, geometry.AllocatedSize);
            return geometry;
        }
        catch
        {
            ReleaseGeometry(geometry);
            throw;
        }
    }

    private DeformedGeometry GetDeformedGeometry(RenderMesh renderMesh, in VertexBufferBinding deformedBinding, MeshDraw draw, bool alphaTested, int frame)
    {
        if (deformedGeometries.TryGetValue(renderMesh, out var deformed))
        {
            if (deformed.Matches(in deformedBinding, draw, alphaTested))
            {
                deformed.LastUsedFrame = frame;
                ScheduleDeformedBuild(deformed);
                return deformed;
            }
            // Output buffer changed (batch grew) or draw/alpha-test changed
            ReleaseDeformedGeometry(deformed);
            deformedGeometries.Remove(renderMesh);
        }
        else if (unsupportedDeformed.TryGetValue(renderMesh, out var rejected))
        {
            if (rejected.Matches(in deformedBinding, draw, alphaTested))
            {
                rejected.LastUsedFrame = frame;
                return null;
            }
            unsupportedDeformed.Remove(renderMesh);
        }

        deformed = CreateDeformedGeometry(in deformedBinding, draw, renderMesh.Mesh?.Name, alphaTested);
        if (deformed is null)
        {
            // Warned once: tried again only when the mesh gets another layout
            unsupportedDeformed[renderMesh] = new DeformedLayout(in deformedBinding, draw, alphaTested) { LastUsedFrame = frame };
            return null;
        }
        deformed.LastUsedFrame = frame;
        deformedGeometries.Add(renderMesh, deformed);
        ScheduleDeformedBuild(deformed);
        return deformed;
    }

    private DeformedGeometry CreateDeformedGeometry(in VertexBufferBinding deformedBinding, MeshDraw draw, string name, bool alphaTested)
    {
        var position = FindElement(in deformedBinding, "POSITION");
        if (draw.PrimitiveType != PrimitiveType.TriangleList || draw.DrawCount <= 0 || draw.DrawCount % 3 != 0
            || position.Buffer is null || position.VertexCount <= 0 || position.Format != PixelFormat.R32G32B32_Float
            || position.Offset % 4 != 0 || position.Stride % 4 != 0
            || !IsStatic(position.Buffer) || (draw.IndexBuffer?.Buffer is { } indices && !IsStatic(indices)))
        {
            Log.Warning($"Deformed mesh '{name}' is left out of the ray tracing scene due to unsupported buffer layout.");
            return null;
        }

        var normal = FindElement(in deformedBinding, "NORMAL");
        if (normal.Format != PixelFormat.R32G32B32_Float || !IsStatic(normal.Buffer))
            normal = default;
        var texcoord = FindElement(draw, "TEXCOORD");
        if (texcoord.Format != PixelFormat.R32G32_Float || !IsStatic(texcoord.Buffer))
            texcoord = default;

        var deformed = new DeformedGeometry(in deformedBinding, draw, alphaTested) { Slot = geometrySlots.Allocate(), Buffers = new Buffer[4] };
        try
        {
            var data = BuildGeometryData(position, normal, texcoord, draw, deformed.Buffers, out var triangles);
            SetTableEntry(ref geometryTable, deformed.Slot, data);

            var geomFlags = alphaTested ? RayTracingGeometryFlags.None : RayTracingGeometryFlags.Opaque;
            deformed.Inputs = AccelerationStructureInputs.BottomLevel(DeformedBottomLevelFlags,
                                                                      RayTracingGeometryDescription.FromTriangles(in triangles, geomFlags));
            deformed.Sizes = device.GetAccelerationStructureBuildSizes(in deformed.Inputs);
            deformed.BottomLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, deformed.Sizes.AccelerationStructureSize);
            return deformed;
        }
        catch
        {
            ReleaseDeformedGeometry(deformed);
            throw;
        }
    }

    private void ScheduleDeformedBuild(DeformedGeometry deformed)
    {
        if (!deformed.HasBuilt || deformed.FramesSinceRebuild >= DeformedRebuildInterval)
        {
            pendingDeformedBuilds.Add(deformed);
            deformed.HasBuilt = true;
            deformed.FramesSinceRebuild = 0;
        }
        else
        {
            pendingDeformedRefits.Add(deformed);
            deformed.FramesSinceRebuild++;
        }
    }

    private RayTracingGeometryData BuildGeometryData(VertexStream position, VertexStream normal, VertexStream texcoord, MeshDraw draw, Buffer[] acquiredBuffers, out RayTracingTriangles triangles)
    {
        var indexBinding = draw.IndexBuffer;
        var indexSize = indexBinding is null ? 0 : indexBinding.Is32Bit ? 4 : 2;
        // A non-indexed draw starts at a vertex, an indexed one at an index
        var firstVertex = indexBinding is null ? draw.StartLocation : 0;
        // Record each buffer right after acquiring its bindless handle so failure rolls back partial acquisitions
        var positionIndex = AcquireBuffer(position.Buffer);
        acquiredBuffers[0] = position.Buffer;
        var normalIndex = AcquireBuffer(normal.Buffer);
        acquiredBuffers[1] = normal.Buffer;
        var texcoordIndex = AcquireBuffer(texcoord.Buffer);
        acquiredBuffers[2] = texcoord.Buffer;
        var indexBufferIndex = AcquireBuffer(indexBinding?.Buffer);
        acquiredBuffers[3] = indexBinding?.Buffer;
        var data = new RayTracingGeometryData
        {
            PositionBuffer = positionIndex,
            PositionBase = (uint)(position.Offset + firstVertex * position.Stride),
            PositionStride = (uint)position.Stride,
            NormalBuffer = normalIndex,
            NormalBase = (uint)(normal.Offset + firstVertex * normal.Stride),
            NormalStride = (uint)normal.Stride,
            TexcoordBuffer = texcoordIndex,
            TexcoordBase = (uint)(texcoord.Offset + firstVertex * texcoord.Stride),
            TexcoordStride = (uint)texcoord.Stride,
            IndexBuffer = indexBufferIndex,
            IndexBase = indexBinding is null ? 0 : (uint)(indexBinding.Offset + draw.StartLocation * indexSize),
            IndexSize = (uint)indexSize,
        };
        triangles = new RayTracingTriangles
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
        return data;
    }

    private SceneMaterial GetMaterial(MaterialPass pass, float alphaCutoff, int frame)
    {
        var key = new MaterialKey(pass, alphaCutoff);
        var created = !materials.TryGetValue(key, out var material);
        if (created)
            material = new SceneMaterial { Slot = materialSlots.Allocate() };

        try
        {
            // Parameters can change at run time, so they are read each frame
            var parameters = pass.Parameters;
            var albedoTexture = parameters.Get(MaterialKeys.DiffuseMap);
            if (!CanSample(albedoTexture))
                albedoTexture = null;
            var baseColor = parameters.ContainsKey(MaterialKeys.DiffuseValue) ? parameters.Get(MaterialKeys.DiffuseValue)
                : albedoTexture is not null ? Color4.White
                : FallbackAlbedo;
            SetMaterialTexture(ref material.AlbedoTexture, ref material.AlbedoIndex, albedoTexture);

            var emissiveTexture = parameters.Get(MaterialKeys.EmissiveMap);
            if (!CanSample(emissiveTexture))
                emissiveTexture = null;
            SetMaterialTexture(ref material.EmissiveTexture, ref material.EmissiveIndex, emissiveTexture);

            var emissive = parameters.ContainsKey(MaterialKeys.EmissiveValue) ? parameters.Get(MaterialKeys.EmissiveValue).ToVector3()
                : emissiveTexture is not null ? Vector3.One
                : Vector3.Zero;
            if (parameters.ContainsKey(MaterialKeys.EmissiveIntensity))
                emissive *= parameters.Get(MaterialKeys.EmissiveIntensity);
            material.Emissive = emissive;

            SetTableEntry(ref materialTable, material.Slot, new RayTracingMaterialData
            {
                BaseColor = baseColor,
                Emissive = emissive,
                AlbedoTexture = material.AlbedoIndex,
                EmissiveTexture = material.EmissiveIndex,
                AlphaCutoff = alphaCutoff,
            });
            if (created)
                materials.Add(key, material);
            material.LastUsedFrame = frame;
            return material;
        }
        catch
        {
            if (created)
            {
                ReleaseTexture(material.AlbedoTexture);
                ReleaseTexture(material.EmissiveTexture);
                materialSlots.Free(material.Slot);
            }
            throw;
        }
    }

    private void SetMaterialTexture(ref Texture current, ref uint index, Texture texture)
    {
        if (texture == current)
            return;
        var newIndex = texture is null ? RayTracingGeometryData.None : Acquire(texture);
        ReleaseTexture(current);
        current = texture;
        index = newIndex;
    }

    private void ReleaseUnused(int frame)
    {
        foreach (var (key, geometry) in geometries)
        {
            if (frame - geometry.LastUsedFrame > FramesBeforeRelease)
                releasedDraws.Add(key);
        }
        foreach (var key in releasedDraws)
        {
            ReleaseGeometry(geometries[key]);
            geometries.Remove(key);
        }
        releasedDraws.Clear();

        foreach (var (mesh, deformed) in deformedGeometries)
        {
            if (frame - deformed.LastUsedFrame > FramesBeforeRelease)
                releasedDeformed.Add(mesh);
        }
        foreach (var mesh in releasedDeformed)
        {
            ReleaseDeformedGeometry(deformedGeometries[mesh]);
            deformedGeometries.Remove(mesh);
        }
        releasedDeformed.Clear();

        foreach (var (draw, rejected) in unsupportedDraws)
        {
            if (frame - rejected.LastUsedFrame > FramesBeforeRelease)
                releasedUnsupportedDraws.Add(draw);
        }
        foreach (var draw in releasedUnsupportedDraws)
            unsupportedDraws.Remove(draw);
        releasedUnsupportedDraws.Clear();

        foreach (var (mesh, rejected) in unsupportedDeformed)
        {
            if (frame - rejected.LastUsedFrame > FramesBeforeRelease)
                releasedUnsupportedDeformed.Add(mesh);
        }
        foreach (var mesh in releasedUnsupportedDeformed)
            unsupportedDeformed.Remove(mesh);
        releasedUnsupportedDeformed.Clear();

        foreach (var (key, material) in materials)
        {
            if (frame - material.LastUsedFrame > FramesBeforeRelease)
                releasedMaterials.Add(key);
        }
        foreach (var key in releasedMaterials)
        {
            var material = materials[key];
            ReleaseTexture(material.AlbedoTexture);
            ReleaseTexture(material.EmissiveTexture);
            materialSlots.Free(material.Slot);
            materials.Remove(key);
        }
        releasedMaterials.Clear();
    }

    private void ReleaseGeometry(Geometry geometry)
    {
        if (geometry.Buffers is not null)
        {
            foreach (var buffer in geometry.Buffers)
            {
                if (buffer is not null)
                    Release(buffer);
            }
        }
        geometry.BottomLevel?.Dispose();
        geometry.BottomLevel = null;
        geometrySlots.Free(geometry.Slot);
        pendingBuilds.Remove(geometry);
    }

    private void ReleaseDeformedGeometry(DeformedGeometry deformed)
    {
        if (deformed.Buffers is not null)
        {
            foreach (var buffer in deformed.Buffers)
            {
                if (buffer is not null)
                    Release(buffer);
            }
        }
        deformed.BottomLevel?.Dispose();
        deformed.BottomLevel = null;
        geometrySlots.Free(deformed.Slot);
        pendingDeformedBuilds.Remove(deformed);
        pendingDeformedRefits.Remove(deformed);
    }

    private bool BuildBottomLevels(CommandList commandList)
    {
        if (pendingBuilds.Count == 0 && pendingDeformedBuilds.Count == 0 && pendingDeformedRefits.Count == 0)
            return false;

        // Each build or refit of the batch gets its own range of scratch memory
        long scratchSize = 0;
        foreach (var geometry in pendingBuilds)
            scratchSize += AlignScratch(geometry.Sizes.BuildScratchSize);
        foreach (var deformed in pendingDeformedBuilds)
            scratchSize += AlignScratch(deformed.Sizes.BuildScratchSize);
        foreach (var deformed in pendingDeformedRefits)
            scratchSize += AlignScratch(deformed.Sizes.UpdateScratchSize);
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
        foreach (var deformed in pendingDeformedBuilds)
        {
            builds.Add(new AccelerationStructureBuildDescription
            {
                Inputs = deformed.Inputs, Destination = deformed.BottomLevel, ScratchBuffer = bottomLevelScratch, ScratchOffset = offset,
            });
            offset += AlignScratch(deformed.Sizes.BuildScratchSize);
        }
        foreach (var deformed in pendingDeformedRefits)
        {
            builds.Add(new AccelerationStructureBuildDescription
            {
                Inputs = deformed.Inputs, Destination = deformed.BottomLevel, UpdateSource = deformed.BottomLevel,
                ScratchBuffer = bottomLevelScratch, ScratchOffset = offset,
            });
            offset += AlignScratch(deformed.Sizes.UpdateScratchSize);
        }
        commandList.BuildAccelerationStructures(CollectionsMarshal.AsSpan(builds));
        builds.Clear();
        pendingDeformedBuilds.Clear();
        pendingDeformedRefits.Clear();

        if (pendingBuilds.Count > 0)
        {
            // The compacted sizes are read back without waiting, a few frames later
            foreach (var geometry in pendingBuilds)
                builtStructures.Add(geometry.BottomLevel);
            var staging = Buffer.New(device, builtStructures.Count * sizeof(ulong), BufferFlags.None, GraphicsResourceUsage.Staging);
            try
            {
                commandList.GlobalBarrier(BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureWrite,
                                          BarrierSync.AccelerationStructureBuild, BarrierAccess.AccelerationStructureRead);
                commandList.WriteAccelerationStructureCompactedSizes(CollectionsMarshal.AsSpan(builtStructures), staging);
                pendingCompactions.Add(new CompactedSizes(staging, [.. pendingBuilds], [.. builtStructures]));
            }
            catch
            {
                staging.Dispose();
                throw;
            }
            finally
            {
                builtStructures.Clear();
                pendingBuilds.Clear();
            }
        }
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
                geometry.AllocatedSize = (long)sizes[j];
                geometry.IsCompacted = true;
                compacted = true;
            }
        }
        return compacted;
    }

    private void UploadTables(CommandList commandList)
    {
        EnsureTable(ref geometryTableBuffer, Math.Max(geometrySlots.Count, 1) * Unsafe.SizeOf<RayTracingGeometryData>(), TableStride);
        EnsureTable(ref materialTableBuffer, Math.Max(materialSlots.Count, 1) * Unsafe.SizeOf<RayTracingMaterialData>(), TableStride);
        // An empty scene still gets two 16-byte rows to bind with matching uint4 structured stride
        EnsureTable(ref instanceTableBuffer, Math.Max(instanceData.Count, 2) * Unsafe.SizeOf<RayTracingInstanceData>(), Unsafe.SizeOf<RayTracingInstanceData>());
        emissiveLightBuffer ??= Buffer.Structured.New<Vector4>(device, MaxEmissiveLights * RowsPerEmissiveLight);
        if (geometrySlots.Count > 0)
            geometryTableBuffer.SetData(commandList, (ReadOnlySpan<RayTracingGeometryData>)geometryTable.AsSpan(0, geometrySlots.Count));
        if (materialSlots.Count > 0)
            materialTableBuffer.SetData(commandList, (ReadOnlySpan<RayTracingMaterialData>)materialTable.AsSpan(0, materialSlots.Count));
        if (instanceData.Count > 0)
            instanceTableBuffer.SetData(commandList, (ReadOnlySpan<RayTracingInstanceData>)CollectionsMarshal.AsSpan(instanceData));
        if (emissiveLightCount > 0)
            emissiveLightBuffer.SetData(commandList, (ReadOnlySpan<Vector4>)emissiveRows.AsSpan(0, emissiveLightCount * RowsPerEmissiveLight));
        commandList.ResourceBarrierTransition(geometryTableBuffer, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(materialTableBuffer, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(instanceTableBuffer, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(emissiveLightBuffer, BarrierLayout.ShaderResource);
    }

    private void AddEmissiveCandidate(int instanceIndex, int geometrySlot, int triangleCount, in Matrix world, SceneMaterial material, Vector3 extent)
    {
        var emissive = material.Emissive;
        if (triangleCount <= 0 || !float.IsFinite(emissive.X) || !float.IsFinite(emissive.Y) || !float.IsFinite(emissive.Z))
            return;
        emissive = Vector3.Max(emissive, Vector3.Zero);
        var luma = 0.2126f * emissive.X + 0.7152f * emissive.Y + 0.0722f * emissive.Z;
        if (luma <= 1e-6f || !float.IsFinite(luma))
            return;
        if (!float.IsFinite(extent.X) || !float.IsFinite(extent.Y) || !float.IsFinite(extent.Z))
            return;
        var approxArea = 8.0f * (extent.X * extent.Y + extent.Y * extent.Z + extent.Z * extent.X);
        var power = luma * MathF.Max(approxArea, 0.01f);
        if (!float.IsFinite(power) || power <= 0.0f)
            return;
        emissiveCandidates.Add(new EmissiveCandidate(instanceIndex, geometrySlot, triangleCount, world, emissive, material.EmissiveIndex, power));
    }

    // Normalizes emissive instance selection weights into a CDF and stamps P(instance)/triangleCount onto SceneInstances
    private void BuildEmissiveTable()
    {
        var count = emissiveCandidates.Count;
        if (count == 0)
        {
            emissiveLightCount = 0;
            return;
        }
        if (count > MaxEmissiveLights)
        {
            emissiveCandidates.Sort(static (a, b) => b.Power.CompareTo(a.Power));
            count = MaxEmissiveLights;
        }

        double totalPower = 0;
        for (int i = 0; i < count; i++)
            totalPower += emissiveCandidates[i].Power;
        if (!(totalPower > 0.0) || !double.IsFinite(totalPower))
        {
            emissiveLightCount = 0;
            return;
        }

        double running = 0;
        float prevCdf = 0.0f;
        for (int i = 0; i < count; i++)
        {
            var c = emissiveCandidates[i];
            running += c.Power / totalPower;
            // Derive prob from the quantized float32 CDF interval so selection probability matches PickEmissiveLight exactly
            var cdf = i == count - 1 ? 1.0f : MathF.Max(prevCdf, (float)Math.Min(running, 1.0));
            var prob = cdf - prevCdf;
            prevCdf = cdf;
            var probOverTris = prob > 0.0f ? prob / c.TriangleCount : 0.0f;

            var inst = instanceData[c.InstanceIndex];
            inst.EmissiveProbOverTris = BitConverter.SingleToUInt32Bits(probOverTris);
            instanceData[c.InstanceIndex] = inst;

            var m = c.World;
            var det = m.M11 * (m.M22 * m.M33 - m.M23 * m.M32)
                    - m.M12 * (m.M21 * m.M33 - m.M23 * m.M31)
                    + m.M13 * (m.M21 * m.M32 - m.M22 * m.M31);
            // The texture index plus one, zero for none, above the bit for a mirroring transform
            var flags = (det < 0.0f ? 1u : 0u) | (unchecked(c.EmissiveTexture + 1) << 1);
            var row = i * RowsPerEmissiveLight;
            emissiveRows[row] = new Vector4(m.M11, m.M21, m.M31, m.M41);
            emissiveRows[row + 1] = new Vector4(m.M12, m.M22, m.M32, m.M42);
            emissiveRows[row + 2] = new Vector4(m.M13, m.M23, m.M33, m.M43);
            emissiveRows[row + 3] = new Vector4(c.Emissive.X, c.Emissive.Y, c.Emissive.Z, cdf);
            emissiveRows[row + 4] = new Vector4(
                BitConverter.UInt32BitsToSingle((uint)c.GeometrySlot),
                BitConverter.UInt32BitsToSingle((uint)c.TriangleCount),
                probOverTris,
                BitConverter.UInt32BitsToSingle(flags));
        }
        emissiveLightCount = count;
    }

    private void BuildTopLevel(CommandList commandList, int frame)
    {
        EnsureTopLevel(instances.Count);
        var instanceBuffer = instanceBuffers[(frame & 0x7FFFFFFF) % InstanceBufferRingSize];
        if (instances.Count > 0)
            instanceBuffer.SetData(commandList, (ReadOnlySpan<RayTracingInstance>)CollectionsMarshal.AsSpan(instances));
        commandList.BuildAccelerationStructure(new AccelerationStructureBuildDescription
        {
            Inputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.PreferFastTrace, instanceBuffer, instances.Count),
            Destination = topLevel,
            ScratchBuffer = topLevelScratch,
        });
    }

    private void EnsureTopLevel(int instanceCount)
    {
        if (instanceCount <= instanceCapacity && topLevel is not null)
            return;
        instanceCapacity = Math.Max(64, Math.Max(instanceCapacity * 2, instanceCount));
        for (int i = 0; i < instanceBuffers.Length; i++)
        {
            instanceBuffers[i]?.Dispose();
            instanceBuffers[i] = Buffer.New(device, instanceCapacity * Unsafe.SizeOf<RayTracingInstance>(), BufferFlags.AccelerationStructureInput, GraphicsResourceUsage.Default);
        }
        var capacityInputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.PreferFastTrace, instanceBuffers[0], instanceCapacity);
        var sizes = device.GetAccelerationStructureBuildSizes(in capacityInputs);
        topLevel?.Dispose();
        topLevelSize = sizes.AccelerationStructureSize;
        topLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Top, topLevelSize);
        EnsureScratch(ref topLevelScratch, sizes.BuildScratchSize);
    }

    private void EnsureScratch(ref Buffer scratch, long size)
    {
        if (scratch is not null && scratch.SizeInBytes >= size)
            return;
        scratch?.Dispose();
        var words = (int)Math.Max(64, (size + 3) / 4 * 3 / 2);
        scratch = Buffer.Structured.New(device, words, sizeof(uint), unorderedAccess: true);
    }

    private void EnsureTable(ref Buffer table, int size, int stride)
    {
        if (table is not null && table.SizeInBytes >= size)
            return;
        table?.Dispose();
        // A quarter more than asked for, so a scene that grows by a few meshes doesn't replace it every frame
        size = (size + size / 4 + stride - 1) / stride * stride;
        table = Buffer.New(device, size, stride, BufferFlags.StructuredBuffer | BufferFlags.ShaderResource, PixelFormat.None);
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
            var found = FindElement(in binding, semantic);
            if (found.Buffer is not null)
                return found;
        }
        return default;
    }

    private static VertexStream FindElement(in VertexBufferBinding binding, string semantic)
    {
        if (binding.Buffer is null || binding.Declaration is null)
            return default;
        foreach (var element in binding.Declaration.EnumerateWithOffsets())
        {
            if (element.VertexElement.SemanticIndex == 0 && string.Equals(element.VertexElement.SemanticName, semantic, StringComparison.OrdinalIgnoreCase))
                return new VertexStream(binding.Buffer, binding.Offset + element.Offset, binding.Stride, binding.Count, element.VertexElement.Format);
        }
        return default;
    }

    // The instance mask has 8 bits: render groups 7 to 31 share the last one
    private static byte InstanceMask(RenderGroup group) => (byte)(1 << Math.Min((int)group, 7));

    private static bool IsStatic(Buffer buffer) => buffer is { Usage: GraphicsResourceUsage.Default or GraphicsResourceUsage.Immutable };

    // Render targets and storage textures can be in another layout when the scene reads them
    private static bool CanSample(Texture texture)
        => texture is { Dimension: TextureDimension.Texture2D, ArraySize: 1, IsShaderResource: true, IsRenderTarget: false, IsDepthStencil: false, IsUnorderedAccess: false };

    private uint AcquireBuffer(Buffer buffer) => buffer is null ? RayTracingGeometryData.None : Acquire(buffer);

    private uint Acquire(GraphicsResource resource)
    {
        ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(bindlessEntries, resource);
        if (!Unsafe.IsNullRef(ref entry))
        {
            entry.Users++;
            return (uint)entry.Index;
        }
        var bindless = device.BindlessResources;
        var index = resource is Texture texture ? bindless.Add(texture) : bindless.Add((Buffer)resource);
        bindlessEntries.Add(resource, new BindlessEntry { Index = index, Users = 1 });
        return (uint)index;
    }

    private void ReleaseTexture(Texture texture)
    {
        if (texture is not null)
            Release(texture);
    }

    private void Release(GraphicsResource resource)
    {
        ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(bindlessEntries, resource);
        if (Unsafe.IsNullRef(ref entry))
            throw new InvalidOperationException($"'{resource.Name}' has no bindless entry to release.");
        if (--entry.Users > 0)
            return;
        var index = entry.Index;
        bindlessEntries.Remove(resource);
        if (resource is Texture)
            device.BindlessResources.RemoveTexture(index);
        else
            device.BindlessResources.RemoveBuffer(index);
    }

    private readonly record struct GeometryKey(MeshDraw Draw, bool AlphaTested);

    private readonly record struct MaterialKey(MaterialPass Pass, float AlphaCutoff);

    private readonly record struct CompactedSizes(Buffer Staging, Geometry[] Geometries, AccelerationStructure[] Structures);

    private readonly record struct VertexStream(Buffer Buffer, int Offset, int Stride, int VertexCount, PixelFormat Format);

    private readonly record struct EmissiveCandidate(int InstanceIndex, int GeometrySlot, int TriangleCount, Matrix World, Vector3 Emissive, uint EmissiveTexture, float Power);

    private struct BindlessEntry
    {
        public int Index;
        public int Users;
    }

    // What a BLAS and its table entry are read from: the buffers of a draw, with their offsets, strides, layouts, index format and range
    private sealed class DrawLayout(MeshDraw draw)
    {
        private readonly VertexBufferBinding[] vertexBuffers = (VertexBufferBinding[])draw.VertexBuffers.Clone();
        private readonly Buffer indexBuffer = draw.IndexBuffer?.Buffer;
        private readonly bool indexIs32Bit = draw.IndexBuffer?.Is32Bit ?? false;
        private readonly int indexOffset = draw.IndexBuffer?.Offset ?? 0;
        private readonly int drawCount = draw.DrawCount;
        private readonly int startLocation = draw.StartLocation;
        private readonly PrimitiveType primitiveType = draw.PrimitiveType;

        public bool Matches(MeshDraw current)
        {
            if (current.VertexBuffers.Length != vertexBuffers.Length || current.IndexBuffer?.Buffer != indexBuffer
                || (current.IndexBuffer?.Is32Bit ?? false) != indexIs32Bit || (current.IndexBuffer?.Offset ?? 0) != indexOffset
                || current.DrawCount != drawCount || current.StartLocation != startLocation
                || current.PrimitiveType != primitiveType)
                return false;
            for (int i = 0; i < vertexBuffers.Length; i++)
            {
                if (!SameBinding(in current.VertexBuffers[i], in vertexBuffers[i]))
                    return false;
            }
            return true;
        }

        public static bool SameBinding(in VertexBufferBinding a, in VertexBufferBinding b)
            => a.Buffer == b.Buffer && a.Offset == b.Offset && a.Stride == b.Stride && a.Count == b.Count && Equals(a.Declaration, b.Declaration);
    }

    private sealed class RejectedDraw(MeshDraw draw)
    {
        private readonly DrawLayout layout = new(draw);

        public int LastUsedFrame;

        public bool Matches(MeshDraw current) => layout.Matches(current);
    }

    private sealed class Geometry(MeshDraw draw)
    {
        private readonly DrawLayout layout = new(draw);

        public int Slot;
        public int LastUsedFrame;
        public Buffer[] Buffers;
        public AccelerationStructureInputs Inputs;
        public AccelerationStructureBuildSizes Sizes;
        public long AllocatedSize;
        public AccelerationStructure BottomLevel;
        public bool IsCompacted;

        public bool Matches(MeshDraw current) => layout.Matches(current);
    }

    // A compute-deformed draw: its positions and normals come from the deformed binding, the rest from the draw
    private sealed class DeformedLayout(in VertexBufferBinding deformedBinding, MeshDraw draw, bool alphaTested)
    {
        private readonly VertexBufferBinding deformedBinding = deformedBinding;
        private readonly DrawLayout drawLayout = new(draw);
        private readonly bool alphaTested = alphaTested;

        public int LastUsedFrame;

        public bool Matches(in VertexBufferBinding currentBinding, MeshDraw currentDraw, bool currentAlphaTested)
            => DrawLayout.SameBinding(in currentBinding, in deformedBinding) && drawLayout.Matches(currentDraw) && currentAlphaTested == alphaTested;
    }

    private sealed class DeformedGeometry(in VertexBufferBinding deformedBinding, MeshDraw draw, bool alphaTested)
    {
        private readonly DeformedLayout layout = new(in deformedBinding, draw, alphaTested);

        public int Slot;
        public int LastUsedFrame;
        public int FramesSinceRebuild;
        public bool HasBuilt;
        public Buffer[] Buffers;
        public AccelerationStructureInputs Inputs;
        public AccelerationStructureBuildSizes Sizes;
        public AccelerationStructure BottomLevel;

        public bool Matches(in VertexBufferBinding currentBinding, MeshDraw currentDraw, bool currentAlphaTested)
            => layout.Matches(in currentBinding, currentDraw, currentAlphaTested);
    }

    private sealed class SceneMaterial
    {
        public int Slot;
        public int LastUsedFrame;
        public Texture AlbedoTexture;
        public uint AlbedoIndex = RayTracingGeometryData.None;
        public Texture EmissiveTexture;
        public uint EmissiveIndex = RayTracingGeometryData.None;
        public Vector3 Emissive;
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
