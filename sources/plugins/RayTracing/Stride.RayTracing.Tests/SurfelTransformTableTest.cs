// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Generic;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Rendering.RayTracing.SurfelGI;
using Xunit;

namespace Stride.Rendering.RayTracing.Tests;

/// <summary>Checks the per-frame transform deltas that move surfels with their meshes.</summary>
public class SurfelTransformTableTest
{
    private const int Lifetime = 60;

    [Fact]
    public void MeshThatStopsUpdatingHoldsItsSurfelsStill()
    {
        var table = new SurfelTransformTable(null);
        var (models, mesh) = OneMesh();

        table.Update(models, 1, Lifetime);
        var id = (int)table.GetTransformId(mesh);
        mesh.World = Matrix.Translation(1, 0, 0);
        table.Update(models, 2, Lifetime);
        Assert.Equal(new Vector3(1, 0, 0), table.GetDeltaTranslation(id));

        mesh.Enabled = false;
        table.Update(models, 3, Lifetime);
        Assert.Equal(Vector3.Zero, table.GetDeltaTranslation(id));
    }

    [Fact]
    public void FreedIdWaitsUntilItsSurfelsAreRecycled()
    {
        var table = new SurfelTransformTable(null);
        var (models, mesh) = OneMesh();
        table.Update(models, 1, Lifetime);
        var oldId = table.GetTransformId(mesh);

        // The entry expires after 120 unused frames; a new mesh before the surfel lifetime passes gets another ID
        models.Clear();
        table.Update(models, 130, Lifetime);
        var (newModels, newMesh) = OneMesh();
        table.Update(newModels, 140, Lifetime);
        Assert.NotEqual(oldId, table.GetTransformId(newMesh));

        var (laterModels, laterMesh) = OneMesh();
        table.Update(laterModels, 130 + Lifetime + 1, Lifetime);
        Assert.Equal(oldId, table.GetTransformId(laterMesh));
    }

    private static (Dictionary<ModelComponent, RenderModel> Models, RenderMesh Mesh) OneMesh()
    {
        var mesh = new RenderMesh();
        var renderModel = new RenderModel
        {
            Meshes = [mesh],
            Materials = [new RenderModel.MaterialInfo { MeshStartIndex = 0, MeshCount = 1 }],
        };
        return (new Dictionary<ModelComponent, RenderModel> { [new ModelComponent()] = renderModel }, mesh);
    }
}
