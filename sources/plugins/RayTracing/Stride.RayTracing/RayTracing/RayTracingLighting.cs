// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.Lights;
using Stride.Rendering.Shadows;
using Stride.Rendering.Skyboxes;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing;

/// <summary>Gathers directional, point, spot, ambient, skybox lights and primary sun shadow-map cascades for ray hits.</summary>
internal sealed class RayTracingLighting : IDisposable
{
    private const int MaxDirectionalLights = 4;
    private const int MaxLocalLights = 512;
    private const int MaxShadowCascades = 4;
    private const int SkyCoefficients = 9;
    private const int RowsPerLocalLight = 4;

    private readonly Vector4[] colors = new Vector4[MaxDirectionalLights];
    private readonly Vector4[] directions = new Vector4[MaxDirectionalLights];
    private readonly Vector4[] sky = new Vector4[SkyCoefficients];
    private readonly Vector4[] localLightRows = new Vector4[MaxLocalLights * RowsPerLocalLight];
    private readonly Matrix[] sunShadowMatrices = new Matrix[MaxShadowCascades];
    private readonly Vector4[] sunShadowTexCoords = new Vector4[MaxShadowCascades];
    private Vector4 sunShadowSplits;
    private Matrix sunShadowCameraView = Matrix.Identity;
    private Matrix sunShadowCameraViewProjection = Matrix.Identity;
    private Matrix skyMatrix = Matrix.Identity;
    private int directionalCount;
    private int localLightCount;
    private int sunShadowCascadeCount;
    private float sunShadowDepthBias;
    private float sunShadowNormalOffset;
    private Texture sunShadowMap;
    private Buffer localLightBuffer;
    private Skybox cachedSkybox;
    private int cachedSkyboxVersion = -1;
    private Color3[] cachedSkyCoefficients;

    internal int SunShadowCascadeCount => sunShadowCascadeCount;
    internal ReadOnlySpan<Vector4> LocalLightRows => localLightRows.AsSpan(0, localLightCount * RowsPerLocalLight);

    /// <summary>Reads the enabled lights and optional directional shadow map for <paramref name="renderView"/>.</summary>
    public void Update(RenderLightCollection lights, IShadowMapRenderer shadowMapRenderer = null, RenderView renderView = null)
    {
        directionalCount = 0;
        localLightCount = 0;
        sunShadowCascadeCount = 0;
        sunShadowMap = null;
        sunShadowDepthBias = 0.002f;
        sunShadowNormalOffset = 0;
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
                    if (directionalCount == 0 && shadowMapRenderer is not null && renderView is not null)
                        CaptureSunShadow(shadowMapRenderer.FindShadowMap(renderView, light), renderView);
                    directionalCount++;
                    break;
                case LightPoint point when localLightCount < MaxLocalLights:
                {
                    var radius = MathF.Max(point.Radius, 0.01f);
                    var row = localLightCount * RowsPerLocalLight;
                    localLightRows[row] = new Vector4(light.Position, radius);
                    localLightRows[row + 1] = new Vector4(light.Color.R, light.Color.G, light.Color.B, 1.0f / (radius * radius));
                    localLightRows[row + 2] = new Vector4(0, -1, 0, -2.0f);
                    localLightRows[row + 3] = Vector4.Zero;
                    localLightCount++;
                    break;
                }
                case LightSpot spot when localLightCount < MaxLocalLights:
                {
                    var range = MathF.Max(spot.Range, 0.01f);
                    // LightSpot stores full cone angles in degrees, so halve before taking cosines
                    var outerAngle = Math.Clamp(MathF.Max(spot.AngleInner, spot.AngleOuter), 0.5f, 179.0f);
                    var innerAngle = Math.Clamp(MathF.Min(spot.AngleInner, spot.AngleOuter), 0.1f, outerAngle);
                    var cosOuter = MathF.Cos(MathUtil.DegreesToRadians(outerAngle * 0.5f));
                    var cosInner = MathF.Cos(MathUtil.DegreesToRadians(innerAngle * 0.5f));
                    var invCosRange = 1.0f / MathF.Max(cosInner - cosOuter, 1e-4f);
                    var row = localLightCount * RowsPerLocalLight;
                    localLightRows[row] = new Vector4(light.Position, range);
                    localLightRows[row + 1] = new Vector4(light.Color.R, light.Color.G, light.Color.B, 1.0f / (range * range));
                    localLightRows[row + 2] = new Vector4(light.Direction, cosOuter);
                    localLightRows[row + 3] = new Vector4(invCosRange, 0, 0, 0);
                    localLightCount++;
                    break;
                }
                case LightAmbient:
                    sky[0] += new Vector4(light.Color.R, light.Color.G, light.Color.B, 0);
                    break;
                case LightSkybox { Skybox: { } skybox } when !hasSkybox:
                    hasSkybox = true;
                    var skyParams = skybox.DiffuseLightingParameters;
                    if (!ReferenceEquals(skybox, cachedSkybox) || skyParams.LayoutCounter != cachedSkyboxVersion || cachedSkyCoefficients is null)
                    {
                        cachedSkybox = skybox;
                        cachedSkyboxVersion = skyParams.LayoutCounter;
                        cachedSkyCoefficients = skyParams.GetValues(SphericalHarmonicsEnvironmentColorKeys.SphericalColors);
                    }
                    if (cachedSkyCoefficients is not null)
                    {
                        for (int i = 0; i < Math.Min(cachedSkyCoefficients.Length, SkyCoefficients); i++)
                            sky[i] += new Vector4(cachedSkyCoefficients[i].R, cachedSkyCoefficients[i].G, cachedSkyCoefficients[i].B, 0) * light.Intensity;
                    }
                    skyMatrix = Matrix.Invert(Matrix.RotationQuaternion(Quaternion.RotationMatrix(light.WorldMatrix)));
                    break;
            }
        }
    }

    /// <summary>Uploads the gathered local lights to the GPU buffer.</summary>
    public void Upload(GraphicsDevice device, CommandList commandList)
    {
        if (localLightBuffer is null)
            localLightBuffer = Buffer.Structured.New<Vector4>(device, MaxLocalLights * RowsPerLocalLight);
        if (localLightCount > 0)
            localLightBuffer.SetData(commandList, (ReadOnlySpan<Vector4>)localLightRows.AsSpan(0, localLightCount * RowsPerLocalLight));
        commandList.ResourceBarrierTransition(localLightBuffer, BarrierLayout.ShaderResource);
    }

    /// <summary>Sets the lights and optional shadow map that <c>RayTracingLightingBase</c> reads.</summary>
    public void SetParameters(GraphicsDevice device, ParameterCollection parameters)
    {
        parameters.Set(RayTracingLightingBaseKeys.DirectionalLightCount, directionalCount);
        parameters.Set(RayTracingLightingBaseKeys.DirectionalLightColors, colors);
        parameters.Set(RayTracingLightingBaseKeys.DirectionalLightDirections, directions);
        parameters.Set(RayTracingLightingBaseKeys.LocalLightCount, localLightCount);
        parameters.Set(RayTracingLightingBaseKeys.LocalLights, localLightBuffer);
        parameters.Set(RayTracingLightingBaseKeys.SkyColors, sky);
        parameters.Set(RayTracingLightingBaseKeys.SkyMatrix, skyMatrix);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowCascadeCount, sunShadowCascadeCount);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowMatrices, sunShadowMatrices);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowTexCoords, sunShadowTexCoords);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowSplits, sunShadowSplits);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowCameraView, sunShadowCameraView);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowCameraViewProjection, sunShadowCameraViewProjection);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowDepthBias, sunShadowDepthBias);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowNormalOffset, sunShadowNormalOffset);
        parameters.Set(RayTracingLightingBaseKeys.SunShadowMap, sunShadowMap ?? device.GetSharedDepthTexture());
        parameters.Set(RayTracingLightingBaseKeys.SunShadowSampler, device.SamplerStates.PointClamp);
    }

    public void Dispose()
    {
        localLightBuffer?.Dispose();
        localLightBuffer = null;
    }

    // The cascades hold the casters of what the view sees: a point is looked up only inside the view, in the cascade of its depth
    private void CaptureSunShadow(LightShadowMapTexture shadowMapTexture, RenderView renderView)
    {
        if (shadowMapTexture?.ShaderData is not LightDirectionalShadowMapRenderer.ShaderData data || data.Texture is null)
            return;
        var count = Math.Min(data.WorldToShadowCascadeUV.Length, MaxShadowCascades);
        if (count <= 0)
            return;
        sunShadowMap = data.Texture;
        sunShadowCascadeCount = count;
        sunShadowDepthBias = MathF.Max(data.DepthBias, 0.001f);
        // Same normal offset as the receivers of the view: the scale counts atlas texels, not world units
        sunShadowNormalOffset = 2.0f * data.OffsetScale / data.Texture.Width;
        sunShadowCameraView = renderView.View;
        sunShadowCameraViewProjection = renderView.ViewProjection;
        for (int i = 0; i < count; i++)
        {
            sunShadowMatrices[i] = data.WorldToShadowCascadeUV[i];
            sunShadowTexCoords[i] = data.TextureCoords[i];
            sunShadowSplits[i] = data.CascadeSplits[i];
        }
    }
}
