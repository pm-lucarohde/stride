// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>Describes the ray generation, miss, hit group and callable sections of a <see cref="ShaderBindingTable"/>.</summary>
public struct ShaderBindingTableDescription
{
    /// <summary>The ray generation record.</summary>
    public ShaderBindingTableRecord RayGeneration;

    /// <summary>Optional miss shader records.</summary>
    public ShaderBindingTableRecord[] MissRecords;

    /// <summary>Optional hit group records.</summary>
    public ShaderBindingTableRecord[] HitGroupRecords;

    /// <summary>Optional callable shader records.</summary>
    public ShaderBindingTableRecord[] CallableRecords;
}
