// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Renders a white plane under an open ambient sky, with and without a surfel GI light.</summary>
public class LightSurfelGITest : RayTracingGameTestBase
{
    private static readonly Color3 Sky = new(0.2f, 0.2f, 0.2f);
    private static readonly Vector3 Offset = new(-3.5f, -3.5f, 0);

    private readonly bool withLight;

    public LightSurfelGITest() : this(true)
    {
    }

    private LightSurfelGITest(bool withLight)
    {
        this.withLight = withLight;
    }

    protected override void SetUpScene()
    {
        var settings = Renderer.GlobalIllumination;
        // The grid reaches from the camera at z = 5 past the plane at z = 0
        settings.ProbeGridSize = new Int3(4, 4, 12);
        settings.ProbeLevels = 1;
        settings.ProbesPerFrame = 192;
        settings.ProbeHysteresis = 0;
        AddAmbientLight(Sky);
        // Camera and plane move to negative x and y, so every probe around the plane has negative cells
        TestScene.Entities.First(e => e.Get<CameraComponent>() is not null).Transform.Position += Offset;
        AddPlane(Offset, 1, new ComputeColor(Color4.White));
        if (withLight)
            TestScene.Entities.Add(new Entity { new LightComponent { Type = new LightSurfelGI(), Intensity = 1 } });
    }

    // The ambient light lights the plane once; the probes in front of it see the same sky, so the GI light doubles it
    [SkippableFact]
    public void SurfelGILightAddsTheIrradianceOfTheProbes()
    {
        var without = new LightSurfelGITest(withLight: false);
        RunGameTest(without);
        Skip.If(without.Renderer is null, "The device cannot trace rays inline with bindless tables.");
        var with = new LightSurfelGITest();
        RunGameTest(with);

        var plain = without.Pixel(Size / 2, Size / 2);
        var lit = with.Pixel(Size / 2, Size / 2);
        // Light colors are sRGB and the game renders in linear space
        Assert.Equal(Sky.ToLinear().R, plain.R, 0.01f);
        Assert.InRange(lit.R / plain.R, 1.8f, 2.1f);
    }
}
