using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin.Core.Tests;

/// <summary>Applies sink calls to an in-memory scene, the way the app will, and checks ordering invariants.</summary>
internal sealed class ModelSink : ISceneSink
{
    public readonly Dictionary<ulong, MeshRecord> Meshes = new();
    public readonly Dictionary<ulong, InstanceRecord> Instances = new();
    public readonly Dictionary<uint, MaterialRecord> Materials = new();
    public readonly Dictionary<uint, LayerRecord> Layers = new();
    public CameraRecord? Camera;
    public EnvironmentRecord? Environment;
    public readonly List<string> Calls = new();
    public int Batches;
    private bool _open;

    public void BeginBatch(BatchKind kind)
    {
        Assert.False(_open);
        _open = true;
        if (kind == BatchKind.Snapshot)
        {
            Meshes.Clear(); Instances.Clear(); Materials.Clear(); Layers.Clear(); Camera = null; Environment = null;
        }
        Calls.Add("begin:" + kind);
    }

    public void DefineMesh(MeshRecord mesh)
    {
        Assert.True(_open);
        Assert.False(Meshes.ContainsKey(mesh.MeshId), "mesh defined twice");
        Meshes[mesh.MeshId] = mesh;
        Calls.Add("define");
    }

    public void ReleaseMesh(ulong meshId)
    {
        Assert.True(_open);
        Assert.DoesNotContain(Instances.Values, i => i.MeshId == meshId); // released only when unused
        Assert.True(Meshes.Remove(meshId), "released unknown mesh");
        Calls.Add("release");
    }

    public void UpsertInstance(InstanceRecord instance)
    {
        Assert.True(_open);
        Assert.True(Meshes.ContainsKey(instance.MeshId), "instance references undefined mesh");
        Assert.True(Materials.ContainsKey(instance.MaterialId), "instance references unknown material");
        Assert.True(Layers.ContainsKey(instance.LayerId), "instance references unknown layer");
        Instances[instance.InstanceId] = instance;
        Calls.Add("upsert");
    }

    public void RemoveInstance(ulong instanceId)
    {
        Assert.True(_open);
        Assert.True(Instances.Remove(instanceId), "removed unknown instance");
        Calls.Add("remove");
    }

    public void UpsertMaterial(MaterialRecord material) { Assert.True(_open); Materials[material.MaterialId] = material; Calls.Add("material"); }
    public void UpsertLayer(LayerRecord layer) { Assert.True(_open); Layers[layer.LayerId] = layer; Calls.Add("layer"); }
    public void RemoveLayer(uint layerId)
    {
        Assert.True(_open);
        Assert.DoesNotContain(Instances.Values, i => i.LayerId == layerId); // removed only when unused
        Assert.True(Layers.Remove(layerId), "removed unknown layer");
        Calls.Add("layer-");
    }
    public void SetCamera(CameraRecord camera) { Assert.True(_open); Camera = camera; Calls.Add("camera"); }
    public void SetEnvironment(EnvironmentRecord environment) { Assert.True(_open); Environment = environment; Calls.Add("env"); }
    public void EndBatch() { Assert.True(_open); _open = false; Batches++; Calls.Add("end"); }

    public static void AssertSameScene(ModelSink a, ModelSink b)
    {
        Assert.Equal(a.Meshes.Keys.OrderBy(k => k), b.Meshes.Keys.OrderBy(k => k));
        Assert.Equal(a.Instances.Count, b.Instances.Count);
        foreach (var (id, inst) in a.Instances) Assert.Equal(inst, b.Instances[id]);
        Assert.Equal(a.Materials.OrderBy(k => k.Key), b.Materials.OrderBy(k => k.Key));
        Assert.Equal(a.Layers.OrderBy(k => k.Key), b.Layers.OrderBy(k => k.Key));
        Assert.Equal(a.Camera, b.Camera);
        Assert.Equal(a.Environment, b.Environment);
    }
}

public class SceneStoreTests
{
    private static readonly Guid Box = Guid.NewGuid(), Chair = Guid.NewGuid(), BlockA = Guid.NewGuid(), BlockB = Guid.NewGuid(), Outer = Guid.NewGuid();
    private static readonly Guid Layer0 = Guid.NewGuid(), Layer1 = Guid.NewGuid();

    private static MeshRecord Tri(float z = 0) =>
        MeshBuilder.FromRhinoFaces(new float[] { 0, 0, z, 1, 0, z, 0, 1, z }, null, null, new[] { 0, 1, 2, 2 })!;

    private static double[] Translate(double x, double y, double z) => new double[] { 1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1 };

    private static InstanceSource Inst(Guid obj, double x = 0, params Guid[] path) => new()
    {
        ObjectId = obj,
        InstancePath = path,
        Transform = Translate(x, 0, 0),
        MaterialKey = 42,
        LayerId = Layer0,
    };

    private static SceneStore NewStore(double scale = 1.0)
    {
        var s = new SceneStore(scale);
        s.SetLayers(new[]
        {
            new LayerSource { Id = Layer0, FullPath = "Default" },
            new LayerSource { Id = Layer1, ParentId = Layer0, FullPath = "Default::Sub", Visible = true },
        });
        s.SetMaterial(42, new MaterialSource { Kind = MaterialKind.Plaster, Name = "wall" });
        return s;
    }

    [Fact]
    public void Direct_material_reassignment_and_undo_reuse_queue_ids_without_affecting_block_leaves()
    {
        var store = NewStore();
        store.SetMesh(Chair, 0, Tri());
        store.UpsertInstance(1, Inst(Chair));
        store.UpsertInstance(2, Inst(Chair, 5, BlockA));
        var sink = new ModelSink();
        Assert.True(store.Commit(sink));
        var original = Assert.Single(sink.Materials).Key;
        var oak = store.ResolveMaterialKey(42, new MaterialSource { Kind = MaterialKind.Plaster, Name = "oak" });
        Assert.NotEqual(42u, oak);
        store.RefreshObjectMaterials(new Dictionary<Guid, uint> { [Chair] = oak });
        Assert.True(store.Commit(sink));
        Assert.Single(sink.Instances.Values, i => i.MaterialId == original);
        Assert.Single(sink.Instances.Values, i => i.MaterialId != original);
        var wall = store.ResolveMaterialKey(999, new MaterialSource { Kind = MaterialKind.Plaster, Name = "wall" });
        Assert.Equal(42u, wall);
        store.RefreshObjectMaterials(new Dictionary<Guid, uint> { [Chair] = wall });
        Assert.True(store.Commit(sink));
        Assert.All(sink.Instances.Values, i => Assert.Equal(original, i.MaterialId));
        Assert.Single(sink.Meshes);
    }

    [Fact]
    public void First_commit_defines_meshes_before_instances_and_shares_block_meshes()
    {
        var store = NewStore();
        store.SetMesh(Chair, 0, Tri());
        store.UpsertInstance(1, Inst(Chair, 0, BlockA));
        store.UpsertInstance(2, Inst(Chair, 5, BlockB));
        var sink = new ModelSink();
        Assert.True(store.Commit(sink));

        Assert.Single(sink.Meshes);
        Assert.Equal(2, sink.Instances.Count);
        Assert.Equal(1, sink.Calls.Count(c => c == "define"));
        Assert.True(sink.Calls.IndexOf("define") < sink.Calls.IndexOf("upsert"));
        Assert.True(sink.Calls.IndexOf("material") < sink.Calls.IndexOf("upsert"));
        Assert.False(store.Commit(sink)); // nothing pending
    }

    [Fact]
    public void Unit_scale_is_folded_into_instance_transforms()
    {
        var store = NewStore(0.001);
        store.SetMesh(Box, 0, Tri());
        store.UpsertInstance(1, Inst(Box, 2500));
        var sink = new ModelSink();
        store.Commit(sink);
        var t = sink.Instances.Values.Single().Transform;
        Assert.Equal(2.5, t[3], 12);
        Assert.Equal(0.001, t[0], 12);
        Assert.Equal(1.0, t[15]);
    }

    [Fact]
    public void ChangeQueue_id_churn_keeps_the_stable_instance_id()
    {
        var store = NewStore();
        store.SetMesh(Box, 0, Tri());
        store.UpsertInstance(10, Inst(Box));
        var sink = new ModelSink();
        store.Commit(sink);
        var id = sink.Instances.Keys.Single();
        sink.Calls.Clear();

        // Rhino replaces the object: delete old queue id, add a new one, same object and place.
        store.RemoveInstance(10);
        store.UpsertInstance(11, Inst(Box));
        Assert.False(store.Commit(sink)); // identical record: nothing to send

        // Now it moves.
        store.RemoveInstance(11);
        store.UpsertInstance(12, Inst(Box, 3));
        store.Commit(sink);
        Assert.Equal(new[] { "begin:Delta", "upsert", "end" }, sink.Calls);
        Assert.Equal(id, sink.Instances.Keys.Single());
    }

    [Fact]
    public void Nested_block_paths_give_distinct_instances_and_mirrors_keep_the_mesh()
    {
        var store = NewStore();
        store.SetMesh(Chair, 0, Tri());
        store.UpsertInstance(1, Inst(Chair, 0, Outer, BlockA));
        store.UpsertInstance(2, Inst(Chair, 0, Outer, BlockB));
        store.UpsertInstance(3, Inst(Chair, 0, BlockA) with { Transform = new double[] { -1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 } });
        var sink = new ModelSink();
        store.Commit(sink);
        Assert.Equal(3, sink.Instances.Count);
        Assert.Single(sink.Meshes);
        Assert.Contains(sink.Instances.Values, i => i.Transform[0] == -1);
        // Same root (Outer) -> same object index for picking; different root -> different index.
        var byIndex = sink.Instances.Values.GroupBy(i => i.ObjectIndex).ToList();
        Assert.Equal(2, byIndex.Count);
    }

    [Fact]
    public void Mesh_edit_defines_new_mesh_then_releases_old_one()
    {
        var store = NewStore();
        store.SetMesh(Box, 0, Tri());
        store.UpsertInstance(1, Inst(Box));
        var sink = new ModelSink();
        store.Commit(sink);
        var oldMesh = sink.Meshes.Keys.Single();
        sink.Calls.Clear();

        store.SetMesh(Box, 0, Tri(1));
        store.Commit(sink);
        Assert.Equal(new[] { "begin:Delta", "define", "upsert", "release", "end" }, sink.Calls);
        Assert.DoesNotContain(oldMesh, sink.Meshes.Keys);
    }

    [Fact]
    public void Moving_a_top_level_object_updates_in_place_although_its_queue_mesh_id_changes()
    {
        // Observed in Rhino 8.36: moving a box deletes ChangeQueue mesh M1 and instance 10 and
        // adds mesh M2 and instance 11; the object GUID (RootId) stays the same.
        Guid m1 = Guid.NewGuid(), m2 = Guid.NewGuid();
        var store = NewStore();
        store.SetMesh(m1, 0, Tri());
        store.UpsertInstance(10, Inst(Box) with { MeshSourceId = m1 });
        var sink = new ModelSink();
        store.Commit(sink);
        var id = sink.Instances.Keys.Single();
        sink.Calls.Clear();

        store.RemoveMeshes(m1);
        store.SetMesh(m2, 0, Tri(0.5f));
        store.RemoveInstance(10);
        store.UpsertInstance(11, Inst(Box) with { MeshSourceId = m2 });
        store.Commit(sink);

        Assert.Equal(new[] { "begin:Delta", "define", "upsert", "release", "end" }, sink.Calls);
        Assert.Equal(id, sink.Instances.Keys.Single());
    }

    [Fact]
    public void Instance_waits_for_its_mesh()
    {
        var store = NewStore();
        store.UpsertInstance(1, Inst(Box));
        var sink = new ModelSink();
        store.Commit(sink); // layers/material go out, the instance cannot yet
        Assert.Empty(sink.Instances);
        Assert.Equal(1, store.Stats.PendingInstances);

        store.SetMesh(Box, 0, Tri());
        store.Commit(sink);
        Assert.Single(sink.Instances);
        Assert.Equal(0, store.Stats.PendingInstances);
    }

    [Fact]
    public void Layer_visibility_change_is_sent_as_effective_visibility()
    {
        var store = NewStore();
        var sink = new ModelSink();
        store.Commit(sink);
        Assert.All(sink.Layers.Values, l => Assert.True(l.Visible));

        store.SetLayers(new[]
        {
            new LayerSource { Id = Layer0, FullPath = "Default", Visible = false },
            new LayerSource { Id = Layer1, ParentId = Layer0, FullPath = "Default::Sub", Visible = true },
        });
        sink.Calls.Clear();
        store.Commit(sink);
        Assert.Equal(2, sink.Calls.Count(c => c == "layer"));
        Assert.All(sink.Layers.Values, l => Assert.False(l.Visible));
    }

    [Fact]
    public void Parent_layer_hide_and_undo_work_without_queue_removals()
    {
        var store = NewStore();
        var sink = new ModelSink();
        void SetVisible(bool visible)
        {
            store.SetLayers(new[] {
                new LayerSource { Id = Layer0, Visible = visible },
                new LayerSource { Id = Layer1, ParentId = Layer0 }
            });
            store.Commit(sink);
            var fresh = new ModelSink();
            store.WriteCommittedSnapshot(fresh);
            ModelSink.AssertSameScene(sink, fresh);
        }

        store.SetMesh(Box, 0, Tri());
        store.UpsertInstance(1, Inst(Box) with { LayerId = Layer1 });
        SetVisible(false);
        Assert.Empty(sink.Instances);
        Assert.Equal(0, store.Stats.PendingInstances);
        SetVisible(true);
        var box = Assert.Single(sink.Instances.Values);
        Assert.Equal("wall", sink.Materials[box.MaterialId].Name);
        SetVisible(false);
        Assert.Empty(sink.Instances);
        Assert.Empty(sink.Meshes);
        SetVisible(true);
        Assert.Equal(box, Assert.Single(sink.Instances.Values));
    }

    [Fact]
    public void Purged_layers_are_removed_once_unused_and_leave_snapshots()
    {
        var store = NewStore();
        store.SetMesh(Box, 0, Tri());
        store.UpsertInstance(1, Inst(Box) with { LayerId = Layer1 });
        var sink = new ModelSink();
        store.Commit(sink);
        Assert.Equal(2, sink.Layers.Count);

        // Layer1 disappears from the table while an instance still uses it: kept for now.
        store.SetLayers(new[] { new LayerSource { Id = Layer0, FullPath = "Default" } });
        Assert.True(store.HasPendingChanges);
        store.Commit(sink);
        Assert.Equal(2, sink.Layers.Count);

        sink.Calls.Clear();
        store.RemoveInstance(1);
        store.Commit(sink);
        Assert.Equal(new[] { "begin:Delta", "remove", "release", "layer-", "end" }, sink.Calls);
        var fresh = new ModelSink();
        store.WriteSnapshot(fresh);
        Assert.Single(fresh.Layers);
        ModelSink.AssertSameScene(sink, fresh);

        // Undoing the purge brings it back under the same id.
        store.SetLayers(new[] { new LayerSource { Id = Layer0, FullPath = "Default" }, new LayerSource { Id = Layer1, ParentId = Layer0, FullPath = "Default::Sub" } });
        store.Commit(sink);
        Assert.Equal(2, sink.Layers.Count);
    }

    [Fact]
    public void Rebased_mesh_origin_is_folded_into_the_transform_and_far_copies_share_a_mesh()
    {
        // Two identical unit triangles 5 km and 5 km + 2 m from the origin, in millimetres.
        double[] Tri(double x0) => new[] { x0, 0, 0, x0 + 1000, 0, 0, x0, 1000, 0 };
        var a = MeshBuilder.FromRhinoFacesRebased(Tri(5_000_000), null, null, new[] { 0, 1, 2, 2 })!;
        var b = MeshBuilder.FromRhinoFacesRebased(Tri(5_002_000), null, null, new[] { 0, 1, 2, 2 })!;
        Assert.Equal(a.Mesh.MeshId, b.Mesh.MeshId);
        Assert.Equal(5_000_500, a.Origin.X, 9);

        var store = new SceneStore(0.001);
        store.SetMesh(Box, 0, a.Mesh, a.Origin);
        store.SetMesh(Chair, 0, b.Mesh, b.Origin);
        store.UpsertInstance(1, Inst(Box));
        store.UpsertInstance(2, Inst(Chair));
        var sink = new ModelSink();
        store.Commit(sink);
        Assert.Single(sink.Meshes);
        var t = sink.Instances.Values.Single(i => i.InstanceId == SceneIds.InstanceId(Chair, Array.Empty<Guid>(), 0)).Transform;
        // First vertex in metres: (5002000 mm, 0, 0) -> 5002 m, exactly enough for float math in the renderer.
        var local = new Vec3(b.Mesh.Positions[0], b.Mesh.Positions[1], b.Mesh.Positions[2]);
        Assert.Equal(5002.0, Matrix.TransformPoint(t, local).X, 9);

        // Moving the object moves the origin only: same mesh, new transform, no define/release.
        var moved = MeshBuilder.FromRhinoFacesRebased(Tri(6_000_000), null, null, new[] { 0, 1, 2, 2 })!;
        sink.Calls.Clear();
        store.SetMesh(Chair, 0, moved.Mesh, moved.Origin);
        store.Commit(sink);
        Assert.Equal(new[] { "begin:Delta", "upsert", "end" }, sink.Calls);
    }

    [Fact]
    public void Incremental_result_equals_fresh_snapshot_after_scripted_edits()
    {
        var store = NewStore(0.01);
        var live = new ModelSink();
        void Step(Action a)
        {
            a();
            store.Commit(live);
            var fresh = new ModelSink();
            store.WriteSnapshot(fresh);
            ModelSink.AssertSameScene(live, fresh);
        }

        Step(() => { store.SetMesh(Box, 0, Tri()); store.UpsertInstance(1, Inst(Box)); });
        Step(() => { store.SetMesh(Chair, 0, Tri(2)); store.UpsertInstance(2, Inst(Chair, 1, BlockA)); store.UpsertInstance(3, Inst(Chair, 2, BlockB)); });
        Step(() => store.SetCamera(new CameraRecord { Eye = new Vec3(1, 2, 3), FovYDeg = 50 }));
        Step(() => store.SetEnvironment(SunMath.FromSun(true, new Vec3(0, 1, -1), 1)));
        Step(() => store.SetInstanceTransform(2, Translate(9, 9, 9)));                    // dynamic drag
        Step(() => { store.SetMaterial(77, new MaterialSource { Kind = MaterialKind.Metal }); store.SetInstanceMaterial(1, 77); });
        Step(() => { store.RemoveInstance(1); store.RemoveMeshes(Box); });                 // delete
        Step(() => { store.SetMesh(Box, 0, Tri()); store.UpsertInstance(4, Inst(Box)); }); // undo
        Step(() => store.SetMesh(Chair, 0, Tri(5)));                                       // block edit
        Step(() => { store.RemoveInstance(2); store.RemoveInstance(3); });                 // hide layer: queue drops them
        Assert.Single(live.Instances);
        Assert.Single(live.Meshes);
        Step(() => store.SetLayers(new[] { new LayerSource { Id = Layer0, Visible = false } }));
        Assert.Empty(live.Instances);
        Assert.Empty(live.Meshes);
        Step(() => store.SetLayers(new[] { new LayerSource { Id = Layer0, Visible = true } }));
        Assert.Single(live.Instances);
        Assert.Single(live.Meshes);
    }
}

public class FlushThrottleTests
{
    [Fact]
    public void First_tick_flushes_then_waits_for_dirty_or_poll()
    {
        var t = new FlushThrottle(minIntervalMs: 50, pollIntervalMs: 500);
        Assert.True(t.ShouldFlush(0));
        t.Flushed(0);
        Assert.False(t.ShouldFlush(10));
        Assert.False(t.ShouldFlush(100)); // clean: wait for poll
        t.MarkDirty();
        Assert.False(t.ShouldFlush(20));  // dirty but inside min interval
        Assert.True(t.ShouldFlush(60));
        t.Flushed(60);
        Assert.False(t.ShouldFlush(559));
        Assert.True(t.ShouldFlush(560));  // safety poll
    }
}

public class AppLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rs-applocator-" + Guid.NewGuid().ToString("N"));

    public AppLocatorTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Touch(params string[] parts)
    {
        var p = Path.Combine(new[] { _root }.Concat(parts).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "");
        return p;
    }

    [Fact]
    public void Setting_wins_over_sibling_and_dev()
    {
        var plugin = Path.Combine(_root, "plugin", "src", "Rhinoscape.Plugin", "bin", "Debug", "net7.0");
        Directory.CreateDirectory(plugin);
        Touch("rhinoscape.slnx");
        Touch("app", "src", "Rhinoscape.App", "bin", "Debug", "net10.0", AppLocator.ExeName);
        var sibling = Touch("plugin", "src", "Rhinoscape.Plugin", "bin", "Debug", "net7.0", "app", AppLocator.ExeName);
        var configured = Touch("custom", AppLocator.ExeName);

        Assert.Equal(("setting", configured), Pick(AppLocator.Resolve(Path.GetDirectoryName(configured), plugin)));
        Assert.Equal(("sibling", sibling), Pick(AppLocator.Resolve(null, plugin)));
        File.Delete(sibling);
        var dev = AppLocator.Resolve("  ", plugin);
        Assert.Equal("dev", dev.Source);
        Assert.EndsWith(AppLocator.ExeName, dev.Path);
    }

    [Fact]
    public void Nothing_found_reports_what_was_tried()
    {
        var plugin = Path.Combine(_root, "somewhere");
        Directory.CreateDirectory(plugin);
        var r = AppLocator.Resolve(Path.Combine(_root, "missing.exe"), plugin, localAppData: null);
        Assert.False(r.Found);
        Assert.Equal("none", r.Source);
        Assert.True(r.Tried.Count >= 3);
    }

    private static (string, string?) Pick(AppLocation l) => (l.Source, l.Path);
}
