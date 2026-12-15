// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Engine;
using Stride.Engine.Design;

namespace Stride.Rendering.RayTracing;

/// <summary>Controls how a model enters the ray tracing scene: inclusion, low-poly proxy and alpha testing.</summary>
[DataContract("RayTracingModelSettings")]
[Display("Ray tracing model settings")]
[ComponentCategory("Model")]
public sealed class RayTracingModelSettings : EntityComponent
{
    /// <summary>Gets or sets whether this entity's model is included in the ray tracing scene.</summary>
    [DataMember(0)]
    [DefaultValue(true)]
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets an optional low-poly proxy model used for ray tracing instead of the rendered model.</summary>
    [DataMember(10)]
    public Model ProxyModel { get; set; }

    /// <summary>Gets or sets whether ray hits test this model's albedo alpha against <see cref="AlphaCutoff"/>.</summary>
    [DataMember(20)]
    [DefaultValue(false)]
    public bool AlphaTested { get; set; }

    /// <summary>Gets or sets the alpha threshold below which hits on an alpha-tested model are ignored.</summary>
    [DataMember(30)]
    [DataMemberRange(0, 1, 0.01, 0.1, 2)]
    [DefaultValue(0.5f)]
    public float AlphaCutoff { get; set; } = 0.5f;
}
