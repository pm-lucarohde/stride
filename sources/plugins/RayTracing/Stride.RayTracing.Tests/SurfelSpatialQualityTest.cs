// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Processors;
using Stride.Games;
using Stride.Graphics;
using Stride.Rendering.Images;
using Stride.Rendering.Lights;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Verifies that flat indirect-lit walls, creases and floors stay free of blotches, dark beads and submerged surfels under MSAA.</summary>
public class SurfelSpatialQualityTest : RayTracingGameTestBase
{
    private const int WalkFrames = 24;
    private const int ApproachFrames = 20;
    private const int SettleFrames = 90;
    private const float FixedExposure = -1.5f;

    private static readonly (string Name, Vector3 Pos, float Yaw, float Pitch)[] Poses =
    [
        ("WallFront", new Vector3(0.0f, 1.65f, -8.7f), 0.0f, -0.06f),
        ("WallOblique", new Vector3(-8.2f, 1.65f, -9.8f), 0.55f, -0.08f),
        ("UpperWallCeiling", new Vector3(-8.2f, 5.4f, -9.8f), 0.55f, 0.14f),
        ("UpperWallToriClose", new Vector3(0.0f, 5.2f, -6.2f), 0.0f, -0.02f),
        ("CeilingLamps", new Vector3(-6.2f, 4.9f, -5.8f), -0.68f, 0.34f),
        ("LampClose", new Vector3(-1.5f, 5.2f, -5.8f), -0.25f, 0.45f),
        ("WallSconce", new Vector3(-10.5f, 3.3f, -1.2f), 0.95f, -0.02f),
    ];

    private readonly string? outputDirectory = Environment.GetEnvironmentVariable("STRIDE_RT_SPATIAL_DIR");
    private RealisticScene? content;
    private Entity? cameraEntity;
    private int width;
    private int height;

    public SurfelSpatialQualityTest()
    {
        GraphicsDeviceManager.PreferredBackBufferWidth = 1920;
        GraphicsDeviceManager.PreferredBackBufferHeight = 1080;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    protected override bool UsesPostEffects => true;

    private static int PoseStart(int poseIndex) => WalkFrames + ApproachFrames + poseIndex * (SettleFrames + 2);

    protected override int CheckedFrame => PoseStart(Poses.Length) + 1;

    /// <summary>Gets the per-pose blotchiness, crease dip and floor dot measurements.</summary>
    public Dictionary<string, SpatialMetrics> Metrics { get; } = [];

    /// <summary>Gets the outward halo-box step measurements around emissive fixtures.</summary>
    public Dictionary<string, (float Rebound, float Kink2)> LampHaloMetrics { get; } = [];

    /// <summary>Gets the surfel pool audit recorded after walking into the gallery under 4x MSAA.</summary>
    public SurfelAuditStats SurfelStats { get; private set; }

    /// <summary>Spatial residual, multi-scale bandpass and local dark-dip statistics for one camera pose.</summary>
    public readonly record struct SpatialMetrics(
        float WallBlotchRms, float WallBlotchP95, float WallChromaRms,
        float IndirectWallRms, float IndirectWallP95,
        float BandFineLumaP99, float BandMedLumaP99, float BandCellLumaP99,
        float BandCellChromaP99, float BandCellIndLumaP99, float BandCellIndChromaP99,
        float TorusRippleP99, float TorusIndRippleP99,
        float CreaseMaxDip, int CreaseDarkPixels,
        float FloorMaxDip, int FloorDarkPixels);

    /// <summary>Counts of alive, submerged and near-black surfels in the GPU pool.</summary>
    public readonly record struct SurfelAuditStats(
        int Alive, int SubmergedFloor, int SubmergedWall, int NearBlack, float WallSurfelCoV, float WallSurfelMeanLuma);

    private readonly Dictionary<string, Color4[]> finalCaptures = [];
    private readonly Dictionary<string, Color4[]> indirectCaptures = [];

    protected override void SetUpScene()
    {
        Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
        Renderer.MSAALevel = MultisampleCount.X4;
        Renderer.Clear.Color = new Color4(0.38f, 0.52f, 0.72f, 1);
        content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
        content.Animate(0);
        TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });

        if ((Renderer.PostEffects as PostProcessingEffects)?.ColorTransforms.Transforms.Get<ToneMap>() is { } toneMap)
        {
            toneMap.AutoExposure = false;
            toneMap.AutoKeyValue = false;
            toneMap.Exposure = FixedExposure;
        }

        cameraEntity = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
        var camera = cameraEntity.Get<CameraComponent>();
        camera.Projection = CameraProjectionMode.Perspective;
        camera.VerticalFieldOfView = 60;
        camera.NearClipPlane = 0.1f;
        camera.FarClipPlane = 120;
        cameraEntity.Transform.Position = new Vector3(0, 1.65f, 18.0f);
        cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0, -0.1f, 0);
    }

    protected override void Update(GameTime gameTime)
    {
        base.Update(gameTime);
        if (Renderer is null || cameraEntity is null)
            return;

        int f = FrameGameSystem.CurrentFrame;
        Renderer.DebugView = RayTracingDebugView.None;
        if (f < WalkFrames)
        {
            cameraEntity.Transform.Position = new Vector3(0, 1.65f, 18.0f);
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0, -0.1f, 0);
            return;
        }
        if (f < WalkFrames + ApproachFrames)
        {
            float t = (float)(f - WalkFrames) / ApproachFrames;
            cameraEntity.Transform.Position = Vector3.Lerp(new Vector3(0, 1.65f, 18.0f), Poses[0].Pos, t);
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0, MathUtil.Lerp(-0.1f, Poses[0].Pitch, t), 0);
            return;
        }

        int rel = f - (WalkFrames + ApproachFrames);
        int block = SettleFrames + 2;
        int poseIndex = Math.Clamp(rel / block, 0, Poses.Length - 1);
        int local = rel % block;
        var pose = Poses[poseIndex];
        cameraEntity.Transform.Position = pose.Pos;
        cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(pose.Yaw, pose.Pitch, 0);
        if (local == SettleFrames + 1)
            Renderer.DebugView = RayTracingDebugView.IndirectDiffuse;
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (Renderer is null)
            return;

        int f = FrameGameSystem.CurrentFrame;
        int rel = f - (WalkFrames + ApproachFrames);
        if (rel < 0)
            return;
        int block = SettleFrames + 2;
        int poseIndex = rel / block;
        int local = rel % block;
        if (poseIndex >= Poses.Length)
            return;

        var pose = Poses[poseIndex];
        if (local == SettleFrames)
        {
            finalCaptures[pose.Name] = ReadBackBuffer(pose.Name + "-final");
            if (poseIndex == 0 && Renderer.SurfelGI is { } gi)
                SurfelStats = AuditSurfelBuffer(gi.States.GetData<Vector4>(GraphicsContext.CommandList));
        }
        else if (local == SettleFrames + 1)
        {
            indirectCaptures[pose.Name] = ReadBackBuffer(pose.Name + "-indirect");
            if (pose.Name == "LampClose")
                LampHaloMetrics[pose.Name] = MeasureCeilingLampHalo(indirectCaptures[pose.Name], width, height);
            else if (pose.Name == "WallSconce")
                LampHaloMetrics[pose.Name] = MeasureWallSconceHalo(indirectCaptures[pose.Name], width, height);
            else if (pose.Name != "CeilingLamps")
                Metrics[pose.Name] = AnalyzePose(pose.Name, finalCaptures[pose.Name], indirectCaptures[pose.Name], width, height);
        }
    }

    private Color4[] ReadBackBuffer(string name)
    {
        using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
        width = image.Description.Width;
        height = image.Description.Height;
        var swap = image.Description.Format is PixelFormat.B8G8R8A8_UNorm or PixelFormat.B8G8R8A8_UNorm_SRgb;
        if (outputDirectory is not null)
        {
            Directory.CreateDirectory(outputDirectory);
            using var stream = File.Create(Path.Combine(outputDirectory, name + ".png"));
            image.Save(stream, ImageFileType.Png);
        }
        return image.PixelBuffer[0].GetPixels<Color>().Select(c => (swap ? new Color(c.B, c.G, c.R, c.A) : c).ToColor4()).ToArray();
    }

    private static SurfelAuditStats AuditSurfelBuffer(Vector4[] states)
    {
        int alive = 0, subFloor = 0, subWall = 0, nearBlack = 0;
        var wallLumas = new List<float>();
        for (int i = 0; i + 3 < states.Length; i += 4)
        {
            var w0 = states[i];
            var w1 = states[i + 1];
            var w2 = states[i + 2];
            uint transformId = BitConverter.SingleToUInt32Bits(w1.W);
            if (transformId == 0u)
                continue;
            alive++;
            float luma = 0.2126f * w2.X + 0.7152f * w2.Y + 0.0722f * w2.Z;
            if (w2.W >= 16.0f && luma < 0.01f)
                nearBlack++;
            if (w1.Y > 0.9f && w0.Y < -0.001f && w0.Z > -14.0f && w0.Z < 0.0f)
                subFloor++;
            if (w1.Z > 0.9f && w0.Z > -13.8f && w0.Z < -13.6f && (w0.Y < -0.0005f || w0.Z < -13.701f))
                subWall++;
            if (w1.Z > 0.9f && w0.Z > -13.75f && w0.Z < -13.65f && w0.Y > 0.4f && w0.Y < 3.4f && MathF.Abs(w0.X) < 5.0f && w2.W >= 16.0f)
                wallLumas.Add(luma);
        }
        float mean = wallLumas.Count > 0 ? wallLumas.Average() : 0f;
        float varSum = wallLumas.Count > 0 ? wallLumas.Average(v => (v - mean) * (v - mean)) : 0f;
        float cov = mean > 1e-4f ? MathF.Sqrt(varSum) / mean : 0f;
        return new SurfelAuditStats(alive, subFloor, subWall, nearBlack, cov, mean);
    }

    // Measures medium-frequency blotchiness via quadratic surface residual and local dark dips along creases and floors
    private static SpatialMetrics AnalyzePose(string name, Color4[] finalImg, Color4[] indirectImg, int w, int h)
    {
        (int wx0, int wy0, int wx1, int wy1) = name switch
        {
            "WallFront" => (w * 15 / 100, h * 15 / 100, w * 85 / 100, h * 65 / 100),
            "WallOblique" => (w * 36 / 100, h * 18 / 100, w * 95 / 100, h * 65 / 100),
            "UpperWallToriClose" => (w * 12 / 100, h * 24 / 100, w * 88 / 100, h * 49 / 100),
            _ => (w * 36 / 100, h * 40 / 100, w * 95 / 100, h * 85 / 100),
        };
        var (wRms, wP95, wChroma) = QuadraticResidual(finalImg, w, wx0, wy0, wx1, wy1);
        var (iRms, iP95, _) = QuadraticResidual(indirectImg, w, wx0, wy0, wx1, wy1);
        var (fineLP99, medLP99, cellLP99, cellCP99) = MultiScaleBandpass(finalImg, w, wx0, wy0, wx1, wy1);
        var (_, _, cellIndLP99, cellIndCP99) = MultiScaleBandpass(indirectImg, w, wx0, wy0, wx1, wy1);

        // Measure horizontal surfel-disc scalloping on the curved foreground tori in UpperWallToriClose
        float torusRip = 0f, torusIndRip = 0f;
        if (name == "UpperWallToriClose")
        {
            torusRip = MathF.Max(
                HorizontalRippleP99(finalImg, w, w * 10 / 100, h * 60 / 100, w * 36 / 100, h * 74 / 100, 48),
                HorizontalRippleP99(finalImg, w, w * 62 / 100, h * 60 / 100, w * 88 / 100, h * 74 / 100, 48));
            torusIndRip = MathF.Max(
                HorizontalRippleP99(indirectImg, w, w * 10 / 100, h * 60 / 100, w * 36 / 100, h * 74 / 100, 48),
                HorizontalRippleP99(indirectImg, w, w * 62 / 100, h * 60 / 100, w * 88 / 100, h * 74 / 100, 48));
        }

        (int cx0, int cy0, int cx1, int cy1) = name switch
        {
            "WallFront" => (w * 10 / 100, h * 66 / 100, w * 90 / 100, h * 76 / 100),
            "WallOblique" => (w * 15 / 100, h * 65 / 100, w * 85 / 100, h * 95 / 100),
            "UpperWallToriClose" => (w * 15 / 100, h * 18 / 100, w * 85 / 100, h * 24 / 100),
            _ => (w * 15 / 100, h * 15 / 100, w * 85 / 100, h * 50 / 100),
        };
        var (cMaxDip, cDarkPx) = HorizontalDipMetric(indirectImg, w, cx0, cy0, cx1, cy1, halfWindow: 48, darkThreshold: 6.0f);

        var (fMaxDip, fDarkPx) = name is "UpperWallCeiling" or "UpperWallToriClose"
            ? (0f, 0)
            : RingDipMetric(indirectImg, w, w * 10 / 100, h * 77 / 100, w * 90 / 100, h * 94 / 100, ringRadius: 24, darkThreshold: 6.0f);

        return new SpatialMetrics(wRms, wP95, wChroma, iRms, iP95, fineLP99, medLP99, cellLP99, cellCP99, cellIndLP99, cellIndCP99, torusRip, torusIndRip, cMaxDip, cDarkPx, fMaxDip, fDarkPx);
    }

    // Measures outward luminance rebound and 2nd-difference step kink below Lamp #2 to catch sparse-ring ghost boxes
    private static (float Rebound, float Kink2) MeasureCeilingLampHalo(Color4[] img, int w, int h)
    {
        int x0 = w * 34 / 100, x1 = w * 44 / 100;
        int yScan0 = h * 35 / 100, yScan1 = h * 43 / 100;
        int step = Math.Max(h / 180, 1);
        int profLen = 13 * step;
        var prof = new float[profLen];
        int cols = 0;
        for (int x = x0; x < x1; x += 2)
        {
            int yEdge = -1;
            for (int y = yScan0; y < yScan1; y++)
            {
                if (Luma255(img[y * w + x]) < 175f && Luma255(img[(y + step) * w + x]) > Luma255(img[y * w + x]) + 25f)
                {
                    yEdge = y + step;
                    break;
                }
            }
            if (yEdge < 0 || yEdge + profLen >= h)
                continue;
            cols++;
            for (int k = 0; k < profLen; k++)
                prof[k] += Luma255(img[(yEdge + k) * w + x]);
        }
        if (cols == 0)
            return (99f, 99f);
        for (int k = 0; k < profLen; k++) prof[k] /= cols;
        float rebound = float.NegativeInfinity, kink2 = 0f;
        for (int k = 2 * step; k < profLen - step; k++)
            rebound = MathF.Max(rebound, prof[k + step] - prof[k]);
        for (int k = 3 * step; k < profLen - 2 * step; k++)
            if (prof[k - step] < 240f)
                kink2 = MathF.Max(kink2, MathF.Abs(prof[k - step] - 2f * prof[k] + prof[k + step]));
        return (rebound, kink2);
    }

    // Measures outward luminance rebound and 2nd-difference step kink right of the far cyan sconce
    private static (float Rebound, float Kink2) MeasureWallSconceHalo(Color4[] img, int w, int h)
    {
        int y0 = h * 44 / 100, y1 = h * 56 / 100;
        int xStart = w * 858 / 1000;
        int step = Math.Max(h / 180, 1);
        int profLen = 13 * step;
        if (xStart + profLen >= w)
            return (99f, 99f);
        var prof = new float[profLen];
        int rows = 0;
        for (int y = y0; y < y1; y += 2)
        {
            rows++;
            for (int k = 0; k < profLen; k++)
                prof[k] += Luma255(img[y * w + xStart + k]);
        }
        for (int k = 0; k < profLen; k++) prof[k] /= Math.Max(rows, 1);
        if (prof[0] - prof[^1] < 15f)
            return (99f, 99f);
        float rebound = float.NegativeInfinity, kink2 = 0f;
        for (int k = 2 * step; k < profLen - step; k++)
            rebound = MathF.Max(rebound, prof[k + step] - prof[k]);
        for (int k = 3 * step; k < profLen - 2 * step; k++)
            if (prof[k - step] < 240f)
                kink2 = MathF.Max(kink2, MathF.Abs(prof[k - step] - 2f * prof[k] + prof[k + step]));
        return (rebound, kink2);
    }

    // Measures P99 horizontal deviation from a local moving average to catch scalloped surfel discs on curved meshes;
    // the average of that deviation is the shading of the curve itself and does not count
    private static float HorizontalRippleP99(Color4[] img, int w, int x0, int y0, int x1, int y1, int halfWindow)
    {
        int n = x1 - x0;
        if (n <= 4 * halfWindow + 1)
            return 0f;
        var row = new float[n];
        var cs = new float[n + 1];
        var diffs = new List<float>(((y1 - y0) / 2 + 1) * (n - 4 * halfWindow));
        var deviation = new float[n];
        float inv = 1f / (2 * halfWindow + 1);
        for (int y = y0; y < y1; y += 2)
        {
            cs[0] = 0f;
            for (int x = 0; x < n; x++)
            {
                row[x] = Luma255(img[y * w + x0 + x]);
                cs[x + 1] = cs[x] + row[x];
            }
            for (int x = halfWindow; x < n - halfWindow; x++)
                deviation[x] = row[x] - (cs[x + halfWindow + 1] - cs[x - halfWindow]) * inv;
            cs[halfWindow] = 0f;
            for (int x = halfWindow; x < n - halfWindow; x++)
                cs[x + 1] = cs[x] + deviation[x];
            for (int x = 2 * halfWindow; x < n - 2 * halfWindow; x++)
                diffs.Add(MathF.Abs(deviation[x] - (cs[x + halfWindow + 1] - cs[x - halfWindow]) * inv));
        }
        diffs.Sort();
        return diffs.Count > 0 ? diffs[(int)(diffs.Count * 0.99)] : 0f;
    }

    // Separable difference-of-boxes bandpass across fine (16-64px), medium (32-128px) and cell (64-256px) surfel scales
    private static (float FineLP99, float MedLP99, float CellLP99, float CellCP99) MultiScaleBandpass(Color4[] img, int w, int x0, int y0, int x1, int y1)
    {
        int sw = (x1 - x0) / 4;
        int sh = (y1 - y0) / 4;
        if (sw < 40 || sh < 40)
            return (0f, 0f, 0f, 0f);
        var luma = new float[sh * sw];
        var chroma = new float[sh * sw];
        for (int y = 0; y < sh; y++)
            for (int x = 0; x < sw; x++)
            {
                var c = img[(y0 + y * 4) * w + (x0 + x * 4)];
                luma[y * sw + x] = Luma255(c);
                chroma[y * sw + x] = (c.R - c.B) * 255f;
            }
        float fineL = BandpassP99(luma, sw, sh, 2, 8);
        float medL = BandpassP99(luma, sw, sh, 4, 16);
        int rCoarse = Math.Min(32, Math.Min(sw, sh) / 3);
        float cellL = BandpassP99(luma, sw, sh, 8, rCoarse);
        float cellC = BandpassP99(chroma, sw, sh, 8, rCoarse);
        return (fineL, medL, cellL, cellC);
    }

    private static float BandpassP99(float[] src, int w, int h, int r1, int r2)
    {
        var b1 = BoxBlur(src, w, h, r1);
        var b2 = BoxBlur(src, w, h, r2);
        var diffs = new List<float>((w - 2 * r2) * (h - 2 * r2));
        for (int y = r2; y < h - r2; y++)
            for (int x = r2; x < w - r2; x++)
                diffs.Add(MathF.Abs(b1[y * w + x] - b2[y * w + x]));
        diffs.Sort();
        return diffs.Count > 0 ? diffs[(int)(diffs.Count * 0.99)] : 0f;
    }

    private static float[] BoxBlur(float[] src, int w, int h, int r)
    {
        var tmp = new float[w * h];
        var dst = new float[w * h];
        float inv = 1f / (2 * r + 1);
        for (int y = 0; y < h; y++)
        {
            float acc = 0;
            for (int k = -r; k <= r; k++) acc += src[y * w + Math.Clamp(k, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                tmp[y * w + x] = acc * inv;
                acc += src[y * w + Math.Min(x + r + 1, w - 1)] - src[y * w + Math.Max(x - r, 0)];
            }
        }
        for (int x = 0; x < w; x++)
        {
            float acc = 0;
            for (int k = -r; k <= r; k++) acc += tmp[Math.Clamp(k, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = acc * inv;
                acc += tmp[Math.Min(y + r + 1, h - 1) * w + x] - tmp[Math.Max(y - r, 0) * w + x];
            }
        }
        return dst;
    }

    private static float Luma255(Color4 c) => (0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B) * 255.0f;

    private static (float Rms, float P95, float ChromaRms) QuadraticResidual(Color4[] img, int w, int x0, int y0, int x1, int y1)
    {
        double[,] ata = new double[6, 6];
        double[] atyL = new double[6];
        double[] atyC = new double[6];
        int step = 2;
        double invW = 2.0 / Math.Max(x1 - x0, 1);
        double invH = 2.0 / Math.Max(y1 - y0, 1);
        double[] b = new double[6];

        for (int y = y0; y < y1; y += step)
        {
            double ny = (y - y0) * invH - 1.0;
            for (int x = x0; x < x1; x += step)
            {
                double nx = (x - x0) * invW - 1.0;
                b[0] = 1; b[1] = nx; b[2] = ny; b[3] = nx * nx; b[4] = nx * ny; b[5] = ny * ny;
                var c = img[y * w + x];
                double l = Luma255(c);
                double ch = (c.R - c.B) * 255.0;
                for (int r = 0; r < 6; r++)
                {
                    atyL[r] += b[r] * l;
                    atyC[r] += b[r] * ch;
                    for (int k = 0; k < 6; k++)
                        ata[r, k] += b[r] * b[k];
                }
            }
        }
        var coefL = Solve6(ata, atyL);
        var coefC = Solve6(ata, atyC);

        var absErrs = new List<float>();
        double sumL2 = 0, sumC2 = 0;
        int n = 0;
        for (int y = y0; y < y1; y += step)
        {
            double ny = (y - y0) * invH - 1.0;
            for (int x = x0; x < x1; x += step)
            {
                double nx = (x - x0) * invW - 1.0;
                double fitL = coefL[0] + coefL[1] * nx + coefL[2] * ny + coefL[3] * nx * nx + coefL[4] * nx * ny + coefL[5] * ny * ny;
                double fitC = coefC[0] + coefC[1] * nx + coefC[2] * ny + coefC[3] * nx * nx + coefC[4] * nx * ny + coefC[5] * ny * ny;
                var c = img[y * w + x];
                double eL = Luma255(c) - fitL;
                double eC = (c.R - c.B) * 255.0 - fitC;
                sumL2 += eL * eL;
                sumC2 += eC * eC;
                absErrs.Add((float)Math.Abs(eL));
                n++;
            }
        }
        absErrs.Sort();
        float p95 = absErrs.Count > 0 ? absErrs[(int)(absErrs.Count * 0.95)] : 0f;
        return ((float)Math.Sqrt(sumL2 / Math.Max(n, 1)), p95, (float)Math.Sqrt(sumC2 / Math.Max(n, 1)));
    }

    private static (float MaxDip, int DarkPixels) HorizontalDipMetric(Color4[] img, int w, int x0, int y0, int x1, int y1, int halfWindow, float darkThreshold)
    {
        float maxDip = 0;
        int darkCount = 0;
        for (int y = y0; y < y1; y += 2)
        {
            for (int x = x0 + halfWindow; x < x1 - halfWindow; x += 2)
            {
                float c = Luma255(img[y * w + x]);
                float left = Luma255(img[y * w + x - halfWindow]);
                float right = Luma255(img[y * w + x + halfWindow]);
                float leftMid = Luma255(img[y * w + x - halfWindow / 2]);
                float rightMid = Luma255(img[y * w + x + halfWindow / 2]);
                float baseline = Math.Min(Math.Max(left, leftMid), Math.Max(right, rightMid));
                float dip = baseline - c;
                if (dip > maxDip) maxDip = dip;
                if (dip > darkThreshold) darkCount++;
            }
        }
        return (maxDip, darkCount);
    }

    private static (float MaxDip, int DarkPixels) RingDipMetric(Color4[] img, int w, int x0, int y0, int x1, int y1, int ringRadius, float darkThreshold)
    {
        float maxDip = 0;
        int darkCount = 0;
        for (int y = y0 + ringRadius; y < y1 - ringRadius; y += 2)
        {
            for (int x = x0 + ringRadius; x < x1 - ringRadius; x += 2)
            {
                float c = Luma255(img[y * w + x]);
                float ring = 0.25f * (
                    Luma255(img[y * w + x - ringRadius]) +
                    Luma255(img[y * w + x + ringRadius]) +
                    Luma255(img[(y - ringRadius) * w + x]) +
                    Luma255(img[(y + ringRadius) * w + x]));
                float dip = ring - c;
                if (dip > maxDip) maxDip = dip;
                if (dip > darkThreshold) darkCount++;
            }
        }
        return (maxDip, darkCount);
    }

    private static double[] Solve6(double[,] aIn, double[] bIn)
    {
        double[,] m = new double[6, 7];
        for (int i = 0; i < 6; i++)
        {
            for (int j = 0; j < 6; j++) m[i, j] = aIn[i, j];
            m[i, 6] = bIn[i];
        }
        for (int col = 0; col < 6; col++)
        {
            int piv = col;
            for (int r = col + 1; r < 6; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[piv, col])) piv = r;
            for (int k = col; k <= 6; k++) (m[col, k], m[piv, k]) = (m[piv, k], m[col, k]);
            double div = Math.Abs(m[col, col]) > 1e-12 ? m[col, col] : 1e-12;
            for (int k = col; k <= 6; k++) m[col, k] /= div;
            for (int r = 0; r < 6; r++)
            {
                if (r == col) continue;
                double f = m[r, col];
                for (int k = col; k <= 6; k++) m[r, k] -= f * m[col, k];
            }
        }
        double[] res = new double[6];
        for (int i = 0; i < 6; i++) res[i] = m[i, 6];
        return res;
    }

    [SkippableFact]
    public void GalleryWallAndCreaseAreFreeOfBlotchesAndDarkDots()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "Spatial quality test runs only when STRIDE_TESTS_GPU is set.");
        var game = new SurfelSpatialQualityTest();
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        var s = game.SurfelStats;
        Assert.True(s.Alive > 1000, $"Expected alive surfels in the gallery, got {s.Alive}.");
        Assert.Equal(0, s.SubmergedFloor);
        Assert.Equal(0, s.SubmergedWall);
        Assert.Equal(0, s.NearBlack);

        var front = game.Metrics["WallFront"];
        Assert.True(front.WallBlotchRms < 1.6f, $"Front wall blotch RMS too high: {front.WallBlotchRms:F2}");
        Assert.True(front.IndirectWallRms < 1.8f, $"Front wall indirect RMS too high: {front.IndirectWallRms:F2}");
        Assert.True(front.BandFineLumaP99 < 0.45f, $"Front wall fine-band P99 too high: {front.BandFineLumaP99:F2}");
        Assert.True(front.BandMedLumaP99 < 0.60f, $"Front wall med-band P99 too high: {front.BandMedLumaP99:F2}");
        Assert.True(front.BandCellLumaP99 < 1.15f, $"Front wall cell-band luma P99 too high: {front.BandCellLumaP99:F2}");
        Assert.True(front.BandCellIndLumaP99 < 1.45f, $"Front wall indirect cell-band luma P99 too high: {front.BandCellIndLumaP99:F2}");
        Assert.True(front.BandCellIndChromaP99 < 1.55f, $"Front wall indirect cell-band chroma P99 too high: {front.BandCellIndChromaP99:F2}");
        Assert.True(front.CreaseMaxDip < 5.0f, $"Front wall-floor crease dip too high: {front.CreaseMaxDip:F2}");
        Assert.Equal(0, front.CreaseDarkPixels);
        Assert.True(front.FloorMaxDip < 4.0f, $"Flat floor dark-dot dip too high: {front.FloorMaxDip:F2}");
        Assert.Equal(0, front.FloorDarkPixels);

        var oblique = game.Metrics["WallOblique"];
        Assert.True(oblique.WallBlotchRms < 2.0f, $"Oblique wall blotch RMS too high: {oblique.WallBlotchRms:F2}");
        Assert.True(oblique.IndirectWallRms < 2.0f, $"Oblique wall indirect RMS too high: {oblique.IndirectWallRms:F2}");
        Assert.True(oblique.BandMedLumaP99 < 0.60f, $"Oblique wall med-band P99 too high: {oblique.BandMedLumaP99:F2}");
        Assert.True(oblique.BandCellLumaP99 < 1.40f, $"Oblique wall cell-band luma P99 too high: {oblique.BandCellLumaP99:F2}");
        Assert.True(oblique.BandCellIndChromaP99 < 1.40f, $"Oblique wall indirect cell-band chroma P99 too high: {oblique.BandCellIndChromaP99:F2}");
        Assert.True(oblique.CreaseMaxDip < 6.0f, $"Oblique wall-floor crease dip too high: {oblique.CreaseMaxDip:F2}");
        Assert.Equal(0, oblique.CreaseDarkPixels);

        var upper = game.Metrics["UpperWallCeiling"];
        Assert.True(upper.WallBlotchRms < 2.5f, $"Upper wall blotch RMS too high: {upper.WallBlotchRms:F2}");
        Assert.True(upper.IndirectWallRms < 2.5f, $"Upper wall indirect RMS too high: {upper.IndirectWallRms:F2}");
        Assert.True(upper.BandCellLumaP99 < 1.10f, $"Upper wall cell-band luma P99 too high: {upper.BandCellLumaP99:F2}");
        Assert.True(upper.BandCellIndLumaP99 < 1.45f, $"Upper wall indirect cell-band luma P99 too high: {upper.BandCellIndLumaP99:F2}");
        Assert.True(upper.BandCellIndChromaP99 < 1.95f, $"Upper wall indirect cell-band chroma P99 too high: {upper.BandCellIndChromaP99:F2}");
        Assert.True(upper.CreaseMaxDip < 6.0f, $"Upper wall-ceiling seam dip too high: {upper.CreaseMaxDip:F2}");
        Assert.Equal(0, upper.CreaseDarkPixels);

        var tori = game.Metrics["UpperWallToriClose"];
        Assert.True(tori.BandFineLumaP99 < 0.40f, $"Upper wall close fine-band P99 too high: {tori.BandFineLumaP99:F2}");
        Assert.True(tori.BandMedLumaP99 < 0.60f, $"Upper wall close med-band P99 too high: {tori.BandMedLumaP99:F2}");
        Assert.True(tori.BandCellLumaP99 < 0.90f, $"Upper wall close cell-band luma P99 too high: {tori.BandCellLumaP99:F2}");
        Assert.True(tori.BandCellIndLumaP99 < 1.40f, $"Upper wall close indirect cell-band luma P99 too high: {tori.BandCellIndLumaP99:F2}");
        Assert.True(tori.TorusRippleP99 < 0.95f, $"Curved foreground torus ripple P99 too high: {tori.TorusRippleP99:F2}");
        Assert.True(tori.TorusIndRippleP99 < 2.75f, $"Curved foreground torus indirect ripple P99 too high: {tori.TorusIndRippleP99:F2}");

        var ceilingHalo = game.LampHaloMetrics["LampClose"];
        Assert.True(ceilingHalo.Rebound < 0.0f, $"Ceiling lamp halo showed a non-monotonic box step (rebound={ceilingHalo.Rebound:F2}).");
        Assert.True(ceilingHalo.Kink2 < 4.0f, $"Ceiling lamp halo showed a sharp box-edge kink ({ceilingHalo.Kink2:F2}).");
        var sconceHalo = game.LampHaloMetrics["WallSconce"];
        Assert.True(sconceHalo.Rebound < 0.0f, $"Wall sconce halo showed a non-monotonic box step (rebound={sconceHalo.Rebound:F2}).");
        Assert.True(sconceHalo.Kink2 < 2.5f, $"Wall sconce halo showed a sharp box-edge kink ({sconceHalo.Kink2:F2}).");
    }

    [SkippableFact]
    public void ApproachingWallKeepsSmoothBrightnessWithoutFlashes()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "Approach stability test runs only when STRIDE_TESTS_GPU is set.");
        var game = new FastApproachGame();
        RunGameTest(game);
        Skip.If(!game.HasRenderer, "The device cannot trace rays inline with bindless tables.");

        Assert.True(game.MinWallSurfels >= 8, $"Back wall lost surfel coverage during fast approach: min surfels={game.MinWallSurfels}.");
        Assert.True(game.MaxAbsDelta < 2.2f, $"Wall brightness flashed during fast approach: max |dL|={game.MaxAbsDelta:F2} (drop={game.MaxDrop:F2}).");
        Assert.True(game.MaxDrop > -1.8f, $"Wall brightness dipped sharply during fast approach: max drop={game.MaxDrop:F2}.");
        Assert.True(game.MinAvgSamples >= 90f && game.MinAvgSamples < float.MaxValue, $"Wall surfel history collapsed during fast approach: min avg samples={game.MinAvgSamples:F1}.");
    }

    [SkippableFact]
    public void RetreatingToFarDistanceKeepsCoverageAndWallBrightness()
    {
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRIDE_TESTS_GPU")), "Distance retreat test runs only when STRIDE_TESTS_GPU is set.");
        var game = new DistanceRetreatGame();
        RunGameTest(game);
        Skip.If(!game.HasRenderer, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(3, game.FarResults.Count);
        foreach (var (name, smallBack, bigBack, hotOuter, wallLuma, sconceCyan) in game.FarResults)
        {
            Assert.Equal(0, smallBack);
            Assert.Equal(0, hotOuter);
            Assert.True(bigBack >= 40, $"{name}: expected >= 40 distance-scaled surfels on back wall, got {bigBack}.");
            Assert.True(wallLuma > 80f, $"{name}: upper back wall indirect luminance collapsed ({wallLuma:F1}).");
            Assert.True(sconceCyan > 12f, $"{name}: right cobalt wall cyan sconce glow vanished ({sconceCyan:F1}).");
        }
        float minWall = game.FarResults.Min(r => r.WallIndirectLuma);
        float maxWall = game.FarResults.Max(r => r.WallIndirectLuma);
        Assert.True(maxWall - minWall < 28f, $"Upper back wall indirect brightness shifted too much across distances: {minWall:F1}..{maxWall:F1}.");
    }

    // Walks close inside the atrium to spawn dense surfels, then retreats to 24..36 m to verify octave thinning and lighting stability
    private sealed class DistanceRetreatGame : RayTracingGameTestBase
    {
        private static readonly (string Name, Vector3 Pos, float Pitch, int Frames)[] Stages =
        [
            ("InsideWall", new Vector3(0f, 1.65f, -8.5f), -0.06f, 45),
            ("InsideMid", new Vector3(0f, 3.0f, 2.0f), -0.05f, 35),
            ("Far24", new Vector3(0f, 5.2f, 24.0f), -0.14f, 60),
            ("Far30", new Vector3(0f, 5.8f, 30.0f), -0.14f, 60),
            ("Far36", new Vector3(0f, 6.2f, 36.0f), -0.14f, 60),
        ];

        private RealisticScene? content;
        private Entity? cameraEntity;

        public DistanceRetreatGame()
        {
            GraphicsDeviceManager.PreferredBackBufferWidth = 1280;
            GraphicsDeviceManager.PreferredBackBufferHeight = 720;
            GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
        }

        protected override bool UsesPostEffects => true;

        protected override int CheckedFrame => Stages.Sum(s => s.Frames + 1) + 1;

        public bool HasRenderer => Renderer is not null;

        public List<(string Name, int SmallBack, int BigBack, int HotOuter, float WallIndirectLuma, float SconceCyan)> FarResults { get; } = [];

        private static (int StageIdx, int Local) Locate(int frame)
        {
            int acc = 0;
            for (int i = 0; i < Stages.Length; i++)
            {
                int len = Stages[i].Frames + 1;
                if (frame < acc + len)
                    return (i, frame - acc);
                acc += len;
            }
            return (Stages.Length - 1, Stages[^1].Frames);
        }

        protected override void SetUpScene()
        {
            Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
            Renderer.MSAALevel = MultisampleCount.X4;
            Renderer.Clear.Color = new Color4(0.38f, 0.52f, 0.72f, 1);
            content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
            content.Animate(0);
            TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
            if ((Renderer.PostEffects as PostProcessingEffects)?.ColorTransforms.Transforms.Get<ToneMap>() is { } toneMap)
            {
                toneMap.AutoExposure = false;
                toneMap.AutoKeyValue = false;
                toneMap.Exposure = FixedExposure;
            }
            cameraEntity = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
            var camera = cameraEntity.Get<CameraComponent>();
            camera.Projection = CameraProjectionMode.Perspective;
            camera.VerticalFieldOfView = 60;
            camera.NearClipPlane = 0.1f;
            camera.FarClipPlane = 120;
        }

        protected override void Update(GameTime gameTime)
        {
            base.Update(gameTime);
            if (Renderer is null || cameraEntity is null)
                return;
            var (si, local) = Locate(FrameGameSystem.CurrentFrame);
            var stage = Stages[si];
            cameraEntity.Transform.Position = stage.Pos;
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0, stage.Pitch, 0);
            Renderer.DebugView = (si >= 2 && local == stage.Frames) ? RayTracingDebugView.IndirectDiffuse : RayTracingDebugView.None;
        }

        protected override void Draw(GameTime gameTime)
        {
            base.Draw(gameTime);
            if (Renderer is null || cameraEntity is null)
                return;
            var (si, local) = Locate(FrameGameSystem.CurrentFrame);
            var stage = Stages[si];
            if (si < 2 || local != stage.Frames || FarResults.Count != si - 2)
                return;

            using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
            var swap = image.Description.Format is PixelFormat.B8G8R8A8_UNorm or PixelFormat.B8G8R8A8_UNorm_SRgb;
            var pixels = image.PixelBuffer[0].GetPixels<Color>().Select(c => (swap ? new Color(c.B, c.G, c.R, c.A) : c).ToColor4()).ToArray();
            int w = image.Description.Width, h = image.Description.Height;

            // Project exact world-space probe points on the upper back wall and next to the right cobalt wall sconce
            var cam = cameraEntity.Get<CameraComponent>();
            cam.Update();
            var wallLuma = SampleWorldPatch(pixels, w, h, cam.ViewProjectionMatrix, new Vector3(0f, 5.8f, -13.7f), c => Luma255(c));
            var sconceCyan = SampleWorldPatch(pixels, w, h, cam.ViewProjectionMatrix, new Vector3(13.4f, 3.2f, 4.0f), c => (c.B - c.R) * 255f);

            int smallBack = 0, bigBack = 0, hotOuter = 0;
            if (Renderer.SurfelGI is { } gi)
            {
                var states = gi.States.GetData<Vector4>(GraphicsContext.CommandList);
                for (int i = 0; i + 3 < states.Length; i += 4)
                {
                    var w0 = states[i]; var w1 = states[i + 1]; var w2 = states[i + 2];
                    if (BitConverter.SingleToUInt32Bits(w1.W) == 0u) continue;
                    float luma = 0.2126f * w2.X + 0.7152f * w2.Y + 0.0722f * w2.Z;
                    if (w0.W >= 0.45f && w2.W >= 16.0f && luma > 4.0f)
                        hotOuter++;
                    if (w1.Z > 0.9f && w0.Z < -13.5f)
                    {
                        // Thinning grows a surfel once it falls below about 0.42 times the radius for its distance
                        var distance = Vector3.Distance(new Vector3(w0.X, w0.Y, w0.Z), stage.Pos);
                        if (w0.W < 0.4f * distance * Renderer.GlobalIllumination.SurfelScreenRadius) smallBack++; else bigBack++;
                    }
                }
            }
            FarResults.Add((stage.Name, smallBack, bigBack, hotOuter, wallLuma, sconceCyan));
        }

        private static float SampleWorldPatch(Color4[] pixels, int w, int h, Matrix viewProj, Vector3 worldPos, Func<Color4, float> metric)
        {
            var clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
            int cx = Math.Clamp((int)((clip.X / clip.W * 0.5f + 0.5f) * w), 8, w - 9);
            int cy = Math.Clamp((int)((0.5f - clip.Y / clip.W * 0.5f) * h), 8, h - 9);
            float sum = 0;
            int n = 0;
            for (int dy = -6; dy <= 6; dy++)
                for (int dx = -6; dx <= 6; dx++)
                { sum += metric(pixels[(cy + dy) * w + (cx + dx)]); n++; }
            return sum / Math.Max(n, 1);
        }
    }

    // Flies quickly toward the upper back wall (0.5 m/frame) to verify smooth surfel handoff without dark/bright flashes
    private sealed class FastApproachGame : RayTracingGameTestBase
    {
        private const int SettleFrames = 40;
        private const int FlyFrames = 72;
        private RealisticScene? content;
        private Entity? cameraEntity;
        private readonly float[] prevLuma = [-1f, -1f, -1f];
        private static readonly Vector3[] ProbePoints = [new(0f, 5.8f, -13.7f), new(-3.0f, 5.8f, -13.7f), new(3.0f, 5.8f, -13.7f)];

        public FastApproachGame()
        {
            GraphicsDeviceManager.PreferredBackBufferWidth = 1280;
            GraphicsDeviceManager.PreferredBackBufferHeight = 720;
            GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
        }

        protected override bool UsesPostEffects => true;

        protected override int CheckedFrame => SettleFrames + FlyFrames + 4;

        public bool HasRenderer => Renderer is not null;

        public float MaxAbsDelta { get; private set; }

        public float MaxDrop { get; private set; }

        public float MinAvgSamples { get; private set; } = float.MaxValue;

        public int MinWallSurfels { get; private set; } = int.MaxValue;

        protected override void SetUpScene()
        {
            Renderer.GlobalIllumination.ApplyPreset(SurfelGIQuality.Medium);
            Renderer.MSAALevel = MultisampleCount.X4;
            Renderer.Clear.Color = new Color4(0.38f, 0.52f, 0.72f, 1);
            content = RealisticScene.Build(TestScene, GraphicsDevice, Services);
            content.Animate(0);
            TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1.0f } });
            if ((Renderer.PostEffects as PostProcessingEffects)?.ColorTransforms.Transforms.Get<ToneMap>() is { } toneMap)
            {
                toneMap.AutoExposure = false;
                toneMap.AutoKeyValue = false;
                toneMap.Exposure = FixedExposure;
            }
            cameraEntity = TestScene.Entities.First(e => e.Get<CameraComponent>() is not null);
            var camera = cameraEntity.Get<CameraComponent>();
            camera.Projection = CameraProjectionMode.Perspective;
            camera.VerticalFieldOfView = 60;
            camera.NearClipPlane = 0.1f;
            camera.FarClipPlane = 120;
        }

        protected override void Update(GameTime gameTime)
        {
            base.Update(gameTime);
            if (Renderer is null || cameraEntity is null)
                return;
            int f = FrameGameSystem.CurrentFrame;
            float z = f < SettleFrames ? 28.0f : Math.Max(-8.0f, 28.0f - (f - SettleFrames) * 0.50f);
            cameraEntity.Transform.Position = new Vector3(0f, 5.6f, z);
            cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(0f, -0.02f, 0f);
            Renderer.DebugView = RayTracingDebugView.None;
        }

        protected override void Draw(GameTime gameTime)
        {
            base.Draw(gameTime);
            if (Renderer is null || cameraEntity is null)
                return;
            int f = FrameGameSystem.CurrentFrame;
            if (f < SettleFrames || f > SettleFrames + FlyFrames)
                return;

            using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
            var swap = image.Description.Format is PixelFormat.B8G8R8A8_UNorm or PixelFormat.B8G8R8A8_UNorm_SRgb;
            var pixels = image.PixelBuffer[0].GetPixels<Color>().Select(c => (swap ? new Color(c.B, c.G, c.R, c.A) : c).ToColor4()).ToArray();
            int w = image.Description.Width, h = image.Description.Height;
            var cam = cameraEntity.Get<CameraComponent>();
            cam.Update();
            for (int p = 0; p < ProbePoints.Length; p++)
            {
                float l = SampleWorldPatch(pixels, w, h, cam.ViewProjectionMatrix, ProbePoints[p]);
                if (prevLuma[p] >= 0f)
                {
                    float d = l - prevLuma[p];
                    MaxAbsDelta = MathF.Max(MaxAbsDelta, MathF.Abs(d));
                    MaxDrop = MathF.Min(MaxDrop, d);
                }
                prevLuma[p] = l;
            }
            if (Renderer.SurfelGI is { } gi)
            {
                var st = gi.States.GetData<Vector4>(GraphicsContext.CommandList);
                int cnt = 0; float sSum = 0;
                for (int i = 0; i + 3 < st.Length; i += 4)
                {
                    var w0 = st[i]; var w1 = st[i + 1]; var w2 = st[i + 2];
                    if (BitConverter.SingleToUInt32Bits(w1.W) == 0u) continue;
                    if (w1.Z > 0.9f && w0.Z < -13.5f && w0.Y > 4.2f && w0.Y < 7.4f && MathF.Abs(w0.X) < 5.0f)
                    { cnt++; sSum += w2.W; }
                }
                MinWallSurfels = Math.Min(MinWallSurfels, cnt);
                if (cnt > 0)
                    MinAvgSamples = MathF.Min(MinAvgSamples, sSum / cnt);
            }
        }

        private static float SampleWorldPatch(Color4[] pixels, int w, int h, Matrix viewProj, Vector3 worldPos)
        {
            var clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
            int cx = Math.Clamp((int)((clip.X / clip.W * 0.5f + 0.5f) * w), 8, w - 9);
            int cy = Math.Clamp((int)((0.5f - clip.Y / clip.W * 0.5f) * h), 8, h - 9);
            float sum = 0; int n = 0;
            for (int dy = -6; dy <= 6; dy++)
                for (int dx = -6; dx <= 6; dx++)
                { sum += Luma255(pixels[(cy + dy) * w + (cx + dx)]); n++; }
            return sum / Math.Max(n, 1);
        }
    }
}
