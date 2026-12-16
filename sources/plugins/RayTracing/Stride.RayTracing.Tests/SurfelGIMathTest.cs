// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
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
}
