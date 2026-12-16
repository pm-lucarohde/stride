// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Stride.Graphics;

/// <summary>One entry in a <see cref="ShaderBindingTable"/>: a pipeline shader group index and optional inline record bytes.</summary>
public readonly struct ShaderBindingTableRecord
{
    /// <summary>Index into <see cref="RayTracingPipelineStateDescription.ShaderGroups"/>.</summary>
    public int GroupIndex { get; }

    /// <summary>Optional inline data written right after the shader group handle (read via <c>[shaderrecord]</c>).</summary>
    /// <remarks>The <c>[shaderrecord]</c> struct is laid out like a constant buffer on every graphics API.</remarks>
    public ReadOnlyMemory<byte> InlineData { get; }

    /// <summary>Creates a record with no inline data.</summary>
    public ShaderBindingTableRecord(int groupIndex)
    {
        GroupIndex = groupIndex;
        InlineData = ReadOnlyMemory<byte>.Empty;
    }

    /// <summary>Creates a record carrying the given inline bytes.</summary>
    public ShaderBindingTableRecord(int groupIndex, ReadOnlyMemory<byte> inlineData)
    {
        GroupIndex = groupIndex;
        InlineData = inlineData;
    }

    /// <summary>Creates a record whose inline data holds the bytes of <paramref name="inlineData"/>.</summary>
    public static ShaderBindingTableRecord From<T>(int groupIndex, in T inlineData) where T : unmanaged
    {
        var bytes = new byte[Unsafe.SizeOf<T>()];
        MemoryMarshal.Write(bytes, in inlineData);
        return new ShaderBindingTableRecord(groupIndex, bytes);
    }
}
