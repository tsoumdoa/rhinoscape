using System.Runtime.CompilerServices;
using Rhinoscape.Plugin.Core;
using Rhinoscape.Plugin.Core.MaterialLibrary;
using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin.Core.Tests;

/// <summary>F8: picking what the app shows, id lookups, and request validation / material plans.</summary>
public class MaterialLibraryTests
{
    private static readonly Guid Wall = Guid.NewGuid(), Chair = Guid.NewGuid(), Block = Guid.NewGuid();
    private static readonly Guid Layer0 = Guid.NewGuid(), Layer1 = Guid.NewGuid();

    // Unit square in z=0 (two triangles), facing +z.
    private static MeshRecord Square() => MeshBuilder.FromRhinoFaces(
        new float[] { 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0 }, null, null, new[] { 0, 1, 2, 3 })!;

    private static double[] Translate(double x, double y, double z) => new double[] { 1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1 };

    private static SceneStore Scene(double scale = 1.0)
    {
        var s = new SceneStore(scale);
        s.SetLayers(new[]
        {
            new LayerSource { Id = Layer0, FullPath = "Default" },
            new LayerSource { Id = Layer1, ParentId = Layer0, FullPath = "Default::Walls" },
        });
        s.SetMaterial(1, new MaterialSource { Kind = MaterialKind.Plaster, Name = "m" });
        s.SetMesh(Wall, 0, Square());
        s.SetMesh(Chair, 0, Square());
        // Wall at z=0, chair (inside a block) at z=2, both under the ray at (0.5, 0.5).
        s.UpsertInstance(1, new InstanceSource { ObjectId = Wall, Transform = Matrix.Identity(), MaterialKey = 1, LayerId = Layer1 });
        s.UpsertInstance(2, new InstanceSource { ObjectId = Chair, InstancePath = new[] { Block }, Transform = Translate(0, 0, 2), MaterialKey = 1, LayerId = Layer0 });
        return s;
    }

    private static (SceneStore store, ModelSink sink) Committed(double scale = 1.0)
    {
        var s = Scene(scale);
        var sink = new ModelSink();
        Assert.True(s.Commit(sink));
        return (s, sink);
    }

    private static ulong InstanceOf(ModelSink sink, double z) =>
        sink.Instances.Values.Single(i => Math.Abs(i.Transform[11] - z) < 1e-9).InstanceId;

    [Fact]
    public void Pick_returns_the_nearest_hit_and_maps_block_content_to_the_block()
    {
        var (store, sink) = Committed();
        var down = ScenePicker.Pick(store, new Vec3(0.5, 0.5, 10), new Vec3(0, 0, -1));
        Assert.NotNull(down);
        Assert.Equal(InstanceOf(sink, 2), down!.Value.InstanceId);
        Assert.Equal(8, down.Value.Distance, 9);
        Assert.Equal(Block, store.RootObjectOf(down.Value.InstanceId));   // outermost block, not the chair geometry

        // From between the two: looking down hits the wall, looking up hits the block. Two-sided.
        var wall = ScenePicker.Pick(store, new Vec3(0.5, 0.5, 1), new Vec3(0, 0, -1));
        Assert.Equal(InstanceOf(sink, 0), wall!.Value.InstanceId);
        Assert.Equal(Wall, store.RootObjectOf(wall.Value.InstanceId));
        Assert.Equal(InstanceOf(sink, 2), ScenePicker.Pick(store, new Vec3(0.5, 0.5, 1), new Vec3(0, 0, 1))!.Value.InstanceId);

        // Misses: beside the squares, pointing away, parallel to them.
        Assert.Null(ScenePicker.Pick(store, new Vec3(1.5, 0.5, 10), new Vec3(0, 0, -1)));
        Assert.Null(ScenePicker.Pick(store, new Vec3(0.5, 0.5, 10), new Vec3(0, 0, 1)));
        Assert.Null(ScenePicker.Pick(store, new Vec3(-1, 0.5, 0), new Vec3(1, 0, 0)));
    }

    [Fact]
    public void Pick_works_in_metres_through_the_unit_scale()
    {
        // Millimetre model: the unit square is 1 mm in the app's metre space.
        var (store, _) = Committed(0.001);
        Assert.NotNull(ScenePicker.Pick(store, new Vec3(0.0005, 0.0005, 1), new Vec3(0, 0, -1)));
        Assert.Null(ScenePicker.Pick(store, new Vec3(0.5, 0.5, 1), new Vec3(0, 0, -1)));
    }

    [Fact]
    public void Intersect_handles_rotated_and_scaled_instances_and_ignores_singular_ones()
    {
        var mesh = Square();
        // Rotate 90 degrees about x (square now in the xz plane, y=0), scale 2, move to y=3.
        var t = new double[] { 2, 0, 0, 0, 0, 0, -2, 3, 0, 2, 0, 0, 0, 0, 0, 1 };
        var hit = ScenePicker.Intersect(t, mesh, new Vec3(1, 10, 1), new Vec3(0, -1, 0), double.PositiveInfinity);
        Assert.Equal(7, hit!.Value, 9);
        Assert.Null(ScenePicker.Intersect(t, mesh, new Vec3(3, 10, 1), new Vec3(0, -1, 0), double.PositiveInfinity));
        Assert.Null(ScenePicker.Intersect(t, mesh, new Vec3(1, 10, 1), new Vec3(0, -1, 0), 5)); // beyond maxT
        var singular = new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 };
        Assert.Null(ScenePicker.Intersect(singular, mesh, new Vec3(0.5, 0.5, 1), new Vec3(0, 0, -1), double.PositiveInfinity));
    }

    [Fact]
    public void Rays_must_be_finite_and_non_zero()
    {
        Assert.True(ScenePicker.IsValidRay(new Vec3(0, 0, 0), new Vec3(0, 0, 1)));
        Assert.False(ScenePicker.IsValidRay(new Vec3(0, 0, 0), new Vec3(0, 0, 0)));
        Assert.False(ScenePicker.IsValidRay(new Vec3(double.NaN, 0, 0), new Vec3(0, 0, 1)));
        Assert.False(ScenePicker.IsValidRay(new Vec3(0, 0, 0), new Vec3(double.PositiveInfinity, 0, 1)));
    }

    [Fact]
    public void Pick_sees_only_committed_state()
    {
        var (store, sink) = Committed();
        var ray = (o: new Vec3(0.5, 0.5, 10), d: new Vec3(0, 0, -1));
        var block = ScenePicker.Pick(store, ray.o, ray.d)!.Value.InstanceId;
        store.RemoveInstance(2);   // deleted in Rhino, not yet sent to the app
        // The pick still matches what the app shows; the deleted object no longer resolves (-> NothingHit).
        Assert.Equal(block, ScenePicker.Pick(store, ray.o, ray.d)!.Value.InstanceId);
        Assert.Null(store.RootObjectOf(block));
        store.Commit(sink);
        Assert.Equal(Wall, store.RootObjectOf(ScenePicker.Pick(store, ray.o, ray.d)!.Value.InstanceId));
        Assert.Null(store.RootObjectOf(ulong.MaxValue));
    }

    [Fact]
    public void Session_layer_ids_map_back_to_Rhino_layers()
    {
        var (store, sink) = Committed();
        foreach (var layer in sink.Layers.Values)
            Assert.Equal(layer.FullPath == "Default" ? Layer0 : Layer1, store.LayerGuidOf(layer.LayerId));
        Assert.Null(store.LayerGuidOf(9999));
    }

    // ---- planner ----

    private static string RepoAssets([CallerFilePath] string source = "")
    {
        for (var d = new DirectoryInfo(Path.GetDirectoryName(source)!); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "rhinoscape.slnx"))) return Path.Combine(d.FullName, "assets", "materials");
        throw new InvalidOperationException("repository root not found");
    }

    private static MaterialAssign Request(MaterialCatalog c, Guid session, string key = "oak") => new()
    {
        RequestId = 1, SessionId = session, CatalogDigest = c.Digest, MaterialKey = key, Target = MaterialTargetKind.Selection,
    };

    [Fact]
    public void Validate_checks_session_then_key_then_ray_then_catalogue()
    {
        var c = MaterialCatalog.Load(RepoAssets());
        var live = Guid.NewGuid();
        Assert.Null(MaterialLibraryPlanner.Validate(Request(c, live), live, c));

        Assert.Equal(MaterialAssignStatus.StaleSession, MaterialLibraryPlanner.Validate(Request(c, Guid.NewGuid()), live, c)!.Status);
        Assert.Equal(MaterialAssignStatus.StaleSession, MaterialLibraryPlanner.Validate(Request(c, Guid.Empty), Guid.Empty, c)!.Status);
        // Stale wins over everything else, even with no catalogue.
        Assert.Equal(MaterialAssignStatus.StaleSession, MaterialLibraryPlanner.Validate(Request(c, Guid.NewGuid(), "../x"), live, null)!.Status);
        Assert.Equal(MaterialAssignStatus.Invalid, MaterialLibraryPlanner.Validate(Request(c, live, "../oak"), live, c)!.Status);
        var zeroRay = Request(c, live); zeroRay.Target = MaterialTargetKind.Ray;   // direction (0,0,0)
        Assert.Equal(MaterialAssignStatus.Invalid, MaterialLibraryPlanner.Validate(zeroRay, live, c)!.Status);
        Assert.Equal(MaterialAssignStatus.LibraryUnavailable, MaterialLibraryPlanner.Validate(Request(c, live), live, null)!.Status);
        var mismatch = Request(c, live); mismatch.CatalogDigest = "0";
        Assert.Equal(MaterialAssignStatus.CatalogMismatch, MaterialLibraryPlanner.Validate(mismatch, live, c)!.Status);
        Assert.Equal(MaterialAssignStatus.UnknownMaterial, MaterialLibraryPlanner.Validate(Request(c, live, "unobtainium"), live, c)!.Status);
    }

    [Fact]
    public void Plans_use_verified_library_files_and_real_world_repeat()
    {
        var root = RepoAssets();
        var c = MaterialCatalog.Load(root);
        var oak = c.Find("oak")!;
        var plan = MaterialLibraryPlanner.TryPlan(root, oak, out var rejection);
        Assert.Null(rejection);
        Assert.NotNull(plan);
        Assert.Equal(oak.Name, plan!.Name);
        Assert.Contains(plan.Textures, t => t.Slot == LibraryTextureSlot.BaseColor);
        foreach (var t in plan.Textures)
        {
            Assert.StartsWith(Path.GetFullPath(Path.Combine(root, "oak")) + Path.DirectorySeparatorChar, Path.GetFullPath(t.Path));
            Assert.Equal(1 / oak.SizeX, t.RepeatPerMetreX, 12);
            Assert.Equal(1 / oak.SizeY, t.RepeatPerMetreY, 12);
        }
        Assert.True(MaterialLibraryPlanner.NotesMatch(plan.Notes, plan.Marker));
        Assert.Contains("CC0-1.0", plan.Notes);

        // Untextured (flat) materials plan without files.
        var flat = c.Materials.First(m => !m.IsTextured);
        Assert.Empty(MaterialLibraryPlanner.TryPlan(root, flat, out _)!.Textures);
    }

    [Fact]
    public void Tampered_or_missing_files_are_refused()
    {
        var src = RepoAssets();
        var dir = Directory.CreateTempSubdirectory("rs-lib-");
        try
        {
            File.Copy(Path.Combine(src, MaterialCatalog.FileName), Path.Combine(dir.FullName, MaterialCatalog.FileName));
            Directory.CreateDirectory(Path.Combine(dir.FullName, "oak"));
            foreach (var f in Directory.GetFiles(Path.Combine(src, "oak")))
                File.Copy(f, Path.Combine(dir.FullName, "oak", Path.GetFileName(f)));
            var c = MaterialCatalog.Load(dir.FullName);
            var oak = c.Find("oak")!;
            Assert.NotNull(MaterialLibraryPlanner.TryPlan(dir.FullName, oak, out _));

            File.AppendAllText(Path.Combine(dir.FullName, "oak", oak.ColorMap!), "x");
            Assert.Null(MaterialLibraryPlanner.TryPlan(dir.FullName, oak, out var r));
            Assert.Equal(MaterialAssignStatus.LibraryUnavailable, r!.Status);

            Assert.Null(MaterialLibraryPlanner.TryPlan(dir.FullName, c.Find("walnut")!, out r)); // not copied
            Assert.Equal(MaterialAssignStatus.LibraryUnavailable, r!.Status);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Markers_identify_a_library_entry_and_change_with_it()
    {
        var c = MaterialCatalog.Load(RepoAssets());
        var oak = MaterialLibraryPlanner.Marker(c.Find("oak")!);
        Assert.StartsWith("rhinoscape-library:oak:", oak);
        Assert.Equal(oak, MaterialLibraryPlanner.Marker(c.Find("oak")!));
        Assert.NotEqual(oak, MaterialLibraryPlanner.Marker(c.Find("walnut")!));
        Assert.True(MaterialLibraryPlanner.NotesMatch(oak + "\r\nanything", oak));
        Assert.True(MaterialLibraryPlanner.NotesMatch("  " + oak + "  ", oak));
        Assert.False(MaterialLibraryPlanner.NotesMatch("note\n" + oak, oak));
        Assert.False(MaterialLibraryPlanner.NotesMatch(oak + "0", oak));
        Assert.False(MaterialLibraryPlanner.NotesMatch(null, oak));
    }

    [Fact]
    public void Library_root_is_next_to_the_app_and_the_cache_reloads_on_change()
    {
        Assert.Null(MaterialLibraryPlanner.LibraryRootForApp(null));
        var dir = Directory.CreateTempSubdirectory("rs-app-");
        try
        {
            var exe = Path.Combine(dir.FullName, "Rhinoscape.App.exe");
            Assert.Null(MaterialLibraryPlanner.LibraryRootForApp(exe));
            var lib = Directory.CreateDirectory(Path.Combine(dir.FullName, MaterialLibraryPlanner.FolderName)).FullName;
            var json = File.ReadAllBytes(Path.Combine(RepoAssets(), MaterialCatalog.FileName));
            File.WriteAllBytes(Path.Combine(lib, MaterialCatalog.FileName), json);
            Assert.Equal(Path.GetFullPath(lib), Path.GetFullPath(MaterialLibraryPlanner.LibraryRootForApp(exe)!));

            var cache = new MaterialCatalogCache();
            var first = cache.Get(lib);
            Assert.NotNull(first);
            Assert.Same(first, cache.Get(lib));
            File.WriteAllText(Path.Combine(lib, MaterialCatalog.FileName), "{");
            File.SetLastWriteTimeUtc(Path.Combine(lib, MaterialCatalog.FileName), DateTime.UtcNow.AddMinutes(1));
            Assert.Null(cache.Get(lib));
            Assert.NotNull(cache.LastError);
        }
        finally { dir.Delete(true); }
    }
}
