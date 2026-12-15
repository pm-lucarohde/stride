// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing.Analysis;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;

namespace Stride.Shaders.Parsing.SDSL;

/// <summary>
/// Methods of RayQuery&lt;Flags&gt;, as SPV_KHR_ray_query instructions. The ray query value is the pointer to the query.
/// </summary>
public class RayQueryMethodsImplementations : RayQueryMethodsDeclarations
{
    private static readonly ConcurrentDictionary<uint, RayQueryMethodsImplementations> Instances = new();

    private readonly uint templateFlags;

    private RayQueryMethodsImplementations(uint templateFlags) => this.templateFlags = templateFlags;

    /// <summary>
    /// Gets the methods of a RayQuery declared with these template flags.
    /// </summary>
    public static RayQueryMethodsImplementations For(uint templateFlags) => Instances.GetOrAdd(templateFlags, flags => new(flags));

    // TraceRayInline: the template flags are added to the call's flags, as in HLSL
    public override SpirvValue CompileTraceRayInline(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, SpirvValue accelerationStructure, SpirvValue rayFlags, SpirvValue instanceInclusionMask, SpirvValue ray, TextLocation location = default)
    {
        var flags = rayFlags.Id;
        if (templateFlags != 0)
            flags = builder.Insert(new OpBitwiseOr(context.GetOrRegister(ScalarType.UInt), context.Bound++, rayFlags.Id, context.CompileConstant(templateFlags).Id)).ResultId;

        var floatType = context.GetOrRegister(ScalarType.Float);
        var float3Type = context.GetOrRegister(new VectorType(ScalarType.Float, 3));
        int Member(int type, int index) => builder.Insert(new OpCompositeExtract(type, context.Bound++, ray.Id, [index])).ResultId;
        var origin = Member(float3Type, 0);
        var tMin = Member(floatType, 1);
        var direction = Member(float3Type, 2);
        var tMax = Member(floatType, 3);

        builder.Insert(new OpRayQueryInitializeKHR(rayQuery.Id, accelerationStructure.Id, flags, instanceInclusionMask.Id, origin, tMin, direction, tMax));
        return default;
    }

    public override SpirvValue CompileProceed(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryProceedKHR(type, context.Bound++, rayQuery.Id)).ResultId);

    public override SpirvValue CompileAbort(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
    {
        builder.Insert(new OpRayQueryTerminateKHR(rayQuery.Id));
        return default;
    }

    public override SpirvValue CompileCommitNonOpaqueTriangleHit(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
    {
        builder.Insert(new OpRayQueryConfirmIntersectionKHR(rayQuery.Id));
        return default;
    }

    public override SpirvValue CompileCommitProceduralPrimitiveHit(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, SpirvValue t, TextLocation location = default)
    {
        builder.Insert(new OpRayQueryGenerateIntersectionKHR(rayQuery.Id, t.Id));
        return default;
    }

    public override SpirvValue CompileCommittedStatus(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionTypeKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileCandidateType(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionTypeKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCandidateObjectToWorld3x4(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Transform(context, builder, functionType, rayQuery, committed: false, worldToObject: false);

    public override SpirvValue CompileCandidateObjectToWorld4x3(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Transform(context, builder, functionType, rayQuery, committed: false, worldToObject: false);

    public override SpirvValue CompileCandidateWorldToObject3x4(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Transform(context, builder, functionType, rayQuery, committed: false, worldToObject: true);

    public override SpirvValue CompileCandidateWorldToObject4x3(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Transform(context, builder, functionType, rayQuery, committed: false, worldToObject: true);

    public override SpirvValue CompileCommittedObjectToWorld3x4(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Transform(context, builder, functionType, rayQuery, committed: true, worldToObject: false);

    public override SpirvValue CompileCommittedObjectToWorld4x3(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Transform(context, builder, functionType, rayQuery, committed: true, worldToObject: false);

    public override SpirvValue CompileCommittedWorldToObject3x4(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Transform(context, builder, functionType, rayQuery, committed: true, worldToObject: true);

    public override SpirvValue CompileCommittedWorldToObject4x3(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Transform(context, builder, functionType, rayQuery, committed: true, worldToObject: true);

    // SPIR-V answers whether the box is opaque
    public override SpirvValue CompileCandidateProceduralPrimitiveNonOpaque(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type =>
        {
            var opaque = builder.Insert(new OpRayQueryGetIntersectionCandidateAABBOpaqueKHR(type, context.Bound++, rayQuery.Id)).ResultId;
            return builder.Insert(new OpLogicalNot(type, context.Bound++, opaque)).ResultId;
        });

    public override SpirvValue CompileCandidateTriangleFrontFace(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionFrontFaceKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedTriangleFrontFace(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionFrontFaceKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileCandidateTriangleBarycentrics(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionBarycentricsKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedTriangleBarycentrics(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionBarycentricsKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileRayFlags(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetRayFlagsKHR(type, context.Bound++, rayQuery.Id)).ResultId);

    public override SpirvValue CompileWorldRayOrigin(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetWorldRayOriginKHR(type, context.Bound++, rayQuery.Id)).ResultId);

    public override SpirvValue CompileWorldRayDirection(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetWorldRayDirectionKHR(type, context.Bound++, rayQuery.Id)).ResultId);

    public override SpirvValue CompileRayTMin(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetRayTMinKHR(type, context.Bound++, rayQuery.Id)).ResultId);

    public override SpirvValue CompileCandidateTriangleRayT(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionTKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedRayT(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionTKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    // HLSL's instance index is SPIR-V's instance id, and HLSL's instance id is SPIR-V's custom index
    public override SpirvValue CompileCandidateInstanceIndex(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionInstanceIdKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedInstanceIndex(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionInstanceIdKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileCandidateInstanceID(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionInstanceCustomIndexKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedInstanceID(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionInstanceCustomIndexKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileCandidateGeometryIndex(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionGeometryIndexKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedGeometryIndex(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionGeometryIndexKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileCandidatePrimitiveIndex(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionPrimitiveIndexKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedPrimitiveIndex(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionPrimitiveIndexKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileCandidateObjectRayOrigin(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionObjectRayOriginKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedObjectRayOrigin(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionObjectRayOriginKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileCandidateObjectRayDirection(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionObjectRayDirectionKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedObjectRayDirection(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionObjectRayDirectionKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    public override SpirvValue CompileCandidateInstanceContributionToHitGroupIndex(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionInstanceShaderBindingTableRecordOffsetKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: false))).ResultId);

    public override SpirvValue CompileCommittedInstanceContributionToHitGroupIndex(SymbolTable table, SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, TextLocation location = default)
        => Result(context, functionType, type => builder.Insert(new OpRayQueryGetIntersectionInstanceShaderBindingTableRecordOffsetKHR(type, context.Bound++, rayQuery.Id, Intersection(context, committed: true))).ResultId);

    private static SpirvValue Result(SpirvContext context, FunctionType functionType, Func<int, int> insert)
    {
        var type = context.GetOrRegister(functionType.ReturnType);
        return new(insert(type), type);
    }

    // The intersection operand of a getter: the constant 0 for the candidate, 1 for the committed intersection
    private static int Intersection(SpirvContext context, bool committed) => context.CompileConstant(committed ? 1u : 0u).Id;

    // SPIR-V gives the float4x3 (four float3 columns); the 3x4 methods transpose it
    private static SpirvValue Transform(SpirvContext context, SpirvBuilder builder, FunctionType functionType, SpirvValue rayQuery, bool committed, bool worldToObject)
    {
        var matrix4x3 = new MatrixType(ScalarType.Float, 3, 4);
        var matrixType = context.GetOrRegister(matrix4x3);
        var intersection = Intersection(context, committed);
        var matrix = worldToObject
            ? builder.Insert(new OpRayQueryGetIntersectionWorldToObjectKHR(matrixType, context.Bound++, rayQuery.Id, intersection)).ResultId
            : builder.Insert(new OpRayQueryGetIntersectionObjectToWorldKHR(matrixType, context.Bound++, rayQuery.Id, intersection)).ResultId;
        if (functionType.ReturnType.Equals(matrix4x3))
            return new(matrix, matrixType);

        var returnType = context.GetOrRegister(functionType.ReturnType);
        return new(builder.Insert(new OpTranspose(returnType, context.Bound++, matrix)).ResultId, returnType);
    }
}
