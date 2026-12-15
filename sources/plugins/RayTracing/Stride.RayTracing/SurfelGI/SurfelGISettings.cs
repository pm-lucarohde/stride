// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Mathematics;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Sets up surfel GI: how many probes trace how many rays, and how far.</summary>
[DataContract("SurfelGISettings")]
public class SurfelGISettings
{
    /// <summary>Gets or sets a value indicating whether surfel GI traces and lights the scene.</summary>
    [DataMember(0)]
    [DefaultValue(true)]
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the distance between the probes of the finest level, in world units; each level doubles it.</summary>
    [DataMember(10)]
    [DataMemberRange(0.05, 3)]
    [DefaultValue(1.0f)]
    public float ProbeSpacing { get; set; } = 1.0f;

    /// <summary>Gets or sets the number of probes along each axis of a level.</summary>
    [DataMember(20)]
    public Int3 ProbeGridSize { get; set; } = new(24, 12, 24);

    /// <summary>Gets or sets the number of levels, from 1 to 4.</summary>
    [DataMember(30)]
    [DataMemberRange(1, 4, 1, 1, 0)]
    [DefaultValue(3)]
    public int ProbeLevels { get; set; } = 3;

    /// <summary>Gets or sets the number of probes that trace their rays each frame.</summary>
    [DataMember(40)]
    [DataMemberRange(64, 0)]
    [DefaultValue(2048)]
    public int ProbesPerFrame { get; set; } = 2048;

    /// <summary>Gets or sets how far the rays of the probes go, in world units.</summary>
    [DataMember(50)]
    [DefaultValue(100.0f)]
    public float ProbeRayLength { get; set; } = 100.0f;

    /// <summary>Gets or sets how much of its previous value a probe keeps at each update, from 0 to 1.</summary>
    [DataMember(60)]
    [DataMemberRange(0, 1, 0.01, 0.1, 2)]
    [DefaultValue(0.97f)]
    public float ProbeHysteresis { get; set; } = 0.97f;
}
