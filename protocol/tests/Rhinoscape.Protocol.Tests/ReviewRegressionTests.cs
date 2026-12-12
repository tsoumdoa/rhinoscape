using System.IO.Pipes;
using Rhinoscape.Protocol;

namespace Rhinoscape.Protocol.Tests;

/// <summary>Regression tests for the findings of the independent protocol review.</summary>
public class ReviewRegressionTests
{
    private static SceneModel MakeDoc()
    {
        var doc = new SceneModel();
        var box = TestMeshes.Box(1, 1, 1);
        ulong boxId = MeshHasher.Compute(box);
        doc.SetMesh(boxId, box);
        doc.SetLayer(new LayerUpsert { LayerId = 1, FullPath = "Default" });
        for (ulong i = 1; i <= 3; i++)
            doc.SetInstance(new InstanceUpsert { InstanceId = i, MeshId = boxId, LayerId = 1, Transform = TestMeshes.Translation(i, 0, 0) });
        return doc;
    }

    private static void Move(SceneModel doc, SceneSender sender, ulong id, double x)
    {
        InstanceUpsert inst;
        lock (doc)
        {
            inst = doc.Instances[id].Clone();
            inst.Transform = TestMeshes.Translation(x, 0, 0);
            doc.SetInstance(inst);
        }
        using var b = sender.BeginDelta();
        b.UpsertInstance(inst);
        b.Commit();
    }

    // ---- 1: snapshot capture vs concurrent / older coalesced edits

    [Fact]
    public async Task Edit_committed_during_snapshot_capture_is_not_lost()
    {
        var doc = MakeDoc();
        Loopback? link = null;
        bool editDuringCapture = false;
        link = new Loopback(b =>
        {
            lock (doc) doc.WriteTo(b); // captures instance 2 at x=2
            if (editDuringCapture)
            {
                editDuringCapture = false;
                Move(doc, link!.Sender, 2, 42); // concurrent edit after the capture
            }
        });
        using var _ = link;
        await link.Sender.SendSnapshotAsync("initial");
        link.Pump();

        editDuringCapture = true;
        await link.Sender.SendSnapshotAsync("resync");
        link.Pump();

        Assert.True(doc.ContentEquals(link.AppModel, out var diff), diff);
        // The edit's delta came after the snapshot, not before it.
        int snapIdx = link.ToAppLog.FindLastIndex(m => m is SnapshotBegin);
        Assert.Contains(link.ToAppLog.Skip(snapIdx), m => m is InstanceUpsert { InstanceId: 2 } u && u.Transform[3] == 42);
    }

    [Fact]
    public async Task Older_coalesced_edit_does_not_overwrite_newer_capture()
    {
        var doc = MakeDoc();
        using var link = new Loopback(b => { lock (doc) doc.WriteTo(b); }, maxUnacknowledged: 0);
        await link.Sender.SendSnapshotAsync("initial");
        link.Pump();

        link.DeliverToPlugin = false;      // hold acks so the next edit is coalesced, not sent
        Move(doc, link.Sender, 1, 10);     // r2 sent (in flight)
        Move(doc, link.Sender, 3, 5);      // held: x=5
        Assert.True(link.Sender.HasPendingChanges);
        lock (doc)                         // host changes the document again; its delta is not committed yet
        {
            var i3 = doc.Instances[3].Clone();
            i3.Transform = TestMeshes.Translation(7, 0, 0);
            doc.SetInstance(i3);
        }
        await link.Sender.SendSnapshotAsync("resync"); // captures x=7
        Assert.False(link.Sender.HasPendingChanges);    // x=5 is contained in (superseded by) the capture
        link.DeliverToPlugin = true;
        link.Pump();
        Assert.Equal(7, link.AppModel.Instances[3].Transform[3]);
        Assert.True(doc.ContentEquals(link.AppModel, out var diff), diff);
    }

    // ---- 3: oversized frame inside a batch

    [Fact]
    public async Task Oversized_message_faults_the_sender_without_sending_a_partial_batch()
    {
        var doc = MakeDoc();
        using var link = new Loopback(b => { lock (doc) doc.WriteTo(b); });
        await link.Sender.SendSnapshotAsync("initial");
        link.Pump();
        string? fault = null;
        link.Sender.Faulted += (r, _) => fault = r;
        int before = link.ToAppLog.Count;

        using (var b = link.Sender.BeginDelta())
        {
            b.UpsertLayer(new LayerUpsert { LayerId = 9, FullPath = "ok" });
            b.UpsertMaterial(new MaterialUpsert { MaterialId = 9, Name = new string('x', ProtocolConstants.MaxFrameLength + 1) });
            b.Commit();
        }
        link.Pump();
        Assert.Equal(before, link.ToAppLog.Count); // no DeltaBegin without DeltaEnd
        Assert.True(link.Sender.IsFaulted);
        Wait.Until(() => fault is not null, what: "Faulted event");
        Assert.Contains("encoded", fault);
    }

    // ---- 4: snapshot build failure

    [Fact]
    public async Task Throwing_snapshot_fill_faults_the_sender()
    {
        using var link = new Loopback(_ => throw new InvalidOperationException("document busy"));
        Exception? error = null;
        link.Sender.Faulted += (_, e) => error = e;
        await link.Sender.SendSnapshotAsync("initial");
        Wait.Until(() => error is not null, what: "Faulted event");
        Assert.Equal("document busy", error!.Message);
        Assert.True(link.Sender.IsFaulted);
        // The capture fence was released and nothing else is sent.
        var b = link.Sender.BeginDelta();
        b.UpsertLayer(new LayerUpsert { LayerId = 1 });
        b.Commit();
        link.Pump();
        Assert.Empty(link.ToAppLog);
    }

    [Fact]
    public async Task Snapshot_failure_on_the_server_drops_the_session_and_the_app_reconnects()
    {
        string pipe = $"rhinoscape-test-{Guid.NewGuid():N}";
        var doc = MakeDoc();
        int fills = 0;
        var opts = new PipeConnectionOptions { PingInterval = TimeSpan.FromMilliseconds(300) };
        using var server = new SceneServer(pipe, b =>
        {
            if (Interlocked.Increment(ref fills) == 2) throw new InvalidOperationException("boom");
            lock (doc) doc.WriteTo(b);
        }, new SceneServerOptions { Connection = opts });
        server.Start();
        var model = new SceneModel();
        using var client = new SceneClient(pipe, model, new SceneClientOptions { Connection = opts, InitialBackoff = TimeSpan.FromMilliseconds(50) });
        var snapshots = 0;
        client.Committed += (_, s) => { if (s) Interlocked.Increment(ref snapshots); };
        client.Start();
        Wait.Until(() => Volatile.Read(ref snapshots) == 1, what: "first snapshot");

        server.Sender!.InjectRevisionGap();   // app requests a snapshot; the 2nd fill throws
        Move(doc, server.Sender, 1, 3);
        Wait.Until(() => Volatile.Read(ref snapshots) == 2, what: "snapshot in a new session");
        Assert.Equal(2, client.SessionCount);
        await client.StopAsync();
        await server.StopAsync("done");
    }

    // ---- 5: trace callbacks and dispatch failures

    [Fact]
    public async Task Throwing_trace_callback_does_not_drop_messages()
    {
        string pipe = $"rhinoscape-test-{Guid.NewGuid():N}";
        var doc = MakeDoc();
        var opts = new PipeConnectionOptions { PingInterval = TimeSpan.FromMilliseconds(300) };
        Action<Message, bool> badTrace = (m, _) => { if (m is InstanceUpsert or Applied) throw new Exception("trace bug"); };
        using var server = new SceneServer(pipe, b => { lock (doc) doc.WriteTo(b); }, new SceneServerOptions { Connection = opts, Trace = badTrace });
        server.Start();
        var model = new SceneModel();
        using var client = new SceneClient(pipe, model, new SceneClientOptions { Connection = opts, Trace = badTrace });
        int commits = 0, requests = 0;
        client.Committed += (_, _) => Interlocked.Increment(ref commits);
        client.SnapshotRequested += (_, _) => Interlocked.Increment(ref requests);
        client.Start();
        Wait.Until(() => Volatile.Read(ref commits) == 1, what: "snapshot");
        Move(doc, server.Sender!, 2, 9);
        Wait.Until(() => Volatile.Read(ref commits) == 2, what: "delta");
        lock (doc) Assert.True(doc.ContentEquals(model, out var diff), diff);
        Assert.Equal(0, requests);
        await client.StopAsync();
        await server.StopAsync("done");
    }

    [Fact]
    public void Dispatch_failure_discards_the_open_delta()
    {
        var app = new SceneModel();
        var sent = new List<Message>();
        using var rx = new SceneReceiver(app, sent.Add);
        rx.HandleMessage(new SnapshotBegin { Revision = 1 });
        rx.HandleMessage(new LayerUpsert { LayerId = 1 });
        rx.HandleMessage(new SnapshotEnd { Revision = 1, LayerCount = 1 });
        rx.HandleMessage(new DeltaBegin { Revision = 2 });
        rx.HandleMessage(new LayerUpsert { LayerId = 2 });
        rx.HandleDispatchFailure(MessageType.LayerUpsert, new Exception("lost a message"));
        rx.HandleMessage(new DeltaEnd { Revision = 2 });
        Assert.Equal(1, app.CommitCount);
        Assert.Single(app.Layers);
        Assert.Contains(sent, m => m is RequestSnapshot);
    }

    [Fact]
    public void Throwing_committed_observer_does_not_trigger_resync()
    {
        var app = new SceneModel();
        var sent = new List<Message>();
        using var rx = new SceneReceiver(app, sent.Add);
        rx.Committed += (_, _) => throw new Exception("ui bug");
        rx.HandleMessage(new SnapshotBegin { Revision = 1 });
        rx.HandleMessage(new SnapshotEnd { Revision = 1 });
        Assert.Equal(ReceiverState.Synced, rx.State);
        Assert.DoesNotContain(sent, m => m is RequestSnapshot);
    }

    // ---- 2: a closed session must not write into the sink any more

    private sealed class BlockingSink : ISceneSink
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new();
        public int Calls;
        public void Clear() { } public void SetMesh(ulong id, MeshData m) { } public void RemoveMesh(ulong id) { }
        public void SetInstance(InstanceUpsert i) { } public void RemoveInstance(ulong id) { }
        public void SetMaterial(MaterialUpsert m) { } public void RemoveMaterial(uint id) { }
        public void SetLayer(LayerUpsert l) { Interlocked.Increment(ref Calls); Entered.SetResult(); Release.Wait(); }
        public void RemoveLayer(uint id) { } public void SetCamera(CameraMessage c) { } public void SetEnvironment(EnvironmentMessage e) { }
        public void Commit(ulong r) => Interlocked.Increment(ref Calls);
    }

    [Fact]
    public async Task Receiver_dispose_waits_for_in_progress_apply_and_fences_later_calls()
    {
        var sink = new BlockingSink();
        var rx = new SceneReceiver(sink, _ => { });
        rx.HandleMessage(new SnapshotBegin { Revision = 1 });
        rx.HandleMessage(new LayerUpsert { LayerId = 1 });
        var applying = Task.Run(() => rx.HandleMessage(new SnapshotEnd { Revision = 1, LayerCount = 1 }));
        var timeout = TimeSpan.FromSeconds(5);
        Task disposing;
        try
        {
            await sink.Entered.Task.WaitAsync(timeout);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            disposing = Task.Run(() => { started.SetResult(); rx.Dispose(); });
            await started.Task.WaitAsync(timeout);
            await Task.Delay(200);
            Assert.False(disposing.IsCompleted); // blocked until the in-progress batch finishes
        }
        finally { sink.Release.Set(); }
        await Task.WhenAll(disposing, applying).WaitAsync(timeout);
        int calls = sink.Calls; // SetLayer + Commit
        Assert.Equal(2, calls);

        Assert.False(rx.HandleMessage(new SnapshotBegin { Revision = 2 }));
        rx.HandleDecodeFailure(MessageType.Camera, new Exception("x"));
        Assert.Equal(calls, sink.Calls);
    }

    // ---- 6: rollback and nested batch starts

    [Fact]
    public void Snapshot_with_non_increasing_revision_is_rejected()
    {
        var app = new SceneModel();
        var sent = new List<Message>();
        using var rx = new SceneReceiver(app, sent.Add);
        rx.HandleMessage(new SnapshotBegin { Revision = 5 });
        rx.HandleMessage(new SnapshotEnd { Revision = 5 });
        foreach (ulong stale in new ulong[] { 5, 3 })
        {
            rx.HandleMessage(new SnapshotBegin { Revision = stale });
            rx.HandleMessage(new LayerUpsert { LayerId = 1 });
            rx.HandleMessage(new SnapshotEnd { Revision = stale, LayerCount = 1 });
        }
        Assert.Equal(1, app.CommitCount);
        Assert.Equal(5UL, rx.LastAppliedRevision);
        Assert.Empty(app.Layers);
        Assert.Single(sent.OfType<RequestSnapshot>()); // one request, then wait quietly
        rx.HandleMessage(new SnapshotBegin { Revision = 6 });
        rx.HandleMessage(new SnapshotEnd { Revision = 6 });
        Assert.Equal(6UL, rx.LastAppliedRevision);
    }

    [Fact]
    public void SnapshotBegin_inside_an_open_batch_is_rejected()
    {
        var app = new SceneModel();
        var sent = new List<Message>();
        using var rx = new SceneReceiver(app, sent.Add);
        rx.HandleMessage(new SnapshotBegin { Revision = 1 });
        rx.HandleMessage(new SnapshotEnd { Revision = 1 });
        rx.HandleMessage(new DeltaBegin { Revision = 2 });
        rx.HandleMessage(new SnapshotBegin { Revision = 3 });
        Assert.Equal(ReceiverState.Recovering, rx.State);
        rx.HandleMessage(new SnapshotEnd { Revision = 3 });
        Assert.Equal(1, app.CommitCount);
        Assert.Contains(sent, m => m is RequestSnapshot r && r.Reason.Contains("inside an open batch"));
    }

    // ---- 8: mesh range overflow

    [Fact]
    public void Mesh_range_that_would_overflow_is_rejected()
    {
        var tri = TestMeshes.Triangle(1);
        using var writer = new MeshMapWriter(Guid.NewGuid());
        var def = writer.WriteMeshes(new[] { new KeyValuePair<ulong, MeshData>(MeshHasher.Compute(tri), tri) })[0];
        using var reader = new MeshMapReader();
        Assert.True(tri.ContentEquals(reader.Read(def)));

        var bad = new MeshDefine
        {
            MeshId = def.MeshId, VertexCount = def.VertexCount, TriangleCount = def.TriangleCount,
            MapName = def.MapName, Length = def.Length, Offset = ulong.MaxValue - def.Length + 2, // Offset + Length wraps to 1
        };
        Assert.Throws<MeshMapException>(() => reader.Read(bad));
        bad.Offset = 4096 * 1024; // beyond capacity, no wrap
        Assert.Throws<MeshMapException>(() => reader.Read(bad));
        var huge = new MeshDefine { MeshId = 1, VertexCount = uint.MaxValue, TriangleCount = 1, MapName = def.MapName, Length = 0 };
        Assert.Throws<MeshMapException>(() => reader.Read(huge));
    }
}
