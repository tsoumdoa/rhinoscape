using System.Text;

namespace Rhinoscape.Protocol;

/// <summary>
/// Destination of applied scene changes. Maps 1:1 onto the core C API:
/// Clear → rs_scene_clear, SetMesh → rs_mesh_set, RemoveMesh → rs_mesh_remove,
/// SetInstance → rs_instance_set, RemoveInstance → rs_instance_remove,
/// SetMaterial → rs_material_set, SetLayer → rs_layer_set, SetCamera → rs_camera_set,
/// SetEnvironment → rs_environment_set, Commit → rs_scene_commit. RemoveMaterial / RemoveLayer
/// have no core call yet (core.h lacks rs_material_remove / rs_layer_remove); until it does, the
/// app can drop its own bookkeeping for the id. Removes of unknown ids must be ignored.
/// <see cref="SceneReceiver"/> calls it only with validated, complete batches: one
/// Commit per snapshot or delta, never a partial batch. Calls happen sequentially on the
/// connection's receive thread. Implementations must not keep references to the
/// message objects' arrays if they mutate them.
/// </summary>
public interface ISceneSink
{
    void Clear();
    void SetMesh(ulong meshId, MeshData mesh);
    void RemoveMesh(ulong meshId);
    void SetInstance(InstanceUpsert instance);
    void RemoveInstance(ulong instanceId);
    void SetMaterial(MaterialUpsert material);
    void RemoveMaterial(uint materialId);
    void SetLayer(LayerUpsert layer);
    void RemoveLayer(uint layerId);
    void SetCamera(CameraMessage camera);
    void SetEnvironment(EnvironmentMessage environment);
    void Commit(ulong revision);
}

/// <summary>
/// In-memory scene: an <see cref="ISceneSink"/> that just stores everything. Used by tests,
/// the simulator and the plugin's own bookkeeping (it can write itself into a snapshot batch).
/// Edits apply immediately; <see cref="Commit"/> records the revision. Not thread-safe.
/// </summary>
public sealed class SceneModel : ISceneSink
{
    public Dictionary<ulong, MeshData> Meshes { get; } = new();
    public Dictionary<ulong, InstanceUpsert> Instances { get; } = new();
    public Dictionary<uint, MaterialUpsert> Materials { get; } = new();
    public Dictionary<uint, LayerUpsert> Layers { get; } = new();
    public CameraMessage? Camera { get; set; }
    public EnvironmentMessage? Environment { get; set; }
    public ulong Revision { get; private set; }
    public int CommitCount { get; private set; }
    public int ClearCount { get; private set; }

    public void Clear()
    {
        Meshes.Clear(); Instances.Clear(); Materials.Clear(); Layers.Clear();
        Camera = null; Environment = null;
        ClearCount++;
    }

    public void SetMesh(ulong meshId, MeshData mesh) => Meshes[meshId] = mesh;
    public void RemoveMesh(ulong meshId) => Meshes.Remove(meshId);
    public void SetInstance(InstanceUpsert instance) => Instances[instance.InstanceId] = instance.Clone();
    public void RemoveInstance(ulong instanceId) => Instances.Remove(instanceId);
    public void SetMaterial(MaterialUpsert material) => Materials[material.MaterialId] = material;
    public void RemoveMaterial(uint materialId) => Materials.Remove(materialId);
    public void SetLayer(LayerUpsert layer) => Layers[layer.LayerId] = layer;
    public void RemoveLayer(uint layerId) => Layers.Remove(layerId);
    public void SetCamera(CameraMessage camera) => Camera = camera;
    public void SetEnvironment(EnvironmentMessage environment) => Environment = environment;
    public void Commit(ulong revision) { Revision = revision; CommitCount++; }

    /// <summary>Meshes referenced by at least one instance.</summary>
    public HashSet<ulong> ReferencedMeshIds() => new(Instances.Values.Select(i => i.MeshId));

    /// <summary>
    /// Writes the whole scene into a batch (typically a snapshot): every referenced mesh,
    /// materials, layers, instances, camera and environment.
    /// </summary>
    public void WriteTo(SceneBatch batch)
    {
        foreach (var id in ReferencedMeshIds())
        {
            if (!Meshes.TryGetValue(id, out var mesh)) throw new InvalidOperationException($"Instance references unknown mesh {id:x16}.");
            batch.DefineMesh(id, mesh);
        }
        foreach (var m in Materials.Values) batch.UpsertMaterial(m);
        foreach (var l in Layers.Values) batch.UpsertLayer(l);
        foreach (var i in Instances.Values) batch.UpsertInstance(i);
        if (Camera is not null) batch.SetCamera(Camera);
        if (Environment is not null) batch.SetEnvironment(Environment);
    }

    /// <summary>
    /// Structural equality of scene content (revision and counters ignored). Meshes are
    /// compared only if referenced by an instance in either model, unless <paramref name="includeUnreferencedMeshes"/>.
    /// </summary>
    public bool ContentEquals(SceneModel other, out string difference, bool includeUnreferencedMeshes = false)
    {
        var sb = new StringBuilder();
        var meshIdsA = includeUnreferencedMeshes ? new HashSet<ulong>(Meshes.Keys) : ReferencedMeshIds();
        var meshIdsB = includeUnreferencedMeshes ? new HashSet<ulong>(other.Meshes.Keys) : other.ReferencedMeshIds();
        if (!meshIdsA.SetEquals(meshIdsB)) sb.AppendLine($"mesh id sets differ ({meshIdsA.Count} vs {meshIdsB.Count})");
        foreach (var id in meshIdsA.Intersect(meshIdsB))
        {
            Meshes.TryGetValue(id, out var a); other.Meshes.TryGetValue(id, out var b);
            if (a is null || !a.ContentEquals(b)) sb.AppendLine($"mesh {id:x16} differs or is missing");
        }
        CompareDict(sb, "instance", Instances, other.Instances);
        CompareDict(sb, "material", Materials, other.Materials);
        CompareDict(sb, "layer", Layers, other.Layers);
        if (!SameMessage(Camera, other.Camera)) sb.AppendLine("camera differs");
        if (!SameMessage(Environment, other.Environment)) sb.AppendLine("environment differs");
        difference = sb.ToString();
        return difference.Length == 0;
    }

    private static void CompareDict<TKey, TMsg>(StringBuilder sb, string what, Dictionary<TKey, TMsg> a, Dictionary<TKey, TMsg> b)
        where TKey : notnull where TMsg : Message
    {
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var other)) sb.AppendLine($"{what} {kv.Key} only in left");
            else if (!SameMessage(kv.Value, other)) sb.AppendLine($"{what} {kv.Key} differs");
        }
        foreach (var k in b.Keys)
            if (!a.ContainsKey(k)) sb.AppendLine($"{what} {k} only in right");
    }

    private static bool SameMessage(Message? a, Message? b)
    {
        if (a is null || b is null) return a is null && b is null;
        return a.Type == b.Type && MessageCodec.EncodePayload(a).SequenceEqual(MessageCodec.EncodePayload(b));
    }
}
