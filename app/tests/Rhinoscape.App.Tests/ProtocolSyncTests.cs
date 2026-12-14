using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Scene;
using Rhinoscape.App.Smoke;
using Rhinoscape.App.Sync;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Tests;

public class ProtocolSyncTests
{
    // ---- a tiny document on the plugin side ----

    private static readonly P.MeshData Tri = new(
        [-5f, -5, 0, 5, -5, 0, 5, 5, 0, -5, 5, 0],
        [0u, 1, 2, 0, 2, 3],
        [0f, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1]);

    private static readonly P.MeshData Cube = new(
        [-1f, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0, -1, -1, 2, 1, -1, 2, 1, 1, 2, -1, 1, 2],
        [0u, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7]);

    private static P.CameraMessage Camera(double x = 8) => new()
    {
        Eye = new P.Vector3d(x, -9, 5), Target = new P.Vector3d(0, 0, 1), Up = new P.Vector3d(0, 0, 1), FovYDeg = 45,
    };

    private static void FillSnapshot(P.SceneBatch b)
    {
        ulong ground = b.DefineMesh(Tri), cube = b.DefineMesh(Cube);
        b.UpsertLayer(new P.LayerUpsert { LayerId = 1, FullPath = "Site", Color = new P.Color3(0.5f, 0.5f, 0.5f) });
        b.UpsertLayer(new P.LayerUpsert { LayerId = 2, FullPath = "Hidden", Color = new P.Color3(0.8f, 0.1f, 0.1f), Visible = false });
        b.UpsertMaterial(new P.MaterialUpsert { MaterialId = 1, Name = "Grey", BaseColor = new P.Color3(0.6f, 0.6f, 0.6f) });
        b.UpsertMaterial(new P.MaterialUpsert { MaterialId = 2, Name = "Red", BaseColor = new P.Color3(0.7f, 0.1f, 0.05f) });
        b.UpsertInstance(new P.InstanceUpsert { InstanceId = 1, MeshId = ground, MaterialId = 1, LayerId = 1 });
        b.UpsertInstance(new P.InstanceUpsert { InstanceId = 2, MeshId = cube, MaterialId = 2, LayerId = 2, ObjectIndex = 1 });
        b.SetCamera(Camera());
        b.SetEnvironment(new P.EnvironmentMessage { Kind = P.EnvironmentKind.SunSky });
    }

    private static string UniquePipe() => "rhinoscape-apptest-" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public void Pipe_smoke_with_zero_deltas_waits_for_the_initial_scene()
    {
        if (!CoreLibrary.TryLoad()) Assert.Skip("rhinoscape_core.dll not found: " + CoreLibrary.LastLoadError);
        string pipe = UniquePipe();
        using var server = new P.SceneServer(pipe, FillSnapshot, new P.SceneServerOptions { DocumentName = "tiny.3dm" });
        server.Start();
        var path = Path.Combine(Path.GetTempPath(), pipe + ".png");
        try
        {
            var options = AppOptions.Parse(["--pipe", pipe, "--smoke", path, "--deltas", "0",
                "--backend", "reference", "--samples", "1", "--size", "96x64", "--timeout", "10"]);
            Assert.Equal(SmokeRunner.ExitOk, PipeSmokeRunner.Run(options, System.Diagnostics.Stopwatch.StartNew()));
            Assert.True(new FileInfo(path).Length > 100);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task In_process_server_scene_reaches_the_core_and_renders()
    {
        if (!CoreLibrary.TryLoad()) Assert.Skip("rhinoscape_core.dll not found: " + CoreLibrary.LastLoadError);
        var ct = TestContext.Current.CancellationToken;

        using var session = CoreSession.Create(new SessionOptions(RsBackendKind.Reference, RsDeviceKind.Cpu));
        var remote = new ProtocolSceneSink(new CoreSceneSink(session))
        {
            EnvironmentProvider = () => Presets.Default.Environment(12),
        };
        var commits = new System.Collections.Concurrent.BlockingCollection<(ulong Rev, bool Snapshot)>();
        remote.Committed += (rev, snap) => commits.Add((rev, snap));

        string pipe = UniquePipe();
        using var server = new P.SceneServer(pipe, FillSnapshot, new P.SceneServerOptions { DocumentName = "tiny.3dm" });
        server.Start();
        using var client = new P.SceneClient(pipe, remote);
        client.Start();

        // Snapshot → sink → core.
        Assert.True(commits.TryTake(out var first, 20_000, ct), "snapshot committed");
        Assert.True(first.Snapshot);
        Assert.Equal(2, remote.MeshesSet);
        Assert.Equal(2, remote.InstancesSet);
        Assert.Equal(2, remote.LayersSet);
        Assert.Equal(1, remote.CamerasApplied);
        Assert.Equal(0, remote.FailedCommits);

        var frames = new System.Collections.Concurrent.BlockingCollection<rs_frame_info>();
        session.FrameAvailable += f => frames.Add(f);
        var s = rs_render_settings.Create();
        s.width = 80; s.height = 60; s.mode = RsMode.Photo; s.max_samples = 4; s.preview_scale = 1; s.ao_distance = 1;
        session.StartRender(s);
        await WaitFrameAsync(frames, first.Rev, ct);

        byte[]? buffer = null;
        Assert.True(session.TryReadDisplay(ref buffer, out int stride, out var shown));
        var stats = FrameStats.Compute(buffer, (int)shown.width, (int)shown.height, stride);
        Assert.True(stats.MeanLuma > 1 && stats.DistinctSample > 2, "frame has content");

        // The cube is on a layer Rhino reports hidden; it must still render (layers never hide).
        uint cubeId = ObjectIdAtCentre(session, shown);
        Assert.Equal(1u, cubeId);

        // A delta moves the camera; it is applied and a new frame follows with its revision.
        using (var delta = server.BeginDelta()!)
        {
            delta.SetCamera(Camera(x: 9));
            delta.Commit();
        }
        Assert.True(commits.TryTake(out var second, 20_000, ct), "delta committed");
        Assert.False(second.Snapshot);
        Assert.Equal(first.Rev + 1, second.Rev);
        Assert.Equal(2, remote.CamerasApplied);
        await WaitFrameAsync(frames, second.Rev, ct);

        // Camera lock: geometry still applies, the camera does not.
        remote.CameraLocked = true;
        using (var delta = server.BeginDelta()!)
        {
            delta.SetCamera(Camera(x: -20));
            delta.RemoveInstance(2);
            delta.Commit();
        }
        Assert.True(commits.TryTake(out var third, 20_000, ct), "locked delta committed");
        Assert.Equal(2, remote.CamerasApplied);
        Assert.Equal(1, remote.InstancesRemoved);
        Assert.Equal(-20, remote.LatestRemoteCamera!.Eye.X);
        Assert.Equal(9, remote.AppliedCamera!.Eye.X);

        await client.StopAsync();
        await server.StopAsync("test done");
    }

    private static async Task WaitFrameAsync(System.Collections.Concurrent.BlockingCollection<rs_frame_info> frames, ulong revision, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (frames.TryTake(out var f, 100, ct) && f.scene_revision >= revision) return;
            await Task.Yield();
        }
        Assert.Fail($"no frame for r{revision}");
    }

    private static uint ObjectIdAtCentre(CoreSession session, rs_frame_info frame)
    {
        float[]? ids = null;
        Assert.True(session.TryReadPass(RsPass.ObjectId, ref ids, out int strideBytes, out uint ch, out var pass));
        int x = (int)pass.width / 2, y = (int)pass.height / 2;
        return (uint)ids![y * (strideBytes / 4) + x * (int)ch];
    }

    // ---- sink policies, no core needed ----

    private sealed class Recorder : ISceneSink
    {
        public readonly List<string> Calls = [];
        public bool FailCommit;
        public void Clear() => Calls.Add("clear");
        public void UpsertMesh(ulong meshId, MeshData mesh) => Calls.Add($"mesh {meshId}");
        public void RemoveMesh(ulong meshId) => Calls.Add($"-mesh {meshId}");
        public void UpsertInstance(ulong instanceId, InstanceData instance) => Calls.Add($"inst {instanceId} visible={instance.Visible}");
        public void RemoveInstance(ulong instanceId) => Calls.Add($"-inst {instanceId}");
        public void UpsertMaterial(uint materialId, MaterialData material) => Calls.Add($"mat {materialId}");
        public void UpsertLayer(uint layerId, LayerData layer) =>
            Calls.Add($"layer {layerId} visible={layer.Visible}" + (layer.Ghost ? " ghost" : ""));
        public void SetCamera(CameraData camera) => Calls.Add($"camera {camera.Eye.X}");
        public void SetEnvironment(EnvironmentData environment) => Calls.Add($"env {environment.Kind}");
        public void Commit(ulong revision)
        {
            if (FailCommit) throw new CoreException(RsStatus.InvalidArg, "rs_scene_commit", "dangling mesh");
            Calls.Add($"commit {revision}");
        }
    }

    [Fact]
    public void Ghost_uses_full_path_survives_snapshot_and_clears_without_touching_other_layers()
    {
        var core = new Recorder();
        var sink = new ProtocolSceneSink(core);
        string[]? paths = null;
        sink.LayerPathsChanged += p => paths = p;
        sink.Clear();
        sink.SetLayer(new P.LayerUpsert { LayerId = 2, FullPath = "Site::Wall" });
        sink.SetLayer(new P.LayerUpsert { LayerId = 3, FullPath = "Room::Wall" });
        sink.Commit(1);
        Assert.Equal(new[] { "Room::Wall", "Site::Wall" }, paths);
        core.Calls.Clear();
        sink.ApplyGhost("Site::Wall");
        Assert.Equal("layer 2 visible=True ghost", Assert.Single(core.Calls));
        sink.Clear();
        sink.SetLayer(new P.LayerUpsert { LayerId = 4, FullPath = "Site::Wall" });
        sink.Commit(2);
        Assert.Contains("layer 4 visible=True ghost", core.Calls);
        sink.ApplyGhost(null);
        Assert.Equal("layer 4 visible=True", core.Calls.Last());
        Assert.Equal(3u, CoreSceneSink.ToNative(new LayerData(default, true, "A::Glazing", true)).flags);
    }

    [Fact]
    public void Scene_probe_ignores_allocation_order_but_detects_real_changes()
    {
        static SceneProbe Snapshot(uint id, bool reverse)
        {
            var probe = new SceneProbe(new ProtocolSceneSink(new Recorder()));
            probe.SetLayer(new P.LayerUpsert { LayerId = id, FullPath = "Site" });
            probe.SetMaterial(new P.MaterialUpsert { MaterialId = id, Name = "Stone" });
            foreach (var (key, mesh) in new[] { (1u, Tri), (2u, Cube) }.OrderBy(t => reverse ? -t.Item1 : t.Item1))
            {
                var meshId = P.MeshHasher.Compute(mesh);
                probe.SetMesh(meshId, mesh);
                probe.SetInstance(new P.InstanceUpsert { InstanceId = key, MeshId = meshId,
                    ObjectIndex = key + id, LayerId = id, MaterialId = id });
            }
            probe.Commit(1);
            return probe;
        }

        var expected = Snapshot(1, false).Describe();
        var later = Snapshot(8, true);
        Assert.Equal(expected, later.Describe());
        later.SetMaterial(new P.MaterialUpsert { MaterialId = 8, Name = "Stone", Transmission = 0.5f });
        Assert.NotEqual(expected.Hash, later.Describe().Hash);
        Assert.Equal(2, later.Describe().Transmissive);
        later.SetMaterial(new P.MaterialUpsert { MaterialId = 8, Name = "Stone" });
        Assert.Equal(expected, later.Describe());
        later.RemoveInstance(1);
        Assert.NotEqual(expected.Hash, later.Describe().Hash);
        Assert.Equal(1, later.Describe().Meshes);
    }

    [Fact]
    public void Following_the_sun_applies_committed_edits_and_discards_stale_or_unusable_lighting()
    {
        var rec = new Recorder();
        var fallback = Presets.Default.Environment(12);
        var sink = new ProtocolSceneSink(rec) { EnvironmentProvider = () => fallback, FollowRhinoSun = true };
        var morning = new P.EnvironmentMessage { Kind = P.EnvironmentKind.SunSky,
            SunDirection = new(3, 0, 4), SunStrength = 1.5f, SunAngleDeg = .53f };
        sink.Clear();
        sink.SetEnvironment(morning);
        Assert.Null(sink.RemoteEnvironment);
        sink.Commit(1);
        Assert.Same(morning, sink.RemoteEnvironment);
        Assert.Equal(.6, sink.AppliedEnvironment!.SunDirection.X, 6);
        Assert.Equal(.8, sink.AppliedEnvironment.SunDirection.Z, 6);
        Assert.Equal(1.5f, sink.AppliedEnvironment.SunStrength);
        rec.Calls.Clear();
        sink.SetCamera(Camera(3));
        sink.Commit(2);
        Assert.DoesNotContain("env SunSky", rec.Calls);
        sink.SetEnvironment(new P.EnvironmentMessage { Kind = P.EnvironmentKind.Uniform, SunStrength = 10 });
        sink.Commit(3);
        Assert.Equal(EnvironmentKind.Uniform, sink.AppliedEnvironment.Kind);
        Assert.Equal(0, sink.AppliedEnvironment.SunStrength);
        sink.SetEnvironment(new P.EnvironmentMessage { Kind = P.EnvironmentKind.Hdri, HdriPath = "ignored.hdr" });
        sink.Commit(4);
        Assert.Equal(fallback, sink.AppliedEnvironment);
        sink.SetEnvironment(new P.EnvironmentMessage { Kind = P.EnvironmentKind.SunSky, SunStrength = float.NaN });
        sink.Commit(5);
        Assert.Equal(fallback, sink.AppliedEnvironment);
        sink.SetEnvironment(morning);
        sink.Commit(6);
        sink.Clear();
        sink.Commit(7);
        Assert.Null(sink.RemoteEnvironment);
        Assert.Equal(fallback, sink.AppliedEnvironment);
    }

    [Fact]
    public void Local_light_can_switch_to_latest_sun_without_another_rhino_edit()
    {
        var rec = new Recorder();
        var local = Presets.MorningSun.Environment(8);
        var sink = new ProtocolSceneSink(rec) { EnvironmentProvider = () => local };
        sink.Clear();
        sink.Commit(1);
        var sun = new P.EnvironmentMessage { Kind = P.EnvironmentKind.SunSky, SunStrength = 4 };
        sink.SetEnvironment(sun);
        sink.Commit(2);
        Assert.Equal(local, sink.AppliedEnvironment);
        sink.FollowRhinoSun = true;
        sink.ApplyLighting();
        Assert.Equal(4f, sink.AppliedEnvironment!.SunStrength);
        rec.FailCommit = true;
        sink.SetEnvironment(new P.EnvironmentMessage { Kind = P.EnvironmentKind.Uniform });
        Assert.Throws<CoreException>(() => sink.Commit(3));
        Assert.Same(sun, sink.RemoteEnvironment);
    }

    [Fact]
    public void Edits_are_buffered_until_commit_and_snapshots_reapply_app_light_and_camera()
    {
        var rec = new Recorder();
        var sink = new ProtocolSceneSink(rec) { EnvironmentProvider = () => Presets.GoldenHour.Environment(17) };

        sink.Clear();
        sink.SetMesh(7, Tri);
        sink.SetLayer(new P.LayerUpsert { LayerId = 3, Visible = false });
        sink.SetInstance(new P.InstanceUpsert { InstanceId = 9, MeshId = 7, LayerId = 3 });
        sink.SetCamera(Camera(4));
        sink.SetEnvironment(new P.EnvironmentMessage { Kind = P.EnvironmentKind.Uniform });
        Assert.Empty(rec.Calls); // nothing reaches the core before Commit
        sink.Commit(1);

        Assert.Equal(["clear", "mesh 7", "layer 3 visible=True", "inst 9 visible=True", "env SunSky", "camera 4", "commit 1"], rec.Calls);
        Assert.Equal(P.EnvironmentKind.Uniform, sink.RemoteEnvironment!.Kind); // recorded, not applied

        // Locked camera survives a later snapshot (Clear resets the core camera).
        rec.Calls.Clear();
        sink.CameraLocked = true;
        sink.Clear();
        sink.SetCamera(Camera(99));
        sink.Commit(2);
        Assert.Equal(["clear", "env SunSky", "camera 4", "commit 2"], rec.Calls);
    }

    [Fact]
    public void Lock_accepts_the_first_camera_and_ignores_only_navigation_during_export()
    {
        var rec = new Recorder();
        var sink = new ProtocolSceneSink(rec) { CameraLocked = true };
        sink.Clear();
        sink.SetCamera(Camera(4));
        sink.Commit(1);
        Assert.Contains("camera 4", rec.Calls);
        rec.Calls.Clear();
        sink.SetCamera(Camera(9));
        sink.Commit(2);
        Assert.Empty(rec.Calls);
        Assert.NotEqual(sink.LatestRemoteCamera, sink.AppliedCamera);
        sink.SetCamera(Camera(10));
        sink.SetMesh(7, Tri);
        sink.Commit(3);
        Assert.Equal(["mesh 7", "commit 3"], rec.Calls);
    }

    [Fact]
    public void Unlocked_snapshot_without_camera_uses_the_core_default_and_drops_viewport_metadata()
    {
        var rec = new Recorder();
        var sink = new ProtocolSceneSink(rec);
        var aspects = new List<double?>();
        sink.FrustumAspectChanged += aspects.Add;

        var cam = Camera(4);
        cam.FrustumAspect = 1.5;
        sink.Clear(); sink.SetCamera(cam); sink.Commit(1);
        Assert.Equal(1.5, sink.FrustumAspect);

        rec.Calls.Clear();
        sink.Clear(); sink.Commit(2); // new session's snapshot, no camera
        Assert.Equal(["clear", "commit 2"], rec.Calls); // no stale camera re-applied
        Assert.Null(sink.AppliedCamera);
        Assert.Null(sink.LatestRemoteCamera);
        Assert.Null(sink.FrustumAspect);
        Assert.Equal([1.5, null], aspects);

        // Deltas without a camera leave the current camera alone.
        sink.Clear(); sink.SetCamera(cam); sink.Commit(3);
        rec.Calls.Clear();
        sink.SetInstance(new P.InstanceUpsert { InstanceId = 1, MeshId = 7 });
        sink.Commit(4);
        Assert.Equal(["inst 1 visible=True", "commit 4"], rec.Calls);
        Assert.Equal(1.5, sink.FrustumAspect);
    }

    [Fact]
    public void Locked_snapshot_without_camera_keeps_the_frozen_camera_and_aspect()
    {
        var rec = new Recorder();
        var sink = new ProtocolSceneSink(rec);
        var cam = Camera(4);
        cam.FrustumAspect = 1.5;
        sink.Clear(); sink.SetCamera(cam); sink.Commit(1);

        sink.CameraLocked = true;
        rec.Calls.Clear();
        sink.Clear(); sink.Commit(2);
        Assert.Equal(["clear", "camera 4", "commit 2"], rec.Calls);
        Assert.Equal(1.5, sink.FrustumAspect);
    }

    [Fact]
    public void A_failed_commit_propagates_and_flags_a_snapshot_until_the_next_good_one()
    {
        var rec = new Recorder { FailCommit = true };
        var sink = new ProtocolSceneSink(rec);
        sink.SetInstance(new P.InstanceUpsert { InstanceId = 1, MeshId = 404 });
        // SceneReceiver catches this and sends RequestSnapshot.
        Assert.Throws<CoreException>(() => sink.Commit(5));
        Assert.True(sink.NeedsSnapshot);
        Assert.Equal(1, sink.FailedCommits);

        rec.FailCommit = false;
        rec.Calls.Clear();
        sink.Clear();
        sink.Commit(6);
        Assert.False(sink.NeedsSnapshot);
        Assert.Equal(["clear", "commit 6"], rec.Calls); // the failed batch's edits did not leak
    }

    [Fact]
    public void Core_rejects_a_dangling_mesh_commit_and_the_sink_flags_a_snapshot()
    {
        if (!CoreLibrary.TryLoad()) Assert.Skip("rhinoscape_core.dll not found: " + CoreLibrary.LastLoadError);
        using var session = CoreSession.Create(new SessionOptions(RsBackendKind.Reference, RsDeviceKind.Cpu));
        var sink = new ProtocolSceneSink(new CoreSceneSink(session));
        sink.Clear();
        sink.SetMesh(7, Tri);
        sink.SetInstance(new P.InstanceUpsert { InstanceId = 1, MeshId = 7 });
        sink.Commit(1);

        sink.SetInstance(new P.InstanceUpsert { InstanceId = 2, MeshId = 0xBAD }); // never defined
        var ex = Assert.Throws<CoreException>(() => sink.Commit(2));
        Assert.Equal(RsStatus.NotFound, ex.Status);
        Assert.Equal("rs_scene_commit", ex.Function);
        Assert.True(sink.NeedsSnapshot);

        sink.Clear(); // the requested snapshot replaces everything, including the bad staged edit
        sink.SetMesh(7, Tri);
        sink.SetInstance(new P.InstanceUpsert { InstanceId = 1, MeshId = 7 });
        sink.Commit(3);
        Assert.False(sink.NeedsSnapshot);
    }

    [Fact]
    public void A_sink_commit_failure_inside_the_receiver_sends_RequestSnapshot()
    {
        var rec = new Recorder { FailCommit = true };
        var sent = new List<P.Message>();
        using var receiver = new P.SceneReceiver(new ProtocolSceneSink(rec), sent.Add);
        receiver.HandleMessage(new P.SnapshotBegin { Revision = 1 });
        receiver.HandleMessage(new P.SnapshotEnd { Revision = 1 });
        Assert.Contains(sent, m => m is P.RequestSnapshot);
    }

    [Fact]
    public void Gap_in_revisions_makes_the_receiver_request_a_snapshot_through_this_sink()
    {
        var rec = new Recorder();
        var sink = new ProtocolSceneSink(rec);
        var sent = new List<P.Message>();
        using var receiver = new P.SceneReceiver(sink, sent.Add);
        receiver.HandleMessage(new P.SnapshotBegin { Revision = 1 });
        receiver.HandleMessage(new P.SnapshotEnd { Revision = 1 });
        receiver.HandleMessage(new P.DeltaBegin { Revision = 3 }); // r2 skipped
        Assert.Contains(sent, m => m is P.RequestSnapshot);
        Assert.Equal(["clear", "commit 1"], rec.Calls);
    }

    [Fact]
    public void The_preview_fills_its_pane_and_keeps_the_rhino_frame_inside()
    {
        var pane = new Avalonia.Size(1000, 800);
        Assert.Equal((500u, 400u), Rendering.RenderController.RenderSize(1000, 800, 0.5));
        Assert.Equal(new Avalonia.Rect(0, 150, 1000, 500), Rendering.RenderController.FrameIn(pane, 2.0)); // wide: more above and below
        Assert.Equal(new Avalonia.Rect(300, 0, 400, 800), Rendering.RenderController.FrameIn(pane, 0.5));  // tall: more left and right
        Assert.Equal(new Avalonia.Rect(pane), Rendering.RenderController.FrameIn(pane, null));
        // A resized pane shows the previous render letterboxed until the next one
        // arrives. The frame, the guide and picking follow that picture.
        Assert.Equal(new Avalonia.Rect(90, 120, 540, 360),
            Rendering.RenderController.FrameIn(new(720, 600), new Avalonia.Size(1000, 500), 1.5));
        Assert.Equal(new Avalonia.Rect(0, 150, 1000, 500), Rendering.RenderController.FrameIn(pane, pane, 2.0));
        Assert.Equal(new Avalonia.Rect(0, 150, 1000, 500), Rendering.RenderController.FrameIn(pane, null, 2.0));

        // Only a pane narrower than the frame needs a taller frustum.
        Assert.Equal(1.6, ViewCamera.Overscan(2.0, 1.25), 12);
        Assert.Equal(1, ViewCamera.Overscan(0.5, 1.25));
        Assert.Equal(1, ViewCamera.Overscan(null, 1.25));

        var camera = new CameraData(new(0, -5, 2), default, Vec3.UnitZ, FovYDeg: 40, OrthoHeight: 10, LensShiftX: .2, LensShiftY: -.1);
        Assert.Same(camera, ViewCamera.Widen(camera, 1));
        var wide = ViewCamera.Widen(camera, 1.6);
        Assert.Equal(1.6 * Math.Tan(20 * Math.PI / 180), Math.Tan(wide.FovYDeg * Math.PI / 360), 12);
        Assert.Equal(16, wide.OrthoHeight, 12);
        // The frame keeps its centre: shifts are measured in frame heights.
        Assert.Equal(.125, wide.LensShiftX, 12);
        Assert.Equal(-.0625, wide.LensShiftY, 12);
        Assert.Equal((camera.Eye, camera.Target, camera.Up), (wide.Eye, wide.Target, wide.Up));
        // The core refuses 179 degrees or more. A very wide lens stays below it.
        Assert.InRange(ViewCamera.Widen(camera with { FovYDeg = 178 }, 3).FovYDeg, 178, 178.9);
    }

    [Fact]
    public void Frustum_aspect_is_tracked_and_zero_means_unknown()
    {
        var sink = new ProtocolSceneSink(new Recorder());
        var seen = new List<double?>();
        sink.FrustumAspectChanged += seen.Add;
        var cam = Camera();
        cam.FrustumAspect = 1.6;
        sink.SetCamera(cam);
        sink.SetCamera(cam); // unchanged: no event
        cam.FrustumAspect = 0;
        sink.SetCamera(cam);
        Assert.Equal([1.6, null], seen);
    }

    [Fact]
    public void Percentiles_use_nearest_rank()
    {
        double[] s = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];
        Assert.Equal(50, PipeSmokeRunner.Percentile(s, 0.5));
        Assert.Equal(100, PipeSmokeRunner.Percentile(s, 0.95));
        Assert.StartsWith("n=10, min 10 ms, median 50 ms, p95 100 ms", PipeSmokeRunner.Describe(s));
    }
}
