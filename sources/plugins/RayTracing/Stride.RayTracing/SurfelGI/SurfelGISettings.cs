// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.ComponentModel;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Mathematics;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Preset tiers controlling surfel pool size, ray budget, probe clipmap density and trace length.</summary>
public enum SurfelGIQuality
{
    /// <summary>Lower ray and surfel budgets for entry-level hardware ray tracing GPUs.</summary>
    Low,

    /// <summary>Balanced default preset targeting under 2.8 ms at 1440p and under 128 MB fixed memory.</summary>
    Medium,

    /// <summary>Higher surfel pool, probe density and ray budget; may exceed 128 MB fixed memory.</summary>
    High,

    /// <summary>Manual configuration without overriding individual budget properties.</summary>
    Custom,
}

/// <summary>Sets up surfel GI: probe clipmap and surfel pool budgets, ray lengths and update rates.</summary>
[DataContract("SurfelGISettings")]
public class SurfelGISettings
{
    private SurfelGIQuality quality = SurfelGIQuality.Medium;
    private bool applyingPreset;

    /// <summary>Gets or sets a value indicating whether surfel GI traces and lights the scene.</summary>
    [DataMember(0)]
    [DefaultValue(true)]
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the quality preset; a preset sets the budget properties, and a budget it doesn't give makes it Custom.</summary>
    [DataMember(2)]
    [DefaultValue(SurfelGIQuality.Medium)]
    public SurfelGIQuality Quality
    {
        get => quality;
        set
        {
            quality = value;
            if (value != SurfelGIQuality.Custom)
                ApplyPreset(value);
        }
    }

    /// <summary>Gets or sets a value indicating whether screen-spawned surfels run in addition to the probe clipmap.</summary>
    [DataMember(5)]
    [DefaultValue(true)]
    public bool SurfelsEnabled { get; set; } = true;

    /// <summary>Gets or sets the distance between the probes of the finest level, in world units; each level doubles it.</summary>
    [DataMember(10)]
    [DataMemberRange(0.05, 3)]
    [DefaultValue(1.0f)]
    public float ProbeSpacing { get; set; } = 1.0f;

    /// <summary>Gets or sets the number of probes along each axis of a level, at least 3.</summary>
    [DataMember(20)]
    public Int3 ProbeGridSize { get; set => SetBudget(ref field, value); } = new(24, 12, 24);

    /// <summary>Gets or sets the number of levels, from 1 to 4.</summary>
    [DataMember(30)]
    [DataMemberRange(1, 4, 1, 1, 0)]
    [DefaultValue(3)]
    public int ProbeLevels { get; set => SetBudget(ref field, value); } = 3;

    /// <summary>Gets or sets the number of probes that trace their rays each frame.</summary>
    [DataMember(40)]
    [DataMemberRange(64, 0)]
    [DefaultValue(1024)]
    public int ProbesPerFrame { get; set => SetBudget(ref field, value); } = 1024;

    /// <summary>Gets or sets how far the rays of the probes go, in world units.</summary>
    [DataMember(50)]
    [DefaultValue(100.0f)]
    public float ProbeRayLength { get; set; } = 100.0f;

    /// <summary>Gets or sets how much of its previous value a probe keeps at each update, from 0 to 1.</summary>
    [DataMember(60)]
    [DataMemberRange(0, 1, 0.01, 0.1, 2)]
    [DefaultValue(0.97f)]
    public float ProbeHysteresis { get; set; } = 0.97f;

    /// <summary>Gets or sets the maximum number of surfels in the preallocated GPU pool.</summary>
    [DataMember(70)]
    [DataMemberRange(256, 262144, 256, 4096, 0)]
    [DefaultValue(131072)]
    public int MaxSurfels { get; set => SetBudget(ref field, value); } = 131072;

    /// <summary>Gets or sets how many gather rays all surfels share each frame; shadow rays at lights and hits come on top.</summary>
    [DataMember(80)]
    [DataMemberRange(256, 524288, 256, 4096, 0)]
    [DefaultValue(131072)]
    public int SurfelRayBudget { get; set => SetBudget(ref field, value); } = 131072;

    /// <summary>Gets or sets the maximum trace distance for surfel short rays before falling back to probes, in world units.</summary>
    [DataMember(90)]
    [DataMemberRange(1.0, 200.0, 1.0, 5.0, 1)]
    [DefaultValue(20.0f)]
    public float SurfelRayLength { get; set => SetBudget(ref field, value); } = 20.0f;

    /// <summary>Gets or sets the cell size of the uniform surfel spatial grid around the camera, in world units.</summary>
    [DataMember(100)]
    [DataMemberRange(0.1, 5.0, 0.05, 0.25, 2)]
    [DefaultValue(0.5f)]
    public float SurfelGridCellSize { get; set; } = 0.5f;

    /// <summary>Gets or sets the world-space surfel radius at unit distance (projected screen radius target).</summary>
    [DataMember(110)]
    [DataMemberRange(0.01, 0.5, 0.01, 0.05, 3)]
    [DefaultValue(0.025f)]
    public float SurfelScreenRadius { get; set; } = 0.025f;

    /// <summary>Gets or sets how many frames an unseen surfel stays alive before becoming eligible for recycling.</summary>
    [DataMember(120)]
    [DataMemberRange(4, 600, 4, 30, 0)]
    [DefaultValue(600)]
    public int SurfelRecycleFrames { get; set; } = 600;

    /// <summary>Applies the budgets and ray length of a quality preset.</summary>
    public void ApplyPreset(SurfelGIQuality preset)
    {
        quality = preset;
        applyingPreset = true;
        try
        {
            ApplyPresetBudgets(preset);
        }
        finally
        {
            applyingPreset = false;
        }
    }

    // A value that differs from the current one switches to Custom, so loading the saved values of a preset keeps it
    private void SetBudget<T>(ref T field, T value) where T : IEquatable<T>
    {
        if (field.Equals(value))
            return;
        field = value;
        if (!applyingPreset)
            quality = SurfelGIQuality.Custom;
    }

    private void ApplyPresetBudgets(SurfelGIQuality preset)
    {
        switch (preset)
        {
            case SurfelGIQuality.Low:
                MaxSurfels = 65536;
                SurfelRayBudget = 65536;
                SurfelRayLength = 15.0f;
                ProbeGridSize = new Int3(16, 8, 16);
                ProbeLevels = 3;
                ProbesPerFrame = 512;
                break;
            case SurfelGIQuality.Medium:
                MaxSurfels = 131072;
                SurfelRayBudget = 131072;
                SurfelRayLength = 20.0f;
                ProbeGridSize = new Int3(24, 12, 24);
                ProbeLevels = 3;
                ProbesPerFrame = 1024;
                break;
            case SurfelGIQuality.High:
                MaxSurfels = 262144;
                SurfelRayBudget = 262144;
                SurfelRayLength = 30.0f;
                ProbeGridSize = new Int3(28, 14, 28);
                ProbeLevels = 3;
                ProbesPerFrame = 1536;
                break;
        }
    }
}
