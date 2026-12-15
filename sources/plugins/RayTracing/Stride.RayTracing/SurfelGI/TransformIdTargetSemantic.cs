// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Rendering.Compositing;
using Stride.Shaders;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Identifies the prepass render target carrying per-pixel transform indices.</summary>
public sealed class TransformIdTargetSemantic : IRenderTargetSemantic
{
    /// <inheritdoc/>
    public ShaderSource ShaderClass => null;
}
