// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Frozen;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Core;

/// <summary>
/// The ray tracing types and constants that HLSL declares, which SDSL knows without a declaration.
/// </summary>
public static class RayTracingBuiltins
{
    /// <summary>
    /// The ray of TraceRayInline, with the members and order of HLSL.
    /// </summary>
    public static StructType RayDesc { get; } = new("RayDesc",
    [
        new("Origin", new VectorType(ScalarType.Float, 3), TypeModifier.None),
        new("TMin", ScalarType.Float, TypeModifier.None),
        new("Direction", new VectorType(ScalarType.Float, 3), TypeModifier.None),
        new("TMax", ScalarType.Float, TypeModifier.None),
    ]);

    /// <summary>The barycentric coordinates passed to triangle hit shaders.</summary>
    public static StructType BuiltInTriangleIntersectionAttributes { get; } = new("BuiltInTriangleIntersectionAttributes",
    [
        new("barycentrics", new VectorType(ScalarType.Float, 2), TypeModifier.None),
    ]);

    // The values of DXC, which are also those of SPIR-V's RayFlags, committed and candidate intersection types
    private static readonly FrozenDictionary<string, uint> Constants = new Dictionary<string, uint>
    {
        ["RAY_FLAG_NONE"] = 0x0,
        ["RAY_FLAG_FORCE_OPAQUE"] = 0x1,
        ["RAY_FLAG_FORCE_NON_OPAQUE"] = 0x2,
        ["RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH"] = 0x4,
        ["RAY_FLAG_SKIP_CLOSEST_HIT_SHADER"] = 0x8,
        ["RAY_FLAG_CULL_BACK_FACING_TRIANGLES"] = 0x10,
        ["RAY_FLAG_CULL_FRONT_FACING_TRIANGLES"] = 0x20,
        ["RAY_FLAG_CULL_OPAQUE"] = 0x40,
        ["RAY_FLAG_CULL_NON_OPAQUE"] = 0x80,
        ["RAY_FLAG_SKIP_TRIANGLES"] = 0x100,
        ["RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES"] = 0x200,
        ["COMMITTED_NOTHING"] = 0,
        ["COMMITTED_TRIANGLE_HIT"] = 1,
        ["COMMITTED_PROCEDURAL_PRIMITIVE_HIT"] = 2,
        ["CANDIDATE_NON_OPAQUE_TRIANGLE"] = 0,
        ["CANDIDATE_PROCEDURAL_PRIMITIVE"] = 1,
        ["HIT_KIND_TRIANGLE_FRONT_FACE"] = 0xFE,
        ["HIT_KIND_TRIANGLE_BACK_FACE"] = 0xFF,
    }.ToFrozenDictionary();

    /// <summary>
    /// Gets the value of a ray tracing constant, such as <c>RAY_FLAG_CULL_NON_OPAQUE</c>.
    /// </summary>
    public static bool TryGetConstant(string name, out uint value) => Constants.TryGetValue(name, out value);
}
