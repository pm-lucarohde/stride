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
}
