// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>GPU timestamp durations (in milliseconds) for each stage of ray tracing scene update and surfel GI.</summary>
public readonly record struct SurfelGITimings(
    float SceneUpdateMs,
    float PrepassMs,
    float ProbesMs,
    float SurfelUpdateAndGridMs,
    float SurfelTraceMs,
    float SurfelIntegrateAndShareMs,
    float SurfelApplyMs)
{
    /// <summary>Gets the total surfel GI GPU time (probes + surfel update/grid/spawn/trace/integrate/share/apply).</summary>
    public float TotalGIMs => ProbesMs + SurfelUpdateAndGridMs + SurfelTraceMs + SurfelIntegrateAndShareMs + SurfelApplyMs;
}
