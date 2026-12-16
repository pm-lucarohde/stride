// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.CompilerServices;

using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests
{
    /// <summary>
    ///   Builds, compacts and instances acceleration structures on devices with hardware ray tracing.
    /// </summary>
    public class TestAccelerationStructure : GameTestBase
    {
        private static readonly Vector3[] TriangleVertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)];

        [SkippableFact]
        public void BuildsCompactsAndInstancesATriangle()
        {
            PerformTest(
                game =>
                {
                    var device = game.GraphicsDevice;
                    Skip.IfNot(device.HasAccelerationStructures, "The device has no hardware ray tracing.");
                    var commandList = game.GraphicsContext.CommandList;

                    using var vertexBuffer = Buffer.New(device, TriangleVertices, BufferFlags.VertexBuffer, GraphicsResourceUsage.Default);
                    using var indexBuffer = Buffer.New(device, new uint[] { 0, 1, 2 }, BufferFlags.IndexBuffer, GraphicsResourceUsage.Default);
                    var bottomInputs = AccelerationStructureInputs.BottomLevel(
                        AccelerationStructureBuildFlags.PreferFastTrace | AccelerationStructureBuildFlags.AllowCompaction,
                        RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles
                        {
                            VertexBuffer = vertexBuffer,
                            VertexStride = 12,
                            VertexCount = 3,
                            VertexFormat = PixelFormat.R32G32B32_Float,
                            IndexBuffer = indexBuffer,
                            IndexCount = 3,
                            IndexFormat = IndexElementSize.Int32,
                        }));

                    var bottomSizes = device.GetAccelerationStructureBuildSizes(in bottomInputs);
                    Assert.True(bottomSizes.AccelerationStructureSize > 0);
                    Assert.True(bottomSizes.BuildScratchSize > 0);
                    Assert.Equal(0, bottomSizes.UpdateScratchSize);

                    using var scratch = NewScratchBuffer(device, bottomSizes.BuildScratchSize);
                    using var bottomLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, bottomSizes.AccelerationStructureSize);
                    Assert.NotEqual(0UL, bottomLevel.DeviceAddress);
                    commandList.BuildAccelerationStructure(new AccelerationStructureBuildDescription
                    {
                        Inputs = bottomInputs,
                        Destination = bottomLevel,
                        ScratchBuffer = scratch,
                    });

                    using var compactedSizeBuffer = Buffer.Structured.New<ulong>(device, 1, unorderedAccess: true);
                    commandList.WriteAccelerationStructureCompactedSizes([bottomLevel], compactedSizeBuffer);
                    var compactedSize = (long) compactedSizeBuffer.GetData<ulong>(commandList)[0];
                    Assert.InRange(compactedSize, 1, bottomSizes.AccelerationStructureSize);

                    using var compacted = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, compactedSize);
                    commandList.CopyAccelerationStructure(compacted, bottomLevel, AccelerationStructureCopyMode.Compact);

                    var instance = new RayTracingInstance(Matrix.Translation(0, 0, 5), compacted, instanceId: 7);
                    using var instanceBuffer = Buffer.New(device, new[] { instance }, BufferFlags.AccelerationStructureInput, GraphicsResourceUsage.Default);
                    var topInputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.AllowUpdate, instanceBuffer, instanceCount: 1);
                    var topSizes = device.GetAccelerationStructureBuildSizes(in topInputs);
                    Assert.True(topSizes.UpdateScratchSize > 0);

                    using var topScratch = NewScratchBuffer(device, Math.Max(topSizes.BuildScratchSize, topSizes.UpdateScratchSize));
                    using var topLevel = AccelerationStructure.New(device, AccelerationStructureLevel.Top, topSizes.AccelerationStructureSize);
                    var topBuild = new AccelerationStructureBuildDescription { Inputs = topInputs, Destination = topLevel, ScratchBuffer = topScratch };
                    commandList.BuildAccelerationStructure(in topBuild);

                    // An update in place, as a scene that moves its instances does every frame
                    topBuild.UpdateSource = topLevel;
                    commandList.BuildAccelerationStructure(in topBuild);
                });
        }

        [SkippableFact]
        public void BuildsSeveralBottomLevelsInOneCall()
        {
            PerformTest(
                game =>
                {
                    var device = game.GraphicsDevice;
                    Skip.IfNot(device.HasAccelerationStructures, "The device has no hardware ray tracing.");

                    using var vertexBuffer = Buffer.New(device, TriangleVertices, BufferFlags.VertexBuffer, GraphicsResourceUsage.Default);
                    using var aabbBuffer = Buffer.New(device, new[] { -1f, -1f, -1f, 1f, 1f, 1f }, BufferFlags.AccelerationStructureInput, GraphicsResourceUsage.Default);
                    var triangleInputs = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.None,
                        RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles
                        {
                            VertexBuffer = vertexBuffer, VertexStride = 12, VertexCount = 3, VertexFormat = PixelFormat.R32G32B32_Float,
                        }));
                    var boxInputs = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.None,
                        RayTracingGeometryDescription.FromAabbs(new RayTracingAabbs { Buffer = aabbBuffer, Count = 1, Stride = 24 }));

                    var triangleSizes = device.GetAccelerationStructureBuildSizes(in triangleInputs);
                    var boxSizes = device.GetAccelerationStructureBuildSizes(in boxInputs);

                    // One scratch buffer, a range for each build
                    var boxScratchOffset = AlignUp(triangleSizes.BuildScratchSize, AccelerationStructure.ScratchAlignment);
                    using var scratch = NewScratchBuffer(device, boxScratchOffset + boxSizes.BuildScratchSize);
                    using var triangles = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, triangleSizes.AccelerationStructureSize);
                    using var boxes = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, boxSizes.AccelerationStructureSize);
                    game.GraphicsContext.CommandList.BuildAccelerationStructures(
                    [
                        new AccelerationStructureBuildDescription { Inputs = triangleInputs, Destination = triangles, ScratchBuffer = scratch },
                        new AccelerationStructureBuildDescription { Inputs = boxInputs, Destination = boxes, ScratchBuffer = scratch, ScratchOffset = boxScratchOffset },
                    ]);
                });
        }

        [SkippableFact]
        public void InvalidBuildsThrowBeforeRecording()
        {
            PerformTest(
                game =>
                {
                    var device = game.GraphicsDevice;
                    Skip.IfNot(device.HasAccelerationStructures, "The device has no hardware ray tracing.");
                    var commandList = game.GraphicsContext.CommandList;

                    using var dynamicVertices = Buffer.Vertex.New(device, 36, GraphicsResourceUsage.Dynamic);
                    var inputs = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.None,
                        RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles
                        {
                            VertexBuffer = dynamicVertices, VertexStride = 12, VertexCount = 3, VertexFormat = PixelFormat.R32G32B32_Float,
                        }));
                    var sizes = device.GetAccelerationStructureBuildSizes(in inputs);
                    using var structure = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, sizes.AccelerationStructureSize);
                    using var scratch = NewScratchBuffer(device, sizes.BuildScratchSize);
                    var build = new AccelerationStructureBuildDescription { Inputs = inputs, Destination = structure, ScratchBuffer = scratch };

                    // A Dynamic buffer gets new memory on discard: a build can't keep its address
                    Assert.Throws<ArgumentException>(() => commandList.BuildAccelerationStructure(in build));

                    using var vertices = Buffer.New(device, TriangleVertices, BufferFlags.VertexBuffer, GraphicsResourceUsage.Default);
                    build.Inputs.Geometries[0].Triangles.VertexBuffer = vertices;
                    var misaligned = build with { ScratchOffset = 4 };
                    Assert.Throws<ArgumentException>(() => commandList.BuildAccelerationStructure(in misaligned));
                    var update = build with { UpdateSource = structure };
                    Assert.Throws<ArgumentException>(() => commandList.BuildAccelerationStructure(in update));

                    // Memory the GPU would write past, and builds that would overwrite each other
                    using var smallScratch = NewScratchBuffer(device, AccelerationStructure.ScratchAlignment);
                    if (sizes.BuildScratchSize > AccelerationStructure.ScratchAlignment)
                        Assert.Throws<ArgumentOutOfRangeException>(() => commandList.BuildAccelerationStructure(build with { ScratchBuffer = smallScratch }));
                    using var smallStructure = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, 1);
                    Assert.Throws<ArgumentException>(() => commandList.BuildAccelerationStructure(build with { Destination = smallStructure }));
                    using var otherStructure = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, sizes.AccelerationStructureSize);
                    Assert.Throws<ArgumentException>(() => commandList.BuildAccelerationStructures([build, build with { Destination = otherStructure }]));
                    Assert.Throws<ArgumentException>(() => commandList.BuildAccelerationStructures([build, build]));

                    // Copies and size queries need a built source, compaction needs it built with AllowCompaction
                    Assert.Throws<ArgumentException>(() => commandList.CopyAccelerationStructure(otherStructure, structure, AccelerationStructureCopyMode.Clone));
                    commandList.BuildAccelerationStructure(in build);
                    Assert.Throws<ArgumentException>(() => commandList.CopyAccelerationStructure(otherStructure, structure, AccelerationStructureCopyMode.Compact));
                    Assert.Throws<ArgumentException>(() => commandList.CopyAccelerationStructure(smallStructure, structure, AccelerationStructureCopyMode.Clone));
                    Assert.Throws<ArgumentException>(() => commandList.CopyAccelerationStructure(structure, structure, AccelerationStructureCopyMode.Clone));
                    using var sizesBuffer = Buffer.New(device, 8, BufferFlags.None, GraphicsResourceUsage.Default);
                    Assert.Throws<ArgumentException>(() => commandList.WriteAccelerationStructureCompactedSizes([structure], sizesBuffer));
                });
        }

        [SkippableFact]
        public void BuildsEmptyBoxGeometryWithoutBuffer()
        {
            PerformTest(
                game =>
                {
                    var device = game.GraphicsDevice;
                    Skip.IfNot(device.HasAccelerationStructures, "The device has no hardware ray tracing.");

                    var inputs = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.None,
                        RayTracingGeometryDescription.FromAabbs(new RayTracingAabbs { Count = 0, Stride = 24 }));
                    var sizes = device.GetAccelerationStructureBuildSizes(in inputs);
                    using var structure = AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, Math.Max(sizes.AccelerationStructureSize, 1));
                    using var scratch = NewScratchBuffer(device, Math.Max(sizes.BuildScratchSize, AccelerationStructure.ScratchAlignment));
                    game.GraphicsContext.CommandList.BuildAccelerationStructure(new AccelerationStructureBuildDescription { Inputs = inputs, Destination = structure, ScratchBuffer = scratch });
                });
        }

        [SkippableFact]
        public void AccelerationStructureInputCantBeDynamic()
        {
            PerformTest(
                game =>
                {
                    Assert.Throws<ArgumentException>(() => Buffer.New(game.GraphicsDevice, 64, BufferFlags.AccelerationStructureInput, GraphicsResourceUsage.Dynamic));
                });
        }

        [SkippableFact]
        public void DevicesWithoutRayTracingThrowNotSupported()
        {
            PerformTest(
                game =>
                {
                    var device = game.GraphicsDevice;
                    Skip.If(device.HasAccelerationStructures, "The device has hardware ray tracing.");

                    Assert.Throws<NotSupportedException>(() => AccelerationStructure.New(device, AccelerationStructureLevel.Bottom, 256));
                    var inputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.None, instanceBuffer: null, instanceCount: 1);
                    Assert.Throws<NotSupportedException>(() => device.GetAccelerationStructureBuildSizes(in inputs));
                    Assert.Throws<NotSupportedException>(() => game.GraphicsContext.CommandList.BuildAccelerationStructures([]));
                    Assert.Throws<NotSupportedException>(() => game.GraphicsContext.CommandList.CopyAccelerationStructure(null, null, AccelerationStructureCopyMode.Clone));
                    Assert.Throws<NotSupportedException>(() => game.GraphicsContext.CommandList.WriteAccelerationStructureCompactedSizes([], null));
                });
        }

        private static Buffer NewScratchBuffer(GraphicsDevice device, long sizeInBytes)
            => Buffer.Structured.New(device, (int) AlignUp(sizeInBytes, sizeof(uint)) / sizeof(uint), sizeof(uint), unorderedAccess: true);

        private static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;
    }

    /// <summary>
    ///   The instance layout the GPU reads, and the checks every backend makes before recording a build.
    /// </summary>
    public class TestAccelerationStructureDescriptions
    {
        [Fact]
        public void InstanceIsSixtyFourBytesWithPackedFields()
        {
            Assert.Equal(64, Unsafe.SizeOf<RayTracingInstance>());

            var instance = new RayTracingInstance { InstanceId = 0x123456, Mask = 0xAB, HitGroupOffset = 0xFEDCBA, Flags = RayTracingInstanceFlags.ForceOpaque };
            Assert.Equal(0x123456u, instance.InstanceId);
            Assert.Equal(0xAB, instance.Mask);
            Assert.Equal(0xFEDCBAu, instance.HitGroupOffset);
            Assert.Equal(RayTracingInstanceFlags.ForceOpaque, instance.Flags);

            instance.InstanceId = 0xFFFFFFFF;
            Assert.Equal(0xFFFFFFu, instance.InstanceId);
            Assert.Equal(0xAB, instance.Mask);
        }

        [Fact]
        public void InstanceTransformIsTheTransposedWorldMatrix()
        {
            var instance = new RayTracingInstance();
            instance.SetTransform(Matrix.Scaling(2) * Matrix.Translation(1, 2, 3));

            Assert.Equal(new Vector4(2, 0, 0, 1), instance.TransformRow0);
            Assert.Equal(new Vector4(0, 2, 0, 2), instance.TransformRow1);
            Assert.Equal(new Vector4(0, 0, 2, 3), instance.TransformRow2);
        }

        [Theory]
        [InlineData(PixelFormat.R8G8B8A8_UNorm, 3, 0)]
        [InlineData(PixelFormat.R32G32B32_Float, 4, 0)]
        [InlineData(PixelFormat.R32G32B32_Float, 3, 4)]
        public void InvalidTrianglesThrow(PixelFormat vertexFormat, int vertexCount, int indexCount)
        {
            var inputs = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.None,
                RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles
                {
                    VertexStride = 12, VertexCount = vertexCount, VertexFormat = vertexFormat, IndexCount = indexCount, IndexFormat = IndexElementSize.Int16,
                }));

            Assert.Throws<ArgumentException>(() => AccelerationStructureValidation.CheckInputs(in inputs, checkBuffers: false));
        }

        [Fact]
        public void BottomLevelWithoutGeometryThrows()
        {
            var inputs = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.None);

            Assert.Throws<ArgumentException>(() => AccelerationStructureValidation.CheckInputs(in inputs, checkBuffers: false));
        }

        [Fact]
        public void TrianglesAndBoxesCountTheirPrimitives()
        {
            Assert.Equal(2, RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles { VertexCount = 6 }).PrimitiveCount);
            Assert.Equal(4, RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles { VertexCount = 6, IndexCount = 12 }).PrimitiveCount);
            Assert.Equal(5, RayTracingGeometryDescription.FromAabbs(new RayTracingAabbs { Count = 5, Stride = 24 }).PrimitiveCount);
        }

        [Fact]
        public void DefaultIndexFormatWithIndicesThrowsArgumentException()
        {
            var inputs = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.None,
                RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles
                {
                    VertexStride = 12, VertexCount = 3, VertexFormat = PixelFormat.R32G32B32_Float, IndexCount = 3,
                }));

            Assert.Throws<ArgumentException>(() => AccelerationStructureValidation.CheckInputs(in inputs, checkBuffers: false));
        }

        [Fact]
        public void MixedGeometryTypesAndBothPreferFlagsThrow()
        {
            var mixed = AccelerationStructureInputs.BottomLevel(AccelerationStructureBuildFlags.None,
                RayTracingGeometryDescription.FromTriangles(new RayTracingTriangles { VertexStride = 12, VertexCount = 3, VertexFormat = PixelFormat.R32G32B32_Float }),
                RayTracingGeometryDescription.FromAabbs(new RayTracingAabbs { Count = 1, Stride = 24 }));
            Assert.Throws<ArgumentException>(() => AccelerationStructureValidation.CheckInputs(in mixed, checkBuffers: false));

            var both = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.PreferFastTrace | AccelerationStructureBuildFlags.PreferFastBuild, instanceBuffer: null, instanceCount: 0);
            Assert.Throws<ArgumentException>(() => AccelerationStructureValidation.CheckInputs(in both, checkBuffers: false));
        }

        [Fact]
        public void EmptyTopLevelAllowsNullInstanceBuffer()
        {
            var inputs = AccelerationStructureInputs.TopLevel(AccelerationStructureBuildFlags.None, instanceBuffer: null, instanceCount: 0);
            AccelerationStructureValidation.CheckInputs(in inputs, checkBuffers: true);
        }
    }
}
