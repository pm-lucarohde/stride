// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks that the quality preset and the budget properties stay consistent when saved values are loaded back.</summary>
public class SurfelGISettingsTest
{
    [Fact]
    public void BudgetThePresetDoesNotGiveMakesTheSettingsCustom()
    {
        var settings = new SurfelGISettings { Quality = SurfelGIQuality.High };
        Assert.Equal(262144, settings.MaxSurfels);

        // Back to the default value, which is not saved: loading must not apply the preset over it
        settings.MaxSurfels = 131072;
        Assert.Equal(SurfelGIQuality.Custom, settings.Quality);
    }

    [Fact]
    public void LoadingThePresetValuesKeepsThePreset()
    {
        // Members load in order: the preset first, then the values it set, which were saved since they are not the defaults
        var settings = new SurfelGISettings { Quality = SurfelGIQuality.High, MaxSurfels = 262144, SurfelRayBudget = 262144, SurfelRayLength = 30.0f };
        Assert.Equal(SurfelGIQuality.High, settings.Quality);
    }
}
