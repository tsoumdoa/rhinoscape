using System.Runtime.CompilerServices;
using Rhinoscape.App.Library;
using Rhinoscape.App.ViewModels;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Tests;

/// <summary>F8 material library: the layer directory and the drawer's request logic.</summary>
public class MaterialLibraryTests
{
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
        Assert.False(vm.ApplyToSelectionCommand.CanExecute(null));
        vm.OnSelectionCount(session, 2);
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
    public void Disconnection_clears_the_selected_layer_and_object_count()
    {
        var (vm, _, session) = Connected();
        var layer = new LayerTarget(1, "South::Walls");
        vm.SetLayers([layer]);
        vm.SelectedLayer = layer;
        vm.OnSelectionCount(session, 3);
        vm.OnSession(null);
        Assert.Empty(vm.Layers);
        Assert.Null(vm.SelectedLayer);
        Assert.Equal(0, vm.SelectionCount);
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
