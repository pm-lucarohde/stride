// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>The kind of shader group in a <see cref="RayTracingPipelineState"/>.</summary>
public enum RayTracingShaderGroupType
{
    /// <summary>A single ray generation, miss or callable entry point.</summary>
    General = 0,

    /// <summary>A triangle hit group with optional closest-hit and any-hit entry points.</summary>
    TrianglesHitGroup = 1,

    /// <summary>A procedural hit group with an intersection entry point and optional closest-hit and any-hit entry points.</summary>
    ProceduralHitGroup = 2,
}
