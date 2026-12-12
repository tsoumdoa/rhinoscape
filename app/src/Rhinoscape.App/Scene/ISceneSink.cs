namespace Rhinoscape.App.Scene;

/// <summary>
/// Receives scene edits and applies them atomically on <see cref="Commit"/>.
/// Shaped after the protocol's snapshot/delta messages so that, in phase 2,
/// the protocol's own sink can be adapted onto this with a thin shim:
/// SnapshotBegin → <see cref="Clear"/>, upserts/removes map 1:1, SnapshotEnd or
/// DeltaEnd → <see cref="Commit"/>.
/// </summary>
public interface ISceneSink
{
    /// <summary>Drops all staged and committed scene content (snapshot start).</summary>
    void Clear();

    void UpsertMesh(ulong meshId, MeshData mesh);
    void RemoveMesh(ulong meshId);

    void UpsertInstance(ulong instanceId, InstanceData instance);
    void RemoveInstance(ulong instanceId);

    void UpsertMaterial(uint materialId, MaterialData material);
    void UpsertLayer(uint layerId, LayerData layer);

    void SetCamera(CameraData camera);
    void SetEnvironment(EnvironmentData environment);

    /// <summary>Applies everything staged since the last commit as <paramref name="revision"/>.</summary>
    void Commit(ulong revision);
}
