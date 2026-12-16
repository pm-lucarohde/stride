// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using Stride.Core;
using Stride.Core.Annotations;

namespace Stride.Rendering.RayTracing;

/// <summary>Sets up ray-traced shadows, which replace the shadow maps of the directional, point and spot lights whose shadow is enabled.</summary>
[DataContract("RayTracedShadowSettings")]
public class RayTracedShadowSettings
{
    /// <summary>Gets or sets a value indicating whether lights trace their shadows; views draw no shadow maps unless a shadowed light cannot trace.</summary>
    [DataMember(0)]
    [DefaultValue(false)]
    public bool Enabled { get; set; }

    /// <summary>Gets or sets how far shadow rays of directional lights look for an occluder, in meters.</summary>
    [DataMember(10)]
    [DefaultValue(200.0f)]
    [DataMemberRange(1, 10000, 1, 10, 0)]
    public float MaxDistance { get; set; } = 200.0f;

    /// <summary>Gets or sets how far a shadow ray starts off its surface, in meters, so the surface doesn't shadow itself.</summary>
    [DataMember(20)]
    [DefaultValue(0.01f)]
    [DataMemberRange(0, 1, 0.001, 0.01, 3)]
    public float NormalOffset { get; set; } = 0.01f;
}
