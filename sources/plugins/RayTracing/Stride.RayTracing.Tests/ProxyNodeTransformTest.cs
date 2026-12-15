// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Mathematics;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks that proxy meshes are placed by their nodes, below the entity's world matrix.</summary>
public class ProxyNodeTransformTest
{
    [Fact]
    public void NodesChainBelowARootThatTakesTheEntityTransform()
    {
        var model = new Model
        {
            Skeleton = new Skeleton
            {
                Nodes =
                [
                    Node(-1, new Vector3(5, 0, 0), 1),
                    Node(0, new Vector3(1, 2, 3), 1),
                    Node(1, Vector3.Zero, 2),
                ],
            },
        };

        var matrices = RayTracingScene.NodeMatricesFromRoot(model);

        Assert.Equal(Matrix.Identity, matrices[0]);
        Assert.Equal(Matrix.Translation(1, 2, 3), matrices[1]);
        Assert.Equal(Matrix.Scaling(2) * Matrix.Translation(1, 2, 3), matrices[2]);
        Assert.Equal([Matrix.Identity], RayTracingScene.NodeMatricesFromRoot(new Model()));
    }

    private static ModelNodeDefinition Node(int parent, Vector3 position, float scale) => new()
    {
        ParentIndex = parent,
        Transform = new TransformTRS { Position = position, Rotation = Quaternion.Identity, Scale = new Vector3(scale) },
    };
}
