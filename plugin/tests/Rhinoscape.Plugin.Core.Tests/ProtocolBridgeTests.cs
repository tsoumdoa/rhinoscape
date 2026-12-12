using Rhinoscape.Plugin.Core;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.Plugin.Core.Tests;

/// <summary>Receive-side model, locked because the client applies batches on its receive thread.</summary>
internal sealed class LockedModel : P.ISceneSink
{
    public readonly P.SceneModel Model = new();
    public void Clear() { lock (Model) Model.Clear(); }
    public void SetMesh(ulong id, P.MeshData m) { lock (Model) Model.SetMesh(id, m); }
    public void RemoveMesh(ulong id) { lock (Model) Model.RemoveMesh(id); }
    public void SetInstance(P.InstanceUpsert i) { lock (Model) Model.SetInstance(i); }
    public void RemoveInstance(ulong id) { lock (Model) Model.RemoveInstance(id); }
    public void SetMaterial(P.MaterialUpsert m) { lock (Model) Model.SetMaterial(m); }
    public void RemoveMaterial(uint id) { lock (Model) Model.RemoveMaterial(id); }
    public void SetLayer(P.LayerUpsert l) { lock (Model) Model.SetLayer(l); }
    public void RemoveLayer(uint id) { lock (Model) Model.RemoveLayer(id); }
    public void SetCamera(P.CameraMessage c) { lock (Model) Model.SetCamera(c); }
    public void SetEnvironment(P.EnvironmentMessage e) { lock (Model) Model.SetEnvironment(e); }
    public void Commit(ulong r) { lock (Model) Model.Commit(r); }
    public ulong Revision { get { lock (Model) return Model.Revision; } }
    public int Instances { get { lock (Model) return Model.Instances.Count; } }
}

[Collection("pipes")]
public class ProtocolBridgeTests
{
    private static readonly Guid Box = Guid.NewGuid(), Chair = Guid.NewGuid(), BlockA = Guid.NewGuid(), BlockB = Guid.NewGuid(), Layer0 = Guid.NewGuid();

    private static MeshRecord Tri(float z = 0) =>
        MeshBuilder.FromRhinoFaces(new float[] { 0, 0, z, 1, 0, z, 0, 1, z }, null, null, new[] { 0, 1, 2, 2 })!;

    private static InstanceSource Inst(Guid obj, double x = 0, params Guid[] path) => new()
    {
        ObjectId = obj, InstancePath = path, MaterialKey = 1, LayerId = Layer0,
        Transform = new double[] { 1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 },
    };

    private static void WaitUntil(Func<bool> cond, string what, int ms = 10000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("timed out waiting for " + what);
            Thread.Sleep(10);
        }
    }

    private static (P.SceneClient, LockedModel) Connect(string pipe)
    {
        var model = new LockedModel();
        var client = new P.SceneClient(pipe, model);
        client.Start();
        WaitUntil(() => model.Revision > 0, "snapshot");
        return (client, model);
    }

    [Fact]
    public async Task Deltas_over_the_pipe_equal_a_fresh_snapshot_after_every_edit()
    {
        string pipe = $"rhinoscape-test-{Guid.NewGuid():N}";
        var store = new SceneStore(0.001);
        store.SetLayers(new[] { new LayerSource { Id = Layer0, FullPath = "Default" } });
        store.SetMaterial(1, new MaterialSource { Kind = MaterialKind.Plaster });
        store.SetMesh(Box, 0, Tri());
        store.UpsertInstance(1, Inst(Box));
        store.SetCamera(new CameraRecord { Eye = new Vec3(1, 2, 3), FrustumAspect = 1.6 });
        store.Commit(null); // committed before any app connects

        using var bridge = new ProtocolBridge(store, pipe, new P.SceneServerOptions { DocumentId = Guid.NewGuid(), DocumentName = "t.3dm", UnitScaleToMetres = 0.001 });
        bridge.Start();
        var (client, live) = Connect(pipe);
        Assert.Equal(1, live.Instances);

        var edits = new (string, Action)[]
        {
            ("add blocks", () => { store.SetMesh(Chair, 0, Tri(1)); store.UpsertInstance(2, Inst(Chair, 1, BlockA)); store.UpsertInstance(3, Inst(Chair, 2, BlockB)); }),
            ("move", () => { store.RemoveInstance(1); store.RemoveMeshes(Box); store.SetMesh(Guid.NewGuid(), 0, Tri(5)); store.UpsertInstance(4, Inst(Box) with { MeshSourceId = Guid.Empty }); store.SetMesh(Box, 0, Tri(7)); }),
            ("delete", () => store.RemoveInstance(3)),
            ("material", () => { store.SetMaterial(9, new MaterialSource { Kind = MaterialKind.Metal }); store.SetInstanceMaterial(2, 9); }),
            ("camera", () => store.SetCamera(new CameraRecord { Eye = new Vec3(5, 5, 5), FrustumAspect = 1.6 })),
            ("undo delete", () => store.UpsertInstance(5, Inst(Chair, 2, BlockB))),
        };
        foreach (var (name, edit) in edits)
        {
            edit();
            Assert.True(bridge.Commit(), name);
            var sender = bridge.Server.Sender!;
            WaitUntil(() => live.Revision == sender.Revision, name + " delta applied");

            await client.StopAsync("compare");
            client.Dispose();
            var (fresh, freshModel) = Connect(pipe);
            lock (live.Model) lock (freshModel.Model)
                Assert.True(live.Model.ContentEquals(freshModel.Model, out var diff), $"after '{name}': {diff}");
            (client, live) = (fresh, freshModel); // the next delta applies on top of this snapshot
        }
        Assert.Equal(1.6, live.Model.Camera!.FrustumAspect);
        Assert.Equal(3, live.Instances);
        await client.StopAsync("done");
        client.Dispose();
        await bridge.StopAsync("test over");
    }

    [Fact]
    public void Without_an_app_commits_still_advance_the_store()
    {
        var store = new SceneStore(1);
        store.SetMesh(Box, 0, Tri());
        store.UpsertInstance(1, Inst(Box));
        using var bridge = new ProtocolBridge(store, $"rhinoscape-test-{Guid.NewGuid():N}", new P.SceneServerOptions());
        Assert.True(bridge.Commit());
        Assert.Equal(1, store.Stats.Instances);
        Assert.False(store.HasPendingChanges);
    }
}
