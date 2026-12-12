using System.Runtime.CompilerServices;
using Rhinoscape.App.Library;
using Rhinoscape.App.Scene;
using Rhinoscape.App.ViewModels;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Tests;

/// <summary>F8 material library: viewport rays, the layer directory and the drawer's request logic.</summary>
public class MaterialLibraryTests
{
    // ---- viewport rays ----

    private static readonly CameraData LookDown = new(new Vec3(0, 0, 10), new Vec3(0, 0, 0), new Vec3(0, 1, 0), FovYDeg: 90);

    [Fact]
    public void Centre_of_the_frame_looks_at_the_target()
    {
        Assert.True(ViewportRay.TryCompute(LookDown, 200, 100, 200, 100, 100, 50, out var o, out var d));
        Assert.Equal(new Vec3(0, 0, 10), o);
        Assert.Equal(-1, d.Z, 9);
        Assert.Equal(0, d.X, 9);
    }

    [Fact]
    public void Frame_edges_follow_the_vertical_field_of_view()
    {
        // fov 90: the top edge is 45 degrees up, the right edge tan = aspect (2).
        Assert.True(ViewportRay.TryCompute(LookDown, 200, 100, 200, 100, 100, 0, out _, out var top));
        Assert.Equal(1, top.Y / -top.Z, 9);
        Assert.True(ViewportRay.TryCompute(LookDown, 200, 100, 200, 100, 200, 50, out _, out var right));
        Assert.Equal(2, right.X / -right.Z, 9);
        // Lens shift of 0.5 frame heights moves the centre to where the top edge was.
        Assert.True(ViewportRay.TryCompute(LookDown with { LensShiftY = 0.5 }, 200, 100, 200, 100, 100, 50, out _, out var shifted));
        Assert.Equal(1, shifted.Y / -shifted.Z, 9);
    }

    [Fact]
    public void Letterbox_bars_give_no_ray()
    {
        // 2:1 frame shown in a 200x200 view: 50 px bars above and below.
        Assert.False(ViewportRay.TryCompute(LookDown, 200, 100, 200, 200, 100, 20, out _, out _));
        Assert.True(ViewportRay.TryCompute(LookDown, 200, 100, 200, 200, 100, 100, out _, out var centre));
        Assert.Equal(-1, centre.Z, 9);
        Assert.True(ViewportRay.TryCompute(LookDown, 200, 100, 200, 200, 100, 50, out _, out var top));
        Assert.Equal(1, top.Y / -top.Z, 9);
        Assert.False(ViewportRay.TryCompute(LookDown, 0, 100, 200, 200, 100, 100, out _, out _));
    }

    [Fact]
    public void Parallel_rays_are_offset_and_start_behind_the_eye()
    {
        var cam = LookDown with { Projection = Projection.Parallel, OrthoHeight = 4 };
        Assert.True(ViewportRay.TryCompute(cam, 200, 100, 200, 100, 200, 0, out var o, out var d));
        Assert.Equal(new Vec3(0, 0, -1), d);
        Assert.Equal(4, o.X, 9);   // half width = 0.5 * aspect * height
        Assert.Equal(2, o.Y, 9);
        Assert.Equal(10 + ViewportRay.ParallelBackOff, o.Z, 6);
    }

    [Fact]
    public void Degenerate_cameras_give_no_ray()
    {
        var cam = new CameraData(new Vec3(0, 0, 1), new Vec3(0, 0, 0), new Vec3(0, 0, 1)); // up parallel to view
        Assert.False(ViewportRay.TryCompute(cam, 100, 100, 100, 100, 50, 50, out _, out _));
    }

    // ---- layer directory ----

    private sealed class Inner : P.ISceneSink
    {
        public bool Throw;
        public void Clear() { }
        public void SetMesh(ulong id, P.MeshData m) { }
        public void RemoveMesh(ulong id) { }
        public void SetInstance(P.InstanceUpsert i) { }
        public void RemoveInstance(ulong id) { }
        public void SetMaterial(P.MaterialUpsert m) { }
        public void SetLayer(P.LayerUpsert l) { }
        public void RemoveMaterial(uint id) { }
        public void RemoveLayer(uint id) { }
        public void SetCamera(P.CameraMessage c) { }
        public void SetEnvironment(P.EnvironmentMessage e) { }
        public void Commit(ulong r) { if (Throw) throw new InvalidOperationException("bad batch"); }
    }

    [Fact]
    public void Layers_appear_only_after_a_successful_commit()
    {
        var inner = new Inner();
        var dir = new LayerDirectorySink(inner);
        var raised = new List<IReadOnlyList<LayerTarget>>();
        dir.Changed += raised.Add;

        dir.Clear();
        dir.SetLayer(new P.LayerUpsert { LayerId = 2, FullPath = "Walls::Inner" });
        dir.SetLayer(new P.LayerUpsert { LayerId = 1, FullPath = "Walls" });
        Assert.Empty(dir.Current);
        dir.Commit(1);
        Assert.Equal(new[] { "Walls", "Walls::Inner" }, dir.Current.Select(l => l.FullPath));
        Assert.Single(raised);
        Assert.Equal("   Inner", dir.Current[1].Display);

        // A failed batch changes nothing.
        inner.Throw = true;
        dir.RemoveLayer(1);
        Assert.Throws<InvalidOperationException>(() => dir.Commit(2));
        inner.Throw = false;
        Assert.Equal(2, dir.Current.Count);

        // Deltas, then a batch that touches no layers raises nothing.
        dir.RemoveLayer(2);
        dir.Commit(3);
        Assert.Equal(new uint[] { 1 }, dir.Current.Select(l => l.LayerId));
        dir.Commit(4);
        Assert.Equal(2, raised.Count);

        // A snapshot starts over.
        dir.Clear();
        dir.SetLayer(new P.LayerUpsert { LayerId = 7, FullPath = "New" });
        dir.Commit(5);
        Assert.Equal(new uint[] { 7 }, dir.Current.Select(l => l.LayerId));
    }

    // ---- drawer ----

    private sealed class Sender : IMaterialAssignSender
    {
        public Guid? Session { get; set; }
        public bool Accept = true;
        public readonly List<P.MaterialAssign> Sent = new();
        public bool Send(P.MaterialAssign request)
        {
            if (!Accept || request.SessionId != Session) return false;
            Sent.Add(request);
            return true;
        }
    }

    private static string RepoAssets([CallerFilePath] string source = "")
    {
        for (var d = new DirectoryInfo(Path.GetDirectoryName(source)!); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "rhinoscape.slnx"))) return Path.Combine(d.FullName, "assets", "materials");
        throw new InvalidOperationException("repository root not found");
    }

    private static (MaterialLibraryViewModel vm, Sender sender, Guid session) Connected()
    {
        var root = RepoAssets();
        var vm = new MaterialLibraryViewModel(new LoadedLibrary(P.MaterialCatalog.Load(root), root, null));
        var session = Guid.NewGuid();
        var sender = new Sender { Session = session };
        vm.Sender = sender;
        return (vm, sender, session);
    }

    private static P.MaterialAssignResult Applied(uint id) => new() { RequestId = id, Status = P.MaterialAssignStatus.Applied, Message = "done", ObjectCount = 1 };

    [Fact]
    public void Missing_library_disables_the_drawer()
    {
        var vm = new MaterialLibraryViewModel(LoadedLibrary.Load(Path.GetTempPath()));
        Assert.False(vm.IsAvailable);
        Assert.Empty(vm.AllItems);
        Assert.NotNull(vm.Status);
        vm.Sender = new Sender { Session = Guid.NewGuid() };
        Assert.False(vm.CanDrop);
    }

    [Fact]
    public void Requests_carry_the_live_session_catalogue_and_target()
    {
        var (vm, sender, session) = Connected();
        Assert.True(vm.IsConnected);
        Assert.InRange(vm.AllItems.Count, 28, 40);
        vm.SelectedMaterial = vm.AllItems.First(i => i.Key == "oak");
        Assert.True(vm.ApplyToSelectionCommand.CanExecute(null));
        Assert.False(vm.ApplyToLayerCommand.CanExecute(null));   // no layer picked
        vm.ApplyToSelectionCommand.Execute(null);

        var r = Assert.Single(sender.Sent);
        Assert.Equal(session, r.SessionId);
        Assert.Equal("oak", r.MaterialKey);
        Assert.Equal(P.MaterialTargetKind.Selection, r.Target);
        Assert.Equal(64, r.CatalogDigest.Length);
        Assert.True(vm.IsBusy);
        Assert.False(vm.CanDrop);

        // One at a time.
        Assert.False(vm.AssignToLayer("oak", new LayerTarget(3, "Walls")));
        vm.OnResult(session, Applied(r.RequestId));
        Assert.False(vm.IsBusy);
        Assert.Equal("done", vm.Status);

        Assert.True(vm.AssignToLayer("walnut", new LayerTarget(3, "Walls")));
        Assert.Equal((P.MaterialTargetKind.Layer, 3u, "Walls"), (sender.Sent[1].Target, sender.Sent[1].LayerId, sender.Sent[1].LayerPath));
        Assert.NotEqual(r.RequestId, sender.Sent[1].RequestId);
    }

    [Fact]
    public void Unknown_keys_and_disconnected_sessions_send_nothing()
    {
        var (vm, sender, _) = Connected();
        Assert.False(vm.AssignToLayer("../oak", new LayerTarget(1, "x")));
        vm.OnSession(null);
        Assert.False(vm.IsConnected);
        Assert.False(vm.AssignToLayer("oak", new LayerTarget(1, "x")));
        // Sender moved on to a session the drawer has not been told about yet.
        var (vm2, sender2, _) = Connected();
        sender2.Session = Guid.NewGuid();
        Assert.False(vm2.AssignToLayer("oak", new LayerTarget(1, "x")));
        Assert.Empty(sender.Sent);
        Assert.Empty(sender2.Sent);
    }

    [Fact]
    public void Results_for_other_requests_or_sessions_are_ignored()
    {
        var (vm, sender, session) = Connected();
        Assert.True(vm.AssignToLayer("oak", new LayerTarget(1, "x")));
        var id = sender.Sent[0].RequestId;
        vm.OnResult(Guid.NewGuid(), Applied(id));
        vm.OnResult(session, Applied(id + 1));
        Assert.True(vm.IsBusy);

        // Reconnect voids the pending request; its late answer changes nothing.
        var next = Guid.NewGuid();
        sender.Session = next;
        vm.OnSession(next);
        Assert.False(vm.IsBusy);
        Assert.Contains("session changed", vm.Status);
        vm.OnResult(session, Applied(id));
        Assert.Contains("session changed", vm.Status);

        // Selection counts likewise only count for the live session.
        vm.OnSelectionCount(session, 5);
        Assert.Equal(0, vm.SelectionCount);
        vm.OnSelectionCount(next, 2);
        Assert.Equal("Apply to 2 selected objects", vm.SelectionButtonText);
    }

    [Fact]
    public void Unanswered_requests_time_out()
    {
        var (vm, _, _) = Connected();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        vm.UtcNow = () => now;
        Assert.True(vm.AssignToLayer("oak", new LayerTarget(1, "x")));
        now += TimeSpan.FromSeconds(5);
        vm.Tick();
        Assert.True(vm.IsBusy);
        now += MaterialLibraryViewModel.ReplyTimeout;
        vm.Tick();
        Assert.False(vm.IsBusy);
        Assert.Contains("did not answer", vm.Status);
    }

    [Fact]
    public void Drops_need_a_camera_and_a_point_on_the_image()
    {
        var (vm, sender, _) = Connected();
        Assert.False(vm.DropOnViewport("oak", 200, 100, 200, 100, 100, 50));   // no camera yet
        vm.CameraProvider = () => LookDown;
        Assert.False(vm.DropOnViewport("oak", 200, 100, 200, 200, 100, 10));  // letterbox
        Assert.True(vm.DropOnViewport("oak", 200, 100, 200, 100, 100, 50));
        var r = Assert.Single(sender.Sent);
        Assert.Equal(P.MaterialTargetKind.Ray, r.Target);
        Assert.Equal(10, r.RayOrigin.Z, 9);
        Assert.Equal(-1, r.RayDirection.Z, 9);
    }

    [Fact]
    public void Categories_filter_and_layers_keep_their_selection()
    {
        var (vm, _, _) = Connected();
        Assert.Equal(MaterialLibraryViewModel.AllCategories, vm.Categories[0]);
        vm.SelectedCategory = "Metal";
        Assert.NotEmpty(vm.Items);
        Assert.All(vm.Items, i => Assert.Equal("Metal", i.Category));
        vm.SelectedCategory = MaterialLibraryViewModel.AllCategories;
        Assert.Equal(vm.AllItems.Count, vm.Items.Count);

        var walls = new LayerTarget(1, "Walls");
        vm.SetLayers(new[] { walls, new LayerTarget(2, "Floor") });
        vm.SelectedLayer = walls;
        vm.SetLayers(new[] { new LayerTarget(1, "Walls"), new LayerTarget(3, "Roof") });
        Assert.Equal(walls, vm.SelectedLayer);
        vm.SetLayers(new[] { new LayerTarget(1, "Renamed") });
        Assert.Null(vm.SelectedLayer);
    }
}
