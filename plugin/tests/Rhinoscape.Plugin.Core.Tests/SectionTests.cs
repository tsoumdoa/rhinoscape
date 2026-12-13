using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin.Core.Tests;

public class SectionClipperTests
{
    /// <summary>Vertical 1 x 2 quad in the XZ plane, z from -1 to 1, normals -Y, uv = (x, (z+1)/2).</summary>
    internal static MeshRecord Wall(float z0 = -1, float z1 = 1) => MeshBuilder.FromRhinoFaces(
        new float[] { 0, 0, z0, 1, 0, z0, 1, 0, z1, 0, 0, z1 },
        new float[] { 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0 },
        new float[] { 0, 0, 1, 0, 1, 1, 0, 1 },
        new[] { 0, 1, 2, 3 })!;

    private static readonly SectionPlane CutAtZ0 = new(new Vec3(0, 0, 0), new Vec3(0, 0, -1));

    private static double Area(MeshRecord m)
    {
        double a = 0;
        var p = m.Positions;
        for (int t = 0; t < m.Indices.Length; t += 3)
        {
            Vec3 V(uint i) => new(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);
            var A = V(m.Indices[t]); var B = V(m.Indices[t + 1]); var C = V(m.Indices[t + 2]);
            a += (B - A).Cross(C - A).Length * 0.5;
        }
        return a;
    }

    private static IEnumerable<int> Vertices(MeshRecord m) => Enumerable.Range(0, (int)m.VertexCount);

    [Theory]
    [InlineData(1, SectionClipKind.Drop, SectionClipKind.Keep)]
    [InlineData(-1, SectionClipKind.Keep, SectionClipKind.Drop)]
    public void Rhino_keeps_the_half_space_along_the_plane_Z_axis(
        double z, SectionClipKind below, SectionClipKind above)
    {
        var plane = new SectionPlane(new Vec3(0, 0, 2), new Vec3(0, 0, z));
        Assert.Equal(below, SectionClipper.Clip(Wall(0, 1), Matrix.Identity(), plane).Kind);
        Assert.Equal(above, SectionClipper.Clip(Wall(3, 4), Matrix.Identity(), plane).Kind);
    }

    [Fact]
    public void Mesh_wholly_on_the_kept_side_is_kept_as_is_and_wholly_removed_is_dropped()
    {
        Assert.Equal(SectionClipKind.Keep, SectionClipper.Clip(Wall(-3, -1), Matrix.Identity(), CutAtZ0).Kind);
        Assert.Equal(SectionClipKind.Drop, SectionClipper.Clip(Wall(1, 3), Matrix.Identity(), CutAtZ0).Kind);
        // Touching the plane counts as kept, without slivers or a new mesh.
        Assert.Equal(SectionClipKind.Keep, SectionClipper.Clip(Wall(-2, 0), Matrix.Identity(), CutAtZ0).Kind);
        Assert.Equal(SectionClipKind.Drop, SectionClipper.Clip(Wall(0.5f, 2), Matrix.Identity(), CutAtZ0).Kind);
    }

    [Fact]
    public void Cut_mesh_keeps_the_lower_half_with_interpolated_normals_and_uvs()
    {
        var r = SectionClipper.Clip(Wall(), Matrix.Identity(), CutAtZ0);
        Assert.Equal(SectionClipKind.Clipped, r.Kind);
        var m = r.Mesh!;
        Assert.Equal(1.0, Area(m), 6);                 // half of the 1 x 2 wall
        Assert.Equal(5u, m.VertexCount);               // 2 kept corners + 3 cut edges (diagonal vertex shared)
        Assert.All(Vertices(m), i => Assert.True(m.Positions[i * 3 + 2] <= 1e-6f));
        Assert.True(m.HasNormals && m.HasUvs);
        foreach (var i in Vertices(m))
        {
            Assert.Equal(-1f, m.Normals![i * 3 + 1], 6);
            float z = m.Positions[i * 3 + 2];
            Assert.Equal(m.Positions[i * 3], m.Uvs![i * 2], 6);        // u = x
            Assert.Equal((z + 1) / 2, m.Uvs[i * 2 + 1], 6);              // v = (z+1)/2: 0.5 on the cut
        }
        // Winding preserved: triangles still face -Y like the source quad.
        var p = m.Positions;
        for (int t = 0; t < m.Indices.Length; t += 3)
        {
            Vec3 V(uint i) => new(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);
            var n = (V(m.Indices[t + 1]) - V(m.Indices[t])).Cross(V(m.Indices[t + 2]) - V(m.Indices[t]));
            Assert.True(n.Y < 0);
        }
    }

    [Fact]
    public void Cut_normals_are_renormalised()
    {
        var m = MeshBuilder.FromRhinoFaces(
            new float[] { 0, 0, -1, 1, 0, -1, 0, 0, 1 },
            new float[] { 1, 0, 0, 1, 0, 0, 0, 0, 1 },
            null, new[] { 0, 1, 2, 2 })!;
        var r = SectionClipper.Clip(m, Matrix.Identity(), CutAtZ0).Mesh!;
        foreach (var i in Vertices(r))
        {
            var n = new Vec3(r.Normals![i * 3], r.Normals[i * 3 + 1], r.Normals[i * 3 + 2]);
            Assert.Equal(1.0, n.Length, 5);
        }
    }

    [Fact]
    public void Plane_is_taken_into_the_instance_frame_including_mirror_and_non_uniform_scale()
    {
        // world = (x, y, -2 z + 10): local z in [-1, 1] -> world z in [8, 12].
        var t = new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -2, 10, 0, 0, 0, 1 };
        var plane = new SectionPlane(new Vec3(0, 0, 11), new Vec3(0, 0, -1)); // keep world z <= 11 -> local z >= -0.5
        var m = SectionClipper.Clip(Wall(), t, plane).Mesh!;
        Assert.All(Vertices(m), i => Assert.True(m.Positions[i * 3 + 2] >= -0.5f - 1e-6f));
        Assert.Equal(1.5, Area(m), 5);
    }

    [Fact]
    public void Degenerate_instance_transform_is_left_unclipped()
    {
        var flat = new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 };
        Assert.Equal(SectionClipKind.Keep, SectionClipper.Clip(Wall(), flat, CutAtZ0).Kind);
    }
}

public class SceneStoreSectionTests
{
    private static readonly Guid Wall = Guid.NewGuid(), BlockA = Guid.NewGuid(), BlockB = Guid.NewGuid(), BlockC = Guid.NewGuid(), Layer0 = Guid.NewGuid();

    private static double[] Translate(double x, double y, double z) => new double[] { 1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1 };

    private static InstanceSource Inst(Guid block, double x, double z) => new()
    {
        ObjectId = Wall,
        InstancePath = new[] { block },
        Transform = Translate(x, 0, z),
        MaterialKey = 7,
        LayerId = Layer0,
    };

    private static SceneStore NewStore(double scale)
    {
        var s = new SceneStore(scale);
        s.SetLayers(new[] { new LayerSource { Id = Layer0, FullPath = "Default" } });
        s.SetMaterial(7, new MaterialSource { Kind = MaterialKind.Plaster, Name = "wall" });
        return s;
    }

    private static ulong Id(Guid block) => SceneIds.InstanceId(Wall, new[] { block }, 0);

    /// <summary>
    /// Millimetre model: one block mesh (z -1000..1000 mm) instanced three times, plane at
    /// z = 500 mm with the normal pointing down. A at z 0 is cut, B at z -5000 is wholly kept, C at z +5000
    /// is wholly removed.
    /// </summary>
    private static (SceneStore, ModelSink, MeshRecord) BuildCut()
    {
        var store = NewStore(0.001);
        var wall = SectionClipperTests.Wall(-1000, 1000);
        store.SetMesh(Wall, 0, wall);
        store.UpsertInstance(1, Inst(BlockA, 0, 0));
        store.UpsertInstance(2, Inst(BlockB, 3000, -5000));
        store.UpsertInstance(3, Inst(BlockC, 6000, 5000));
        store.SetSection(new SectionPlane(new Vec3(0, 0, 500), new Vec3(0, 0, -1)));
        var sink = new ModelSink();
        Assert.True(store.Commit(sink));
        return (store, sink, wall);
    }

    [Fact]
    public void Section_clips_instanced_meshes_per_instance_and_keeps_uncut_ones_shared()
    {
        var (_, sink, wall) = BuildCut();
        Assert.Equal(2, sink.Instances.Count);
        Assert.False(sink.Instances.ContainsKey(Id(BlockC)));                  // wholly removed
        Assert.Equal(wall.MeshId, sink.Instances[Id(BlockB)].MeshId);         // wholly kept: original, shared mesh
        var cutId = sink.Instances[Id(BlockA)].MeshId;
        Assert.NotEqual(wall.MeshId, cutId);
        var cut = sink.Meshes[cutId];
        // Local frame unchanged (model units); the plane landed at local z = 500 mm.
        float maxZ = Enumerable.Range(0, (int)cut.VertexCount).Max(i => cut.Positions[i * 3 + 2]);
        Assert.Equal(500f, maxZ, 3);
        // Metre conversion still happens on the transform only.
        Assert.Equal(-5.0, sink.Instances[Id(BlockB)].Transform[11], 12);
        Assert.Equal(0.001, sink.Instances[Id(BlockA)].Transform[0], 15);
    }

    [Fact]
    public void Snapshot_after_a_cut_matches_the_delta_state()
    {
        var (store, sink, _) = BuildCut();
        var snap = new ModelSink();
        store.WriteCommittedSnapshot(snap);
        ModelSink.AssertSameScene(sink, snap);
    }

    [Fact]
    public void Clearing_the_section_restores_and_releases_the_cut_mesh()
    {
        var (store, sink, wall) = BuildCut();
        store.SetSection(null);
        Assert.True(store.Commit(sink));
        Assert.Equal(3, sink.Instances.Count);
        Assert.All(sink.Instances.Values, i => Assert.Equal(wall.MeshId, i.MeshId));
        Assert.Single(sink.Meshes); // the cut mesh was released (ModelSink checks it was unused)
    }

    [Fact]
    public void Unchanged_section_commits_nothing_and_moving_it_recuts()
    {
        var (store, sink, _) = BuildCut();
        store.SetSection(new SectionPlane(new Vec3(0, 0, 500), new Vec3(0, 0, -1)));
        Assert.False(store.Commit(sink));

        store.SetSection(new SectionPlane(new Vec3(0, 0, 7000), new Vec3(0, 0, -1)));
        Assert.True(store.Commit(sink));
        Assert.Equal(3, sink.Instances.Count); // all below now
        Assert.Single(sink.Meshes);
    }

    [Fact]
    public void Instances_with_the_same_local_cut_share_one_clipped_mesh()
    {
        var store = NewStore(1.0);
        store.SetMesh(Wall, 0, SectionClipperTests.Wall());
        store.UpsertInstance(1, Inst(BlockA, 0, 0));
        store.UpsertInstance(2, Inst(BlockB, 10, 0)); // moved along the plane
        store.SetSection(new SectionPlane(new Vec3(0, 0, 0), new Vec3(0, 0, -1)));
        var sink = new ModelSink();
        store.Commit(sink);
        Assert.Single(sink.Meshes);
        Assert.Equal(sink.Instances[Id(BlockA)].MeshId, sink.Instances[Id(BlockB)].MeshId);
    }

    [Fact]
    public void Rebased_mesh_origin_and_later_edits_are_clipped()
    {
        var store = NewStore(1.0);
        // Far from the origin: rebased to z = 1000.
        var rebased = MeshBuilder.FromRhinoFacesRebased(
            new double[] { 0, 0, 999, 1, 0, 999, 1, 0, 1001, 0, 0, 1001 }, null, null, new[] { 0, 1, 2, 3 })!;
        store.SetMesh(Wall, 0, rebased.Mesh, rebased.Origin);
        store.UpsertInstance(1, new InstanceSource { ObjectId = Wall, MaterialKey = 7, LayerId = Layer0 });
        store.SetSection(new SectionPlane(new Vec3(0, 0, 1000.5), new Vec3(0, 0, -1)));
        var sink = new ModelSink();
        store.Commit(sink);
        var inst = sink.Instances.Values.Single();
        var cut = sink.Meshes[inst.MeshId];
        Assert.NotEqual(rebased.Mesh.MeshId, cut.MeshId);
        Assert.Equal(0.5f, Enumerable.Range(0, (int)cut.VertexCount).Max(i => cut.Positions[i * 3 + 2]), 4);

        // Instance moved down past the plane: original mesh again, cut mesh released.
        store.SetInstanceTransform(1, Translate(0, 0, -10));
        Assert.True(store.Commit(sink));
        Assert.Equal(rebased.Mesh.MeshId, sink.Instances.Values.Single().MeshId);
        Assert.Single(sink.Meshes);
    }

    [Fact]
    public void Invalid_plane_clears_the_section()
    {
        var store = NewStore(1.0);
        store.SetSection(new SectionPlane(new Vec3(0, 0, 0), new Vec3(0, 0, 0)));
        Assert.Null(store.Section);
    }
}
