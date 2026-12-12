using Rhinoscape.Protocol;

namespace Rhinoscape.Protocol.Tests;

public class SyncTests
{
    /// <summary>A small "document" the fake plugin owns; snapshots are filled from it.</summary>
    private static SceneModel MakeDoc()
    {
        var doc = new SceneModel();
        var box = TestMeshes.Box(1, 1, 1);
        ulong boxId = MeshHasher.Compute(box);
        doc.SetMesh(boxId, box);
        doc.SetMaterial(new MaterialUpsert { MaterialId = 1, Name = "White" });
        doc.SetLayer(new LayerUpsert { LayerId = 1, FullPath = "Default", Color = new Color3(1, 1, 1) });
        for (ulong i = 1; i <= 3; i++)
            doc.SetInstance(new InstanceUpsert { InstanceId = i, MeshId = boxId, MaterialId = 1, LayerId = 1, Transform = TestMeshes.Translation(i * 2, 0, 0) });
        doc.SetCamera(new CameraMessage { Eye = new Vector3d(10, -10, 5), ViewportName = "Perspective" });
        doc.SetEnvironment(new EnvironmentMessage { Kind = EnvironmentKind.SunSky });
        return doc;
    }

    private static Loopback Connect(SceneModel doc, int maxUnacked = 2)
    {
        var link = new Loopback(b => { lock (doc) doc.WriteTo(b); }, maxUnacked);
        link.Sender.SendSnapshotAsync("initial").Wait();
        link.Pump();
        return link;
    }

    [Fact]
    public void Initial_snapshot_reproduces_the_document_and_releases_maps()
    {
        var doc = MakeDoc();
        using var link = Connect(doc);
        Assert.Equal(ReceiverState.Synced, link.Receiver.State);
        Assert.Equal(1UL, link.Receiver.LastAppliedRevision);
        Assert.True(doc.ContentEquals(link.AppModel, out var diff), diff);
        Assert.Equal(1, link.AppModel.CommitCount);
        Assert.Single(link.ToAppLog.OfType<MeshDefine>()); // 3 instances share one mesh
        Assert.Equal(0, link.Sender.LiveMeshMapCount);   // MeshesReceived came back
        Assert.Contains(link.ToPluginLog, m => m is Applied { Revision: 1 });
    }

    [Fact]
    public void Delta_with_skipped_revision_triggers_RequestSnapshot_and_recovers()
    {
        var doc = MakeDoc();
        using var link = Connect(doc);
        ulong r = link.Receiver.LastAppliedRevision!.Value;

        // Hand-crafted gap: r+2 instead of r+1.
        link.Receiver.HandleMessage(new DeltaBegin { Revision = r + 2 });
        Assert.Equal(ReceiverState.Recovering, link.Receiver.State);
        link.Receiver.HandleMessage(new InstanceRemove { InstanceId = 1 });
        link.Receiver.HandleMessage(new DeltaEnd { Revision = r + 2 });
        Assert.Equal(1, link.AppModel.CommitCount); // nothing applied
        Assert.Equal(1, link.Receiver.SnapshotRequestCount);

        link.Pump(); // RequestSnapshot reaches the sender, snapshot comes back
        var req = Assert.Single(link.ToPluginLog.OfType<RequestSnapshot>());
        Assert.Contains("gap", req.Reason);
        Assert.Equal(ReceiverState.Synced, link.Receiver.State);
        Assert.Equal(2, link.AppModel.ClearCount);
        Assert.True(doc.ContentEquals(link.AppModel, out var diff), diff);
    }

    [Fact]
    public void Lost_delta_on_the_wire_is_repaired_by_snapshot()
    {
        var doc = MakeDoc();
        using var link = Connect(doc);
        ulong dropRev = link.Sender.Revision + 1;
        bool dropping = false;
        link.AppFilter = m =>
        {
            if (m is DeltaBegin db && db.Revision == dropRev) dropping = true;
            bool keep = !dropping;
            if (m is DeltaEnd de && de.Revision == dropRev) dropping = false;
            return keep;
        };

        for (int step = 0; step < 3; step++)
        {
            using var b = link.Sender.BeginDelta();
            lock (doc)
            {
                var inst = doc.Instances[2].Clone();
                inst.Transform = TestMeshes.Translation(step, step, 0);
                doc.SetInstance(inst);
                b.UpsertInstance(inst);
            }
            b.Commit();
            link.Pump();
        }
        Assert.Equal(1, link.Receiver.SnapshotRequestCount);
        Assert.Equal(ReceiverState.Synced, link.Receiver.State);
        Assert.True(doc.ContentEquals(link.AppModel, out var diff), diff);
    }

    [Fact]
    public void Snapshot_with_mismatching_counts_is_discarded()
    {
        var app = new SceneModel();
        var sent = new List<Message>();
        using var rx = new SceneReceiver(app, sent.Add);
        rx.HandleMessage(new SnapshotBegin { Revision = 5 });
        rx.HandleMessage(new LayerUpsert { LayerId = 1, FullPath = "A" });
        rx.HandleMessage(new MaterialUpsert { MaterialId = 1, Name = "M" });
        rx.HandleMessage(new SnapshotEnd { Revision = 5, LayerCount = 2, MaterialCount = 1 });

        Assert.Equal(0, app.ClearCount);
        Assert.Equal(0, app.CommitCount);
        Assert.Empty(app.Layers);
        Assert.Null(rx.LastAppliedRevision);
        Assert.Equal(ReceiverState.Recovering, rx.State);
        Assert.Contains(sent, m => m is RequestSnapshot rs && rs.Reason.Contains("counts"));
        Assert.DoesNotContain(sent, m => m is Applied);

        // A correct snapshot afterwards is accepted.
        rx.HandleMessage(new SnapshotBegin { Revision = 6 });
        rx.HandleMessage(new LayerUpsert { LayerId = 1, FullPath = "A" });
        rx.HandleMessage(new SnapshotEnd { Revision = 6, LayerCount = 1 });
        Assert.Equal(6UL, rx.LastAppliedRevision);
        Assert.Single(app.Layers);
        Assert.Contains(sent, m => m is Applied { Revision: 6 });
    }

    [Fact]
    public void Missing_mesh_and_decode_failure_request_snapshots()
    {
        var app = new SceneModel();
        var sent = new List<Message>();
        using var rx = new SceneReceiver(app, sent.Add);
        rx.HandleMessage(new SnapshotBegin { Revision = 1 });
        rx.HandleMessage(new SnapshotEnd { Revision = 1 });
        Assert.Equal(ReceiverState.Synced, rx.State);

        string? reason = null; ErrorCode code = 0;
        rx.SnapshotRequested += (r, c) => { reason = r; code = c; };
        rx.HandleMessage(new DeltaBegin { Revision = 2 });
        rx.HandleMessage(new InstanceUpsert { InstanceId = 1, MeshId = 1234 });
        Assert.Equal(ErrorCode.MissingMesh, code);
        Assert.Equal(ReceiverState.Recovering, rx.State);
        rx.HandleMessage(new DeltaEnd { Revision = 2 });
        Assert.Equal(1, app.CommitCount);

        rx.HandleMessage(new SnapshotBegin { Revision = 3 });
        rx.HandleMessage(new SnapshotEnd { Revision = 3 });
        rx.HandleMessage(new DeltaBegin { Revision = 4 });
        rx.HandleDecodeFailure(MessageType.InstanceUpsert, new ProtocolDecodeException("bad"));
        Assert.Equal(ErrorCode.DecodeFailure, code);
        Assert.Equal(2, sent.OfType<RequestSnapshot>().Count());
        Assert.NotNull(reason);
    }

    [Fact]
    public void Sender_dedupes_meshes_and_releases_unused_ones()
    {
        var doc = MakeDoc();
        using var link = Connect(doc);
        ulong boxId = doc.Instances[1].MeshId;
        var tri = TestMeshes.Triangle(1);
        int definesBefore = link.ToAppLog.OfType<MeshDefine>().Count();

        // Reuse an existing mesh: no MeshDefine.
        using (var b = link.Sender.BeginDelta())
        {
            b.DefineMesh(boxId, doc.Meshes[boxId]);
            b.UpsertInstance(new InstanceUpsert { InstanceId = 10, MeshId = boxId, MaterialId = 1, LayerId = 1 });
            b.Commit();
        }
        link.Pump();
        Assert.Equal(definesBefore, link.ToAppLog.OfType<MeshDefine>().Count());

        // New mesh used twice in one batch: one MeshDefine.
        ulong triId;
        using (var b = link.Sender.BeginDelta())
        {
            triId = b.DefineMesh(tri);
            b.UpsertInstance(new InstanceUpsert { InstanceId = 11, MeshId = triId });
            b.UpsertInstance(new InstanceUpsert { InstanceId = 12, MeshId = triId });
            b.Commit();
        }
        link.Pump();
        Assert.Equal(definesBefore + 1, link.ToAppLog.OfType<MeshDefine>().Count());
        Assert.True(link.Sender.IsMeshAvailable(triId));

        // Remove both triangle instances: MeshRelease.
        using (var b = link.Sender.BeginDelta())
        {
            b.RemoveInstance(11);
            b.RemoveInstance(12);
            b.Commit();
        }
        link.Pump();
        Assert.Contains(link.ToAppLog, m => m is MeshRelease r && r.MeshId == triId);
        Assert.False(link.AppModel.Meshes.ContainsKey(triId));
        Assert.False(link.Sender.IsMeshAvailable(triId));
        Assert.Equal(0, link.Sender.LiveMeshMapCount);

        // Referencing an undefined mesh is a host bug.
        var bad = link.Sender.BeginDelta();
        bad.UpsertInstance(new InstanceUpsert { InstanceId = 13, MeshId = 0xBAD });
        Assert.Throws<InvalidOperationException>(() => bad.Commit());
    }

    [Fact]
    public void Material_and_layer_removes_apply_and_are_rejected_in_snapshots()
    {
        var doc = MakeDoc();
        using var link = Connect(doc);
        using (var b = link.Sender.BeginDelta())
        {
            b.UpsertMaterial(new MaterialUpsert { MaterialId = 2, Name = "Temp" });
            b.UpsertLayer(new LayerUpsert { LayerId = 2, FullPath = "Temp" });
            b.Commit();
        }
        link.Pump();
        Assert.True(link.AppModel.Materials.ContainsKey(2));
        using (var b = link.Sender.BeginDelta())
        {
            b.RemoveMaterial(2);
            b.RemoveLayer(2);
            b.RemoveLayer(77); // never sent: filtered out by the sender
            b.Commit();
        }
        link.Pump();
        Assert.False(link.AppModel.Materials.ContainsKey(2));
        Assert.False(link.AppModel.Layers.ContainsKey(2));
        Assert.Single(link.ToAppLog.OfType<LayerRemove>());
        Assert.Single(link.ToAppLog.OfType<MaterialRemove>());
        Assert.True(doc.ContentEquals(link.AppModel, out var diff), diff);

        Assert.Throws<InvalidOperationException>(() => link.Sender.BeginSnapshot().RemoveLayer(1));

        var app = new SceneModel();
        var sent = new List<Message>();
        using var rx = new SceneReceiver(app, sent.Add);
        rx.HandleMessage(new SnapshotBegin { Revision = 1 });
        rx.HandleMessage(new MaterialRemove { MaterialId = 1 });
        rx.HandleMessage(new SnapshotEnd { Revision = 1 });
        Assert.Equal(0, app.CommitCount);
        Assert.Contains(sent, m => m is RequestSnapshot);
    }

    [Fact]
    public void Sender_coalesces_while_more_than_two_revisions_are_unacknowledged()
    {
        var doc = MakeDoc();
        using var link = Connect(doc);
        link.DeliverToPlugin = false; // withhold Applied acks

        for (int i = 0; i < 10; i++)
        {
            using var b = link.Sender.BeginDelta();
            var inst = doc.Instances[1].Clone();
            inst.Transform = TestMeshes.Translation(0, i, 0);
            doc.SetInstance(inst);
            b.UpsertInstance(inst);
            b.Commit();
        }
        link.Pump();
        Assert.Equal(3, link.Sender.DeltasSent); // r2, r3, r4 in flight; the rest coalesced
        Assert.True(link.Sender.HasPendingChanges);

        link.DeliverToPlugin = true;
        link.Pump();
        Assert.Equal(4, link.Sender.DeltasSent); // one coalesced delta with the final state
        Assert.False(link.Sender.HasPendingChanges);
        Assert.True(doc.ContentEquals(link.AppModel, out var diff), diff);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 2)]
    [InlineData(3, 100)]
    public void Incremental_result_equals_fresh_snapshot(int seed, int maxUnacked)
    {
        var rng = new Random(seed);
        var doc = MakeDoc();
        using var link = Connect(doc, maxUnacked);
        var meshes = new List<MeshData> { TestMeshes.Box(1, 1, 1), TestMeshes.Box(2, 1, 0.5f), TestMeshes.Triangle(1), TestMeshes.Triangle(3) };
        ulong nextInstance = 100;

        for (int step = 0; step < 200; step++)
        {
            using var b = link.Sender.BeginDelta();
            int ops = rng.Next(1, 6);
            lock (doc)
            {
                for (int k = 0; k < ops; k++)
                {
                    switch (rng.Next(7))
                    {
                        case 0: case 1: // add instance
                        {
                            var mesh = meshes[rng.Next(meshes.Count)];
                            ulong id = MeshHasher.Compute(mesh);
                            doc.SetMesh(id, mesh);
                            b.DefineMesh(id, mesh);
                            var inst = new InstanceUpsert { InstanceId = nextInstance++, MeshId = id, MaterialId = (uint)rng.Next(1, 3), LayerId = 1, Transform = TestMeshes.Translation(rng.NextDouble(), rng.NextDouble(), 0) };
                            doc.SetInstance(inst); b.UpsertInstance(inst);
                            break;
                        }
                        case 2: // move or re-mesh an instance
                        {
                            if (doc.Instances.Count == 0) break;
                            var inst = doc.Instances.Values.ElementAt(rng.Next(doc.Instances.Count)).Clone();
                            inst.Transform = TestMeshes.Translation(rng.NextDouble() * 10, 0, 0);
                            if (rng.Next(2) == 0)
                            {
                                var mesh = meshes[rng.Next(meshes.Count)];
                                inst.MeshId = MeshHasher.Compute(mesh);
                                doc.SetMesh(inst.MeshId, mesh);
                                b.DefineMesh(inst.MeshId, mesh);
                            }
                            doc.SetInstance(inst); b.UpsertInstance(inst);
                            break;
                        }
                        case 3: // remove an instance
                        {
                            if (doc.Instances.Count == 0) break;
                            ulong id = doc.Instances.Keys.ElementAt(rng.Next(doc.Instances.Count));
                            doc.RemoveInstance(id); b.RemoveInstance(id);
                            break;
                        }
                        case 4: // layer visibility / colour, sometimes delete the layer
                        {
                            if (rng.Next(4) == 0)
                            {
                                uint lid = (uint)rng.Next(1, 4);
                                doc.RemoveLayer(lid); b.RemoveLayer(lid);
                                break;
                            }
                            var l = new LayerUpsert { LayerId = (uint)rng.Next(1, 4), FullPath = "L", Color = new Color3((float)rng.NextDouble(), 0, 0), Visible = rng.Next(2) == 0 };
                            doc.SetLayer(l); b.UpsertLayer(l);
                            break;
                        }
                        case 5: // material, sometimes delete it
                        {
                            if (rng.Next(4) == 0)
                            {
                                uint mid = (uint)rng.Next(1, 4);
                                doc.RemoveMaterial(mid); b.RemoveMaterial(mid);
                                break;
                            }
                            var m = new MaterialUpsert { MaterialId = (uint)rng.Next(1, 4), Name = "M" + step, Roughness = (float)rng.NextDouble() };
                            doc.SetMaterial(m); b.UpsertMaterial(m);
                            break;
                        }
                        case 6: // camera
                        {
                            var c = new CameraMessage { Eye = new Vector3d(rng.NextDouble(), 5, 5), ViewportName = "Perspective" };
                            doc.SetCamera(c); b.SetCamera(c);
                            break;
                        }
                    }
                }
            }
            b.Commit();
            if (rng.Next(4) == 0) link.Pump(idleMs: 20); // sometimes let acks lag so coalescing kicks in
        }
        link.Pump();
        Assert.False(link.Sender.HasPendingChanges);
        Assert.Equal(0, link.Receiver.SnapshotRequestCount);
        Assert.Equal(ReceiverState.Synced, link.Receiver.State);

        // Incremental app state == plugin document.
        Assert.True(doc.ContentEquals(link.AppModel, out var diff), diff);
        // App holds exactly the meshes still referenced (MeshRelease works).
        Assert.True(link.AppModel.ReferencedMeshIds().SetEquals(link.AppModel.Meshes.Keys));

        // ... and == a fresh load of the same document through a new session.
        using var fresh = Connect(doc);
        Assert.True(fresh.AppModel.ContentEquals(link.AppModel, out diff, includeUnreferencedMeshes: true), diff);
        Assert.Equal(0, link.Sender.LiveMeshMapCount);
    }
}
