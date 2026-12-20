// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
using Stride.Rendering.Lights;
using Stride.Rendering.Skyboxes;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Verifies analytical hemisphere guiding PDF math against SurfelCommon.HemisphereDecode.</summary>
public class SurfelGIMathTest
{
    private static Vector3 HemisphereDecode(float u, float v)
    {
        var ox = u * 2.0f - 1.0f;
        var oy = v * 2.0f - 1.0f;
        var px = (ox + oy) * 0.5f;
        var py = (ox - oy) * 0.5f;
        var z = MathF.Max(1.0f - MathF.Abs(px) - MathF.Abs(py), 0.0f);
        return Vector3.Normalize(new Vector3(px, py, z));
    }

    [Fact]
    public void OctahedralHemisphereJacobianIntegratesToTwoPiAndConservesEnergy()
    {
        // Midpoint quadrature over [0,1]^2 matching the 6x6 guiding grid cells
        const int Subdivisions = 240;
        const double Du = 1.0 / Subdivisions;
        const double CellArea = Du * Du;

        double solidAngle = 0.0;
        double diffuseEstimator = 0.0;
        for (int iy = 0; iy < Subdivisions; iy++)
        {
            var v = (float)((iy + 0.5) * Du);
            for (int ix = 0; ix < Subdivisions; ix++)
            {
                var u = (float)((ix + 0.5) * Du);
                var d = HemisphereDecode(u, v);
                double l1 = Math.Abs(d.X) + Math.Abs(d.Y) + Math.Max(d.Z, 0.0);
                double jacobian = 2.0 * l1 * l1 * l1;
                double guidePdfUniform = 1.0 / jacobian;

                solidAngle += jacobian * CellArea;
                diffuseEstimator += (Math.Max(d.Z, 0.0) / (Math.PI * guidePdfUniform)) * CellArea;
            }
        }

        Assert.InRange(solidAngle, 2.0 * Math.PI - 1e-3, 2.0 * Math.PI + 1e-3);
        Assert.InRange(diffuseEstimator, 1.0 - 1e-3, 1.0 + 1e-3);
    }

    [Fact]
    public void SpotLightUsesHalfConeAnglesAndNullSkyCoefficientsDoNotThrow()
    {
        using var lighting = new RayTracingLighting();
        var lights = new RenderLightCollection
        {
            new RenderLight
            {
                Type = new LightSpot { Range = 10f, AngleInner = 60f, AngleOuter = 120f },
                Color = new Color3(1f, 1f, 1f),
                Direction = -Vector3.UnitY,
            },
            new RenderLight
            {
                Type = new LightSkybox { Skybox = new Skybox() },
                Intensity = 1f,
                WorldMatrix = Matrix.Identity,
            },
        };

        lighting.Update(lights);

        var rows = lighting.LocalLightRows;
        Assert.Equal(4, rows.Length);
        var expectedCosOuter = MathF.Cos(MathUtil.DegreesToRadians(60f));
        var expectedCosInner = MathF.Cos(MathUtil.DegreesToRadians(30f));
        Assert.InRange(rows[2].W, expectedCosOuter - 1e-5f, expectedCosOuter + 1e-5f);
        Assert.InRange(rows[3].X, 1f / (expectedCosInner - expectedCosOuter) - 1e-4f, 1f / (expectedCosInner - expectedCosOuter) + 1e-4f);
    }

    [Fact]
    public void EmissiveNeeMisConservesEnergyForSurfelsAndProbes()
    {
        // Centered 1x1 square emitter at z = 2.0 facing -Z above a receiver at origin facing +Z
        const double HalfSide = 0.5;
        const double Height = 2.0;
        const double Area = 4.0 * HalfSide * HalfSide;
        const double AreaPdf = 1.0 / Area;
        var a = HalfSide / Height;
        var exactFormFactor = (4.0 / Math.PI) * (a / Math.Sqrt(1.0 + a * a)) * Math.Atan(a / Math.Sqrt(1.0 + a * a));

        var rng = new Random(42);
        const int Samples = 40_000;
        const double ProbeSpherePdf = 1.0 / (4.0 * Math.PI);
        double surfelNee = 0.0, surfelHemi = 0.0;
        double probeNee = 0.0, probeSphere = 0.0;

        for (int i = 0; i < Samples; i++)
        {
            // 16-candidate RIS NEE for surfels (matching SampleSurfelEmissive)
            double sWeightSum = 0.0, sWinner = 0.0;
            for (int c = 0; c < 16; c++)
            {
                var ex = (rng.NextDouble() * 2.0 - 1.0) * HalfSide;
                var ey = (rng.NextDouble() * 2.0 - 1.0) * HalfSide;
                var distSq = ex * ex + ey * ey + Height * Height;
                var cos = Height / Math.Sqrt(distSq);
                var neePdf = AreaPdf * distSq / cos;
                var contrib = (cos / Math.PI) / (neePdf + Math.Max(cos, 0.01) / Math.PI);
                sWeightSum += contrib;
                if (rng.NextDouble() * sWeightSum <= contrib)
                    sWinner = contrib;
            }
            if (sWinner > 0.0)
                surfelNee += sWinner * ((sWeightSum / 16.0) / sWinner);

            // 8-candidate RIS NEE for probes (matching SampleProbeEmissive + cosine weighting)
            double pWeightSum = 0.0, pWinner = 0.0, pWinnerCos = 0.0;
            for (int c = 0; c < 8; c++)
            {
                var ex = (rng.NextDouble() * 2.0 - 1.0) * HalfSide;
                var ey = (rng.NextDouble() * 2.0 - 1.0) * HalfSide;
                var distSq = ex * ex + ey * ey + Height * Height;
                var cos = Height / Math.Sqrt(distSq);
                var neePdf = AreaPdf * distSq / cos;
                var flux = 1.0 / (Math.PI * (neePdf + ProbeSpherePdf));
                pWeightSum += flux;
                if (rng.NextDouble() * pWeightSum <= flux)
                {
                    pWinner = flux;
                    pWinnerCos = cos;
                }
            }
            if (pWinner > 0.0)
                probeNee += pWinnerCos * pWinner * ((pWeightSum / 8.0) / pWinner);

            // Cosine-weighted hemisphere ray for surfels
            var u1 = rng.NextDouble();
            var u2 = rng.NextDouble();
            var phi = 2.0 * Math.PI * u1;
            var cosTheta = Math.Sqrt(1.0 - u2);
            var sinTheta = Math.Sqrt(u2);
            var dx = Math.Cos(phi) * sinTheta;
            var dy = Math.Sin(phi) * sinTheta;
            if (cosTheta > 1e-6)
            {
                var t = Height / cosTheta;
                var hx = dx * t;
                var hy = dy * t;
                if (Math.Abs(hx) <= HalfSide && Math.Abs(hy) <= HalfSide)
                {
                    var hitNeePdf = AreaPdf * (t * t) / cosTheta;
                    var hitHemiPdf = Math.Max(cosTheta, 0.01) / Math.PI;
                    surfelHemi += hitHemiPdf / (hitHemiPdf + hitNeePdf);
                }
            }

            // Uniform sphere ray for probes (weight 4*cos(theta) matches (1/Pi)*int L*cos dOmega over 4*Pi)
            var sz = rng.NextDouble() * 2.0 - 1.0;
            var sphi = 2.0 * Math.PI * rng.NextDouble();
            var sr = Math.Sqrt(Math.Max(0.0, 1.0 - sz * sz));
            if (sz > 1e-6)
            {
                var t = Height / sz;
                var hx = Math.Cos(sphi) * sr * t;
                var hy = Math.Sin(sphi) * sr * t;
                if (Math.Abs(hx) <= HalfSide && Math.Abs(hy) <= HalfSide)
                {
                    var hitNeePdf = AreaPdf * (t * t) / sz;
                    var wHemi = ProbeSpherePdf / (ProbeSpherePdf + hitNeePdf);
                    probeSphere += 4.0 * sz * wHemi;
                }
            }
        }

        var surfelTotal = (surfelNee + surfelHemi) / Samples;
        var probeTotal = (probeNee + probeSphere) / Samples;
        Assert.InRange(surfelTotal, exactFormFactor * 0.98, exactFormFactor * 1.02);
        Assert.InRange(probeTotal, exactFormFactor * 0.98, exactFormFactor * 1.02);
    }
}
