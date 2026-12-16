// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using Xunit;

using Stride.Graphics;
using Stride.Rendering;

namespace Stride.Engine.Tests;

/// <summary>Checks the render target extensions that a validated stage gives its effects.</summary>
public class RenderOutputValidatorTest
{
    [Fact]
    public void DepthOnlyStageDeclaresNoRenderTarget()
    {
        var stage = new RenderStage("DepthOnly", "DepthOnly");
        var validator = stage.OutputValidator;
        validator.BeginCustomValidation(PixelFormat.D24_UNorm_S8_UInt);
        validator.EndCustomValidation();

        // ShadingBase writes one target unless the stage says it has none
        var targetCount = validator.ShaderSource.Macros.Single(macro => macro.Name == "STRIDE_RENDER_TARGET_COUNT");
        Assert.Equal("0", targetCount.Definition);
        Assert.Equal(0, stage.Output.RenderTargetCount);

        // Only a prepass that keeps the permutations of an unvalidated stage drops them
        validator.ClearExtensionsIfDepthOnly();
        Assert.Null(validator.ShaderSource);
    }
}
