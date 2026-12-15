// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
using Stride.Rendering.Lights;
using Stride.Rendering.Skyboxes;

namespace Stride.Rendering.RayTracing;

/// <summary>Gathers the lights that ray hits see: directional lights, ambient lights and the first skybox.</summary>
/// <remarks>Point and spot lights are not lit at hits yet.</remarks>
internal sealed class RayTracingLighting
{
    private const int MaxDirectionalLights = 4;
    private const int SkyCoefficients = 9;

    private readonly Vector4[] colors = new Vector4[MaxDirectionalLights];
    private readonly Vector4[] directions = new Vector4[MaxDirectionalLights];
    private readonly Vector4[] sky = new Vector4[SkyCoefficients];
    private Matrix skyMatrix = Matrix.Identity;
    private int directionalCount;

    /// <summary>Reads the enabled lights of <paramref name="lights"/>, or none when it is null.</summary>
    public void Update(RenderLightCollection lights)
    {
        directionalCount = 0;
        Array.Clear(sky);
        skyMatrix = Matrix.Identity;
        var hasSkybox = false;
        if (lights is null)
            return;

        foreach (var light in lights)
        {
            switch (light.Type)
            {
                case LightDirectional when directionalCount < MaxDirectionalLights:
                    colors[directionalCount] = new Vector4(light.Color.R, light.Color.G, light.Color.B, 0);
                    directions[directionalCount] = new Vector4(light.Direction, 0);
                    directionalCount++;
                    break;
                case LightAmbient:
                    sky[0] += new Vector4(light.Color.R, light.Color.G, light.Color.B, 0);
                    break;
                case LightSkybox { Skybox: { } skybox } when !hasSkybox:
                    hasSkybox = true;
                    var coefficients = skybox.DiffuseLightingParameters.GetValues(SphericalHarmonicsEnvironmentColorKeys.SphericalColors);
                    for (int i = 0; i < Math.Min(coefficients.Length, SkyCoefficients); i++)
                        sky[i] += new Vector4(coefficients[i].R, coefficients[i].G, coefficients[i].B, 0) * light.Intensity;
                    skyMatrix = Matrix.Invert(Matrix.RotationQuaternion(Quaternion.RotationMatrix(light.WorldMatrix)));
                    break;
            }
        }
    }

    /// <summary>Sets the lights that <c>RayTracingLightingBase</c> reads.</summary>
    public void SetParameters(ParameterCollection parameters)
    {
        parameters.Set(RayTracingLightingBaseKeys.DirectionalLightCount, directionalCount);
        parameters.Set(RayTracingLightingBaseKeys.DirectionalLightColors, colors);
        parameters.Set(RayTracingLightingBaseKeys.DirectionalLightDirections, directions);
        parameters.Set(RayTracingLightingBaseKeys.SkyColors, sky);
        parameters.Set(RayTracingLightingBaseKeys.SkyMatrix, skyMatrix);
    }
}
