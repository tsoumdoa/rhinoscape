using System.IO.Pipes;
using Rhinoscape.Protocol;

namespace Rhinoscape.Protocol.Tests;

[CollectionDefinition("pipes", DisableParallelization = true)]
public class PipeCollection { }

/// <summary>Real named pipe + memory-mapped files, server and client in-process. Not run in parallel with
/// CPU-heavy tests so that short heartbeat intervals stay meaningful.</summary>
[Collection("pipes")]
public class PipeIntegrationTests
{
    /// <summary>Fast enough to test timeouts in well under a second.</summary>
    private static readonly PipeConnectionOptions FastHeartbeat = new() { PingInterval = TimeSpan.FromMilliseconds(150), MaxMissedPongs = 3 };
    /// <summary>For tests about data flow, where a spurious timeout would only add noise.</summary>
    private static readonly PipeConnectionOptions RelaxedHeartbeat = new() { PingInterval = TimeSpan.FromMilliseconds(300), MaxMissedPongs = 3 };

    private static string NewPipeName() => $"rhinoscape-test-{Guid.NewGuid():N}";

    /// <summary>A synthetic document: 1 box mesh shared by many instances, 1 triangle, layers, camera.</summary>
    private static SceneModel MakeDoc(int instances)
    {
        var doc = new SceneModel();
        var box = TestMeshes.Box(0.5f, 0.5f, 1);
        var tri = TestMeshes.Triangle(4);
        ulong boxId = MeshHasher.Compute(box), triId = MeshHasher.Compute(tri);
        doc.SetMesh(boxId, box); doc.SetMesh(triId, tri);
        doc.SetMaterial(new MaterialUpsert { MaterialId = 1, Name = "Concrete" });
        doc.SetLayer(new LayerUpsert { LayerId = 1, FullPath = "Ground" });
        doc.SetLayer(new LayerUpsert { LayerId = 2, FullPath = "Chairs" });
        doc.SetInstance(new InstanceUpsert { InstanceId = 1, MeshId = triId, LayerId = 1, MaterialId = 1 });
        for (int i = 0; i < instances; i++)
            doc.SetInstance(new InstanceUpsert { InstanceId = 1000UL + (ulong)i, MeshId = boxId, LayerId = 2, MaterialId = 1, Transform = TestMeshes.Translation(i % 40, i / 40, 0) });
        doc.SetCamera(new CameraMessage { Eye = new Vector3d(-5, -5, 3), ViewportName = "Perspective" });
        doc.SetEnvironment(new EnvironmentMessage { Kind = EnvironmentKind.SunSky });
        return doc;
    }

    private sealed class LockedSink : ISceneSink
    {
        public readonly SceneModel Model = new();
        public void Clear() { lock (Model) Model.Clear(); }
        public void SetMesh(ulong id, MeshData m) { lock (Model) Model.SetMesh(id, m); }
        public void RemoveMesh(ulong id) { lock (Model) Model.RemoveMesh(id); }
        public void SetInstance(InstanceUpsert i) { lock (Model) Model.SetInstance(i); }
        public void RemoveInstance(ulong id) { lock (Model) Model.RemoveInstance(id); }
        public void SetMaterial(MaterialUpsert m) { lock (Model) Model.SetMaterial(m); }
        public void SetLayer(LayerUpsert l) { lock (Model) Model.SetLayer(l); }
        public void RemoveMaterial(uint id) { lock (Model) Model.RemoveMaterial(id); }
        public void RemoveLayer(uint id) { lock (Model) Model.RemoveLayer(id); }
        public void SetCamera(CameraMessage c) { lock (Model) Model.SetCamera(c); }
        public void SetEnvironment(EnvironmentMessage e) { lock (Model) Model.SetEnvironment(e); }
        public void Commit(ulong r) { lock (Model) Model.Commit(r); }
        public bool Matches(SceneModel doc, out string diff) { lock (Model) lock (doc) return doc.ContentEquals(Model, out diff); }
    }

    [Fact]
    public async Task Snapshot_and_deltas_flow_over_a_real_pipe()
    {
        string pipe = NewPipeName();
        var doc = MakeDoc(2000);
        using var server = new SceneServer(pipe, b => { lock (doc) doc.WriteTo(b); },
            new SceneServerOptions { DocumentName = "test.3dm", DocumentId = Guid.NewGuid(), Connection = RelaxedHeartbeat });
        server.Start();

        var sink = new LockedSink();
        using var client = new SceneClient(pipe, sink, new SceneClientOptions { Connection = RelaxedHeartbeat });
        var commits = new List<(ulong, bool)>();
        client.Committed += (r, s) => { lock (commits) commits.Add((r, s)); };
        client.Start();

        Wait.Until(() => { lock (commits) return commits.Count >= 1; }, what: "initial snapshot");
        Assert.Equal("test.3dm", client.Session!.DocumentName);
        Assert.Equal(server.SessionId, client.Session.SessionId);
        Assert.True(sink.Matches(doc, out var diff), diff);
        Assert.Equal(2001, sink.Model.Instances.Count);
        Assert.Equal(2, sink.Model.Meshes.Count);

        // Delta: move one chair, hide a layer, remove the ground.
        using (var b = server.BeginDelta()!)
        {
            lock (doc)
            {
                var chair = doc.Instances[1005].Clone();
                chair.Transform = TestMeshes.Translation(100, 100, 0);
                doc.SetInstance(chair); b.UpsertInstance(chair);
                var layer = new LayerUpsert { LayerId = 2, FullPath = "Chairs", Visible = false };
                doc.SetLayer(layer); b.UpsertLayer(layer);
                doc.RemoveInstance(1); b.RemoveInstance(1);
            }
            b.Commit();
        }
        Wait.Until(() => { lock (commits) return commits.Count >= 2; }, what: "delta");
        Assert.True(sink.Matches(doc, out diff), diff);
        Assert.Single(sink.Model.Meshes); // the triangle was released
        Wait.Until(() => server.Sender!.LiveMeshMapCount == 0, what: "maps released");

        // Stay connected across several heartbeat intervals (pings answered).
        await Task.Delay(1500);
        Assert.Equal(ClientState.Connected, client.State);
        Assert.Equal(1, client.SessionCount);

        // Clean Goodbye from the plugin.
        DisconnectInfo? info = null;
        client.Disconnected += i => info = i;
        await server.StopAsync("document closed");
        Wait.Until(() => info is not null, what: "client disconnect");
        Assert.True(info!.Clean);
        Assert.Contains("document closed", info.Reason);
        await client.StopAsync();
    }

    [Fact]
    public async Task Heartbeat_timeout_and_reconnect_produce_new_sessions_and_snapshots()
    {
        string pipe = NewPipeName();
        var doc = MakeDoc(50);
        var ended = new List<(Guid, DisconnectInfo)>();
        using var server = new SceneServer(pipe, b => { lock (doc) doc.WriteTo(b); },
            new SceneServerOptions { Connection = FastHeartbeat });
        server.SessionEnded += (id, i) => { lock (ended) ended.Add((id, i)); };
        server.Start();

        // 1. A silent client: says Hello, reads Welcome, then never reads or answers pings.
        Guid silentSession;
        using (var raw = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await raw.ConnectAsync(5000);
            var w = new FrameWriter(raw);
            await w.WriteAsync(new Hello { AppVersion = "silent" });
            var reader = new FrameReader(raw);
            var f = await reader.ReadFrameAsync();
            var welcome = Assert.IsType<Welcome>(MessageCodec.DecodePayload(f!.Value.Type, f.Value.Payload, 0, f.Value.Payload.Length));
            silentSession = welcome.SessionId;

            Wait.Until(() => { lock (ended) return ended.Count == 1; }, timeoutMs: 5000, what: "heartbeat timeout");
            Assert.Equal(silentSession, ended[0].Item1);
            Assert.Contains("heartbeat", ended[0].Item2.Reason);
        }

        // 2. A real client connects: new session, full snapshot.
        var sink = new LockedSink();
        using var client = new SceneClient(pipe, sink, new SceneClientOptions { Connection = FastHeartbeat, InitialBackoff = TimeSpan.FromMilliseconds(50) });
        var sessions = new List<Guid>();
        var snapshots = new List<ulong>();
        client.Connected += w => { lock (sessions) sessions.Add(w.SessionId); };
        client.Committed += (r, s) => { if (s) lock (snapshots) snapshots.Add(r); };
        client.Start();
        Wait.Until(() => { lock (snapshots) return snapshots.Count == 1; }, what: "first snapshot");
        Assert.NotEqual(silentSession, sessions[0]);
        Assert.True(sink.Matches(doc, out var diff), diff);

        // 3. The plugin side drops the pipe (e.g. crash of the connection): client reconnects, new session, new snapshot.
        lock (doc) doc.RemoveInstance(1000); // changed while disconnected: must arrive via the new snapshot
        server.DropConnection("test drop");
        Wait.Until(() => { lock (snapshots) return snapshots.Count == 2; }, what: "snapshot after reconnect");
        Assert.Equal(2, sessions.Distinct().Count());
        Assert.Equal(server.SessionId, sessions[1]);
        Assert.Equal(1UL, snapshots[1]); // revisions restart per session
        Assert.True(sink.Matches(doc, out diff), diff);

        // 4. The app side drops (e.g. app killed and restarted): again a new session.
        client.DropConnection("app restart");
        Wait.Until(() => { lock (snapshots) return snapshots.Count == 3; }, what: "snapshot after app reconnect");
        Assert.Equal(3, sessions.Distinct().Count());
        Assert.Equal(ClientState.Connected, client.State);

        await client.StopAsync();
        await server.StopAsync("done");
    }

    [Fact]
    public async Task Version_mismatch_gets_an_error()
    {
        string pipe = NewPipeName();
        using var server = new SceneServer(pipe, _ => { }, new SceneServerOptions { Connection = FastHeartbeat });
        server.Start();
        using var raw = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await raw.ConnectAsync(5000);
        await new FrameWriter(raw).WriteAsync(new Hello { ProtocolVersion = 99 });
        var f = await new FrameReader(raw).ReadFrameAsync();
        var err = Assert.IsType<ErrorMessage>(MessageCodec.DecodePayload(f!.Value.Type, f.Value.Payload, 0, f.Value.Payload.Length));
        Assert.Equal(ErrorCode.VersionMismatch, err.Code);
        await server.StopAsync("done");
    }
}
