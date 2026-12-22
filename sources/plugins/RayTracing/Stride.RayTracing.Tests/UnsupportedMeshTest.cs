// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Games;
using Stride.Graphics;
using Stride.Rendering.Materials.ComputeColors;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks that a mesh the ray tracing scene cannot read enters it once its draw gets a layout the scene supports.</summary>
public class UnsupportedMeshTest : RayTracingGameTestBase
{
    private const int FixFrame = 5;

    private MeshDraw draw;
    private int instancesBefore = -1, instancesAfter = -1;

    protected override int CheckedFrame => 10;

    protected override void SetUpScene()
    {
        var plane = AddPlane(Vector3.Zero, 2, new ComputeColor(Color4.White));
        draw = plane.Get<ModelComponent>().Model.Meshes.Single().Draw;
        draw.PrimitiveType = PrimitiveType.TriangleStrip;
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        if (Renderer is null || FrameGameSystem.CurrentFrame != FixFrame)
            return;
        instancesBefore = Renderer.Scene.InstanceCount;
        draw.PrimitiveType = PrimitiveType.TriangleList;
    }

    protected override void OnCheckedFrame() => instancesAfter = Renderer.Scene.InstanceCount;

    [SkippableFact]
    public void MeshEntersSceneOnceItsLayoutIsSupported()
    {
        var game = new UnsupportedMeshTest();
        RunGameTest(game);
        Skip.If(game.Renderer is null, "The device cannot trace rays inline with bindless tables.");

        Assert.Equal(0, game.instancesBefore);
        Assert.Equal(1, game.instancesAfter);
    }
}
