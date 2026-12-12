namespace Rhinoscape.Plugin.Core;

public enum BatchKind
{
    /// <summary>Replaces the whole scene (SnapshotBegin ... SnapshotEnd).</summary>
    Snapshot,
    /// <summary>Incremental changes on top of the previous batch (DeltaBegin ... DeltaEnd).</summary>
    Delta,
}

/// <summary>
/// Receives translated scene changes in batches. Every call happens between
/// <see cref="BeginBatch"/> and <see cref="EndBatch"/>. Within a batch the order is:
/// materials, layers, mesh definitions, instance removals, instance upserts,
/// mesh releases, layer removals, camera, environment. A mesh is always defined before the first
/// instance that references it and released only after its last instance is gone.
/// Revision numbers belong to the transport (protocol/ SceneSender), not to this layer.
/// </summary>
public interface ISceneSink
{
    void BeginBatch(BatchKind kind);
    void DefineMesh(MeshRecord mesh);
    void ReleaseMesh(ulong meshId);
    void UpsertInstance(InstanceRecord instance);
    void RemoveInstance(ulong instanceId);
    void UpsertMaterial(MaterialRecord material);
    void UpsertLayer(LayerRecord layer);
    /// <summary>A layer was purged from the document (deltas only; no instance references it any more).</summary>
    void RemoveLayer(uint layerId);
    void SetCamera(CameraRecord camera);
    void SetEnvironment(EnvironmentRecord environment);
    void EndBatch();
}
