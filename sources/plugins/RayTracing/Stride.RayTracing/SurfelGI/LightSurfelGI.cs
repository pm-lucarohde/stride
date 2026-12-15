// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core;
using Stride.Rendering.Lights;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>An environment light that adds the diffuse light surfel GI gathers.</summary>
/// <remarks>The scene needs a <see cref="ForwardRendererRayTracing"/> with surfel GI enabled; ambient and skybox lights feed the sky it sees.</remarks>
[DataContract("LightSurfelGI")]
[Display("Surfel GI")]
public class LightSurfelGI : IEnvironmentLight
{
    /// <inheritdoc/>
    public bool Update(RenderLight light) => true;
}
