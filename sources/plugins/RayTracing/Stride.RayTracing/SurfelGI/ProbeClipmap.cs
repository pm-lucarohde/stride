// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.ComputeEffect;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering.RayTracing.SurfelGI;

/// <summary>Keeps levels of irradiance probes around the view, and updates a share of them with traced rays each frame.</summary>
/// <remarks>Each probe has an octahedral irradiance tile and a tile of depth moments, which keep light from leaking through walls.</remarks>
internal sealed class ProbeClipmap : IDisposable
{
    /// <summary>Rays each probe traces per update; ProbeClipmapAddressing.RaysPerProbe has the same value.</summary>
    public const int RaysPerProbe = 64;
    private const int EmissiveSamplesPerProbe = 8;
    private const int MaxLevels = 4;
    private const int IrradianceTile = 6;
    private const int DepthTile = 14;
    private const int ProbesPerRow = 128;

    private readonly GraphicsDevice device;
    private readonly ComputeEffectShader traceEffect;
    private readonly ComputeEffectShader integrateEffect;
    private readonly Int4[] origins = new Int4[MaxLevels];
    private readonly Random random = new(1);
    private Texture irradiance, depth;
    private Buffer states, rays, emissiveSamples;
    private int updateStart;
    private int updateFrame;

    public ProbeClipmap(RenderContext context, SurfelGISettings settings)
    {
        device = context.GraphicsDevice;
        GridSize = ClampGridSize(settings.ProbeGridSize);
        Levels = Math.Clamp(settings.ProbeLevels, 1, MaxLevels);
        Spacing = MathF.Max(settings.ProbeSpacing, 0.05f);
        ProbeCount = GridSize.X * GridSize.Y * GridSize.Z * Levels;

        var rows = (ProbeCount + ProbesPerRow - 1) / ProbesPerRow;
        var flags = TextureFlags.ShaderResource | TextureFlags.UnorderedAccess;
        irradiance = Texture.New2D(device, ProbesPerRow * IrradianceTile, rows * IrradianceTile, PixelFormat.R16G16B16A16_Float, flags);
        depth = Texture.New2D(device, ProbesPerRow * DepthTile, rows * DepthTile, PixelFormat.R16G16_Float, flags);
        // Zero states mark every probe as not updated yet
        states = Buffer.Structured.New(device, new Int4[ProbeCount], unorderedAccess: true);

        traceEffect = new ComputeEffectShader(context) { ShaderSourceName = "ProbeClipmapTrace", ThreadNumbers = new Int3(RaysPerProbe, 1, 1) };
        integrateEffect = new ComputeEffectShader(context) { ShaderSourceName = "ProbeClipmapIntegrate", ThreadNumbers = new Int3(DepthTile, DepthTile, 1) };
    }

    public Int3 GridSize { get; }

    public int Levels { get; }

    public float Spacing { get; }

    public int ProbeCount { get; }

    /// <summary>Gets the irradiance tiles of the probes.</summary>
    internal Texture Irradiance => irradiance;

    /// <summary>Gets the state of each probe: the world cell it was last updated in and its update count, zero before its first update, -1 inside geometry.</summary>
    internal Buffer States => states;

    /// <summary>Gets total GPU memory in bytes allocated for probe irradiance, depth, states, ray and emissive sample buffers.</summary>
    internal long AllocatedBytes
        => TextureBytes(irradiance) + TextureBytes(depth) + (states?.SizeInBytes ?? 0L) + (rays?.SizeInBytes ?? 0L) + (emissiveSamples?.SizeInBytes ?? 0L);

    private static long TextureBytes(Texture texture)
        => texture is null ? 0L : (long)texture.Width * texture.Height * texture.Format.SizeInBytes;

    /// <summary>Checks whether the clipmap was made with the grid of <paramref name="settings"/>.</summary>
    public bool Matches(SurfelGISettings settings)
        => ClampGridSize(settings.ProbeGridSize) == GridSize
           && Math.Clamp(settings.ProbeLevels, 1, MaxLevels) == Levels
           && MathF.Max(settings.ProbeSpacing, 0.05f) == Spacing;

    // A point inside a level needs a probe on both sides and one more cell of border
    private static Int3 ClampGridSize(Int3 size) => new(Math.Max(size.X, 3), Math.Max(size.Y, 3), Math.Max(size.Z, 3));

    /// <summary>Centers each level on the cell of the view.</summary>
    public void Place(Vector3 viewPosition)
    {
        for (int level = 0; level < Levels; level++)
        {
            var spacing = LevelSpacing(level);
            var view = viewPosition / spacing;
            var cell = new Int3((int)MathF.Floor(view.X), (int)MathF.Floor(view.Y), (int)MathF.Floor(view.Z));
            // W packs where in its cell the view is, 10 bits per axis: the volume past the last level follows it smoothly
            var inCell = (view - (Vector3)cell) * 1023.0f;
            origins[level] = new Int4(cell.X - GridSize.X / 2, cell.Y - GridSize.Y / 2, cell.Z - GridSize.Z / 2,
                                      (int)inCell.X | (int)inCell.Y << 10 | (int)inCell.Z << 20);
        }
    }

    /// <summary>Builds cached composed keys for <c>ProbeClipmapSampling</c> to avoid per-frame key composition.</summary>
    public static SamplingKeys CreateSamplingKeys(string compositionName) => new()
    {
        ProbeGrid = Compose(ProbeClipmapAddressingKeys.ProbeGrid, compositionName),
        ProbeOrigins = Compose(ProbeClipmapAddressingKeys.ProbeOrigins, compositionName),
        ProbeSpacing = Compose(ProbeClipmapAddressingKeys.ProbeSpacing, compositionName),
        ProbesPerRow = Compose(ProbeClipmapAddressingKeys.ProbesPerRow, compositionName),
        ProbeIrradianceTexelSize = Compose(ProbeClipmapAddressingKeys.ProbeIrradianceTexelSize, compositionName),
        ProbeDepthTexelSize = Compose(ProbeClipmapAddressingKeys.ProbeDepthTexelSize, compositionName),
        ProbeIrradiance = Compose(ProbeClipmapSamplingKeys.ProbeIrradiance, compositionName),
        ProbeDepth = Compose(ProbeClipmapSamplingKeys.ProbeDepth, compositionName),
        ProbeStates = Compose(ProbeClipmapSamplingKeys.ProbeStates, compositionName),
        ProbeSampler = Compose(ProbeClipmapSamplingKeys.ProbeSampler, compositionName),
    };

    private static readonly SamplingKeys DefaultSamplingKeys = CreateSamplingKeys(null);

    /// <summary>Sets what <c>ProbeClipmapSampling</c> reads using cached keys.</summary>
    public void SetSamplingParameters(ParameterCollection parameters, in SamplingKeys keys)
    {
        parameters.Set(keys.ProbeGrid, new Int4(GridSize.X, GridSize.Y, GridSize.Z, Levels));
        parameters.Set(keys.ProbeOrigins, origins);
        parameters.Set(keys.ProbeSpacing, Spacing);
        parameters.Set(keys.ProbesPerRow, ProbesPerRow);
        parameters.Set(keys.ProbeIrradianceTexelSize, new Vector2(1.0f / irradiance.Width, 1.0f / irradiance.Height));
        parameters.Set(keys.ProbeDepthTexelSize, new Vector2(1.0f / depth.Width, 1.0f / depth.Height));
        parameters.Set(keys.ProbeIrradiance, irradiance);
        parameters.Set(keys.ProbeDepth, depth);
        parameters.Set(keys.ProbeStates, states);
        parameters.Set(keys.ProbeSampler, device.SamplerStates.LinearClamp);
    }

    /// <summary>Binds reusable dummy probe resources and zeroes <c>ProbeGrid</c> when a view has no clipmap.</summary>
    public static void SetFallbackSamplingParameters(ParameterCollection parameters, in SamplingKeys keys, Texture fallbackTexture, Buffer fallbackStates, SamplerState sampler)
    {
        parameters.Set(keys.ProbeGrid, Int4.Zero);
        parameters.Set(keys.ProbeIrradiance, fallbackTexture);
        parameters.Set(keys.ProbeDepth, fallbackTexture);
        parameters.Set(keys.ProbeStates, fallbackStates);
        parameters.Set(keys.ProbeSampler, sampler);
    }

    /// <summary>Sets what <c>ProbeClipmapSampling</c> reads, in the composition of a light or in a compute effect.</summary>
    public void SetSamplingParameters(ParameterCollection parameters, string compositionName = null)
    {
        if (compositionName is null)
        {
            SetSamplingParameters(parameters, in DefaultSamplingKeys);
            return;
        }
        var keys = CreateSamplingKeys(compositionName);
        SetSamplingParameters(parameters, in keys);
    }

    internal struct SamplingKeys
    {
        public ValueParameterKey<Int4> ProbeGrid;
        public ValueParameterKey<Int4> ProbeOrigins;
        public ValueParameterKey<float> ProbeSpacing;
        public ValueParameterKey<int> ProbesPerRow;
        public ValueParameterKey<Vector2> ProbeIrradianceTexelSize;
        public ValueParameterKey<Vector2> ProbeDepthTexelSize;
        public ObjectParameterKey<Texture> ProbeIrradiance;
        public ObjectParameterKey<Texture> ProbeDepth;
        public ObjectParameterKey<Buffer> ProbeStates;
        public ObjectParameterKey<SamplerState> ProbeSampler;
    }

    /// <summary>Traces the rays of the next probes in turn and blends them into their tiles.</summary>
    /// <remarks>The scene must be updated for the frame; the tiles are shader resources again when it returns.</remarks>
    public void Update(RenderDrawContext context, RayTracingScene scene, RayTracingLighting lighting, SurfelGISettings settings)
    {
        // One thread group per probe, and a dispatch has at most 65535 groups along x
        var count = Math.Clamp(settings.ProbesPerFrame, 1, Math.Min(ProbeCount, 65535));
        if (rays is null || rays.ElementCount < count * RaysPerProbe)
        {
            rays?.Dispose();
            rays = Buffer.Structured.New<Vector4>(device, count * RaysPerProbe, unorderedAccess: true);
        }
        if (emissiveSamples is null || emissiveSamples.ElementCount < count * EmissiveSamplesPerProbe)
        {
            emissiveSamples?.Dispose();
            emissiveSamples = Buffer.Structured.New<Vector4>(device, count * EmissiveSamplesPerProbe, unorderedAccess: true);
        }
        var rotation = Matrix.RotationQuaternion(RandomRotation());
        var commandList = context.CommandList;

        commandList.ResourceBarrierTransition(irradiance, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(depth, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(states, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(rays, BarrierLayout.UnorderedAccess);
        commandList.ResourceBarrierTransition(emissiveSamples, BarrierLayout.UnorderedAccess);
        var trace = traceEffect.Parameters;
        scene.SetParameters(trace);
        scene.SetEmissiveParameters(trace);
        lighting.SetParameters(device, trace);
        SetSamplingParameters(trace);
        trace.Set(ProbeClipmapTraceKeys.ProbeUpdateStart, updateStart);
        trace.Set(ProbeClipmapTraceKeys.ProbeFrameIndex, updateFrame);
        trace.Set(ProbeClipmapTraceKeys.ProbeRayLength, settings.ProbeRayLength);
        trace.Set(ProbeClipmapTraceKeys.ProbeRayRotation, rotation);
        trace.Set(ProbeClipmapTraceKeys.ProbeRays, rays);
        trace.Set(ProbeClipmapTraceKeys.ProbeEmissive, emissiveSamples);
        traceEffect.ThreadGroupCounts = new Int3(count, 1, 1);
        traceEffect.Draw(context);

        commandList.ResourceBarrierTransition(rays, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(emissiveSamples, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(irradiance, BarrierLayout.UnorderedAccess);
        commandList.ResourceBarrierTransition(depth, BarrierLayout.UnorderedAccess);
        commandList.ResourceBarrierTransition(states, BarrierLayout.UnorderedAccess);
        var integrate = integrateEffect.Parameters;
        SetSamplingParameters(integrate);
        integrate.Set(ProbeClipmapIntegrateKeys.ProbeUpdateStart, updateStart);
        integrate.Set(ProbeClipmapIntegrateKeys.EmissiveLightCount, scene.EmissiveLightCount);
        integrate.Set(ProbeClipmapIntegrateKeys.ProbeRayRotation, rotation);
        integrate.Set(ProbeClipmapIntegrateKeys.ProbeHysteresis, Math.Clamp(settings.ProbeHysteresis, 0, 1));
        integrate.Set(ProbeClipmapIntegrateKeys.ProbeRays, rays);
        integrate.Set(ProbeClipmapIntegrateKeys.ProbeEmissive, emissiveSamples);
        integrate.Set(ProbeClipmapIntegrateKeys.ProbeIrradianceOutput, irradiance);
        integrate.Set(ProbeClipmapIntegrateKeys.ProbeDepthOutput, depth);
        integrate.Set(ProbeClipmapIntegrateKeys.ProbeStatesOutput, states);
        integrateEffect.ThreadGroupCounts = new Int3(count, 1, 1);
        integrateEffect.Draw(context);

        commandList.ResourceBarrierTransition(irradiance, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(depth, BarrierLayout.ShaderResource);
        commandList.ResourceBarrierTransition(states, BarrierLayout.ShaderResource);
        updateStart = (updateStart + count) % ProbeCount;
        updateFrame++;
    }

    public void Dispose()
    {
        traceEffect.Dispose();
        integrateEffect.Dispose();
        irradiance.Dispose();
        depth.Dispose();
        states.Dispose();
        rays?.Dispose();
        emissiveSamples?.Dispose();
    }

    private float LevelSpacing(int level) => Spacing * (1 << level);

    // Rotating the ray directions each update lets a probe gather from more directions than it traces at once
    private Quaternion RandomRotation()
    {
        float u1 = random.NextSingle(), u2 = random.NextSingle() * MathF.Tau, u3 = random.NextSingle() * MathF.Tau;
        float a = MathF.Sqrt(1 - u1), b = MathF.Sqrt(u1);
        return new Quaternion(a * MathF.Sin(u2), a * MathF.Cos(u2), b * MathF.Sin(u3), b * MathF.Cos(u3));
    }

    private static T Compose<T>(T key, string compositionName) where T : ParameterKey
        => compositionName is null ? key : (T)key.ComposeWith(compositionName);
}
