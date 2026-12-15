// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core;

namespace Stride.Shaders;

/// <summary>
///   Specifies a particular shader stage.
/// </summary>
[DataContract]
public enum ShaderStage
{
    /// <summary>
    ///   No shader stage defined.
    /// </summary>
    None = 0,

    /// <summary>
    ///   The Vertex Shader stage.
    /// </summary>
    Vertex = 1,

    /// <summary>
    ///   The Hull Shader stage.
    /// </summary>
    Hull = 2,

    /// <summary>
    ///   The Domain Shader stage.
    /// </summary>
    Domain = 3,

    /// <summary>
    ///   The Geometry Shader stage.
    /// </summary>
    Geometry = 4,

    /// <summary>
    ///   The Pixel Shader stage.
    /// </summary>
    Pixel = 5,

    /// <summary>
    ///   The Compute Shader stage.
    /// </summary>
    Compute = 6,

    /// <summary>The Ray Generation Shader stage.</summary>
    RayGeneration = 7,

    /// <summary>The Intersection Shader stage.</summary>
    Intersection = 8,

    /// <summary>The Any-Hit Shader stage.</summary>
    AnyHit = 9,

    /// <summary>The Closest-Hit Shader stage.</summary>
    ClosestHit = 10,

    /// <summary>The Miss Shader stage.</summary>
    Miss = 11,

    /// <summary>The Callable Shader stage.</summary>
    Callable = 12,
}

/// <summary>
///   Flags enum for combining multiple shader stages.
/// </summary>
[Flags]
[DataContract]
public enum ShaderStageFlags
{
    None     = 0,
    Vertex   = 1 << 0,
    Hull     = 1 << 1,
    Domain   = 1 << 2,
    Geometry = 1 << 3,
    Pixel    = 1 << 4,
    Compute  = 1 << 5,
    RayGeneration = 1 << 6,
    Intersection  = 1 << 7,
    AnyHit        = 1 << 8,
    ClosestHit    = 1 << 9,
    Miss          = 1 << 10,
    Callable      = 1 << 11,
}

public static class ShaderStageExtensions
{
    public static ShaderStageFlags ToFlag(this ShaderStage stage) => stage switch
    {
        ShaderStage.Vertex   => ShaderStageFlags.Vertex,
        ShaderStage.Hull     => ShaderStageFlags.Hull,
        ShaderStage.Domain   => ShaderStageFlags.Domain,
        ShaderStage.Geometry => ShaderStageFlags.Geometry,
        ShaderStage.Pixel    => ShaderStageFlags.Pixel,
        ShaderStage.Compute  => ShaderStageFlags.Compute,
        ShaderStage.RayGeneration => ShaderStageFlags.RayGeneration,
        ShaderStage.Intersection  => ShaderStageFlags.Intersection,
        ShaderStage.AnyHit        => ShaderStageFlags.AnyHit,
        ShaderStage.ClosestHit    => ShaderStageFlags.ClosestHit,
        ShaderStage.Miss          => ShaderStageFlags.Miss,
        ShaderStage.Callable      => ShaderStageFlags.Callable,
        _ => ShaderStageFlags.None,
    };

    public static void ForEach(this ShaderStageFlags flags, Action<ShaderStage> action)
    {
        if ((flags & ShaderStageFlags.Vertex) != 0)   action(ShaderStage.Vertex);
        if ((flags & ShaderStageFlags.Hull) != 0)     action(ShaderStage.Hull);
        if ((flags & ShaderStageFlags.Domain) != 0)   action(ShaderStage.Domain);
        if ((flags & ShaderStageFlags.Geometry) != 0) action(ShaderStage.Geometry);
        if ((flags & ShaderStageFlags.Pixel) != 0)    action(ShaderStage.Pixel);
        if ((flags & ShaderStageFlags.Compute) != 0)  action(ShaderStage.Compute);
        if ((flags & ShaderStageFlags.RayGeneration) != 0) action(ShaderStage.RayGeneration);
        if ((flags & ShaderStageFlags.Intersection) != 0)  action(ShaderStage.Intersection);
        if ((flags & ShaderStageFlags.AnyHit) != 0)        action(ShaderStage.AnyHit);
        if ((flags & ShaderStageFlags.ClosestHit) != 0)    action(ShaderStage.ClosestHit);
        if ((flags & ShaderStageFlags.Miss) != 0)          action(ShaderStage.Miss);
        if ((flags & ShaderStageFlags.Callable) != 0)      action(ShaderStage.Callable);
    }
}
