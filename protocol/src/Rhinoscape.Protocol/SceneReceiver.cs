namespace Rhinoscape.Protocol;

public enum ReceiverState
{
    /// <summary>New session, no snapshot applied yet.</summary>
    AwaitingSnapshot,
    /// <summary>Scene is at <see cref="SceneReceiver.LastAppliedRevision"/>, between batches.</summary>
    Synced,
    ReceivingSnapshot,
    ReceivingDelta,
    /// <summary>Staged state was discarded and RequestSnapshot sent; everything is ignored until the next SnapshotBegin.</summary>
    Recovering,
}

/// <summary>
/// App side state machine from docs/protocol.md. Stages snapshots and deltas, applies
/// them to an <see cref="ISceneSink"/> only when complete and valid (one Commit per batch),
/// and on a revision gap, decode failure, missing mesh or any protocol violation discards
/// staged state and sends RequestSnapshot. Sends Applied after each commit and
/// MeshesReceived for every mesh map referenced by a batch once that batch ends or is discarded.
/// Feed it from <see cref="PipeConnection.MessageReceived"/> and <see cref="PipeConnection.DecodeFailed"/>.
/// </summary>
public sealed class SceneReceiver : IDisposable
{
    private readonly ISceneSink _sink;
    private readonly Action<Message> _send;
    private readonly MeshMapReader _meshReader;
    private readonly bool _ownsReader;
    private readonly object _lock = new();

    // Committed bookkeeping (what the sink holds).
    private readonly HashSet<ulong> _meshes = new();
    private readonly Dictionary<ulong, ulong> _instanceMesh = new();
    private readonly Dictionary<ulong, int> _meshRefs = new();

    // Staging.
    private ulong _stagingRevision;
    private readonly List<StagedOp> _deltaOps = new();
    private readonly Dictionary<ulong, bool> _overlayMeshes = new();
    private readonly Dictionary<ulong, ulong?> _overlayInstances = new();
    private readonly Dictionary<ulong, int> _overlayRefDelta = new();
    private SnapshotStaging? _snapshot;
    private readonly HashSet<string> _batchMaps = new(StringComparer.Ordinal);
    private bool _disposed;

    private readonly struct StagedOp
    {
        public StagedOp(Message message, MeshData? mesh) { Message = message; Mesh = mesh; }
        public Message Message { get; }
        public MeshData? Mesh { get; }
    }

    private sealed class SnapshotStaging
    {
        public ulong Revision;
        public readonly Dictionary<ulong, MeshData> Meshes = new();
        public readonly Dictionary<ulong, InstanceUpsert> Instances = new();
        public readonly Dictionary<uint, MaterialUpsert> Materials = new();
        public readonly Dictionary<uint, LayerUpsert> Layers = new();
        public CameraMessage? Camera;
        public EnvironmentMessage? Environment;
        public uint MeshMsgs, InstanceMsgs, MaterialMsgs, LayerMsgs, CameraMsgs, EnvironmentMsgs;
    }

    /// <param name="sink">Where validated batches are applied.</param>
    /// <param name="send">Sends a message to the plugin (e.g. <see cref="PipeConnection.Send"/>).</param>
    /// <param name="meshReader">Optional reader; one is created (and owned) if null.</param>
    public SceneReceiver(ISceneSink sink, Action<Message> send, MeshMapReader? meshReader = null)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _ownsReader = meshReader is null;
        _meshReader = meshReader ?? new MeshMapReader();
    }

    public ReceiverState State { get; private set; } = ReceiverState.AwaitingSnapshot;
    public ulong? LastAppliedRevision { get; private set; }
    public int SnapshotRequestCount { get; private set; }

    /// <summary>After each commit: (revision, wasSnapshot).</summary>
    public event Action<ulong, bool>? Committed;
    /// <summary>When staged state is discarded and a snapshot requested: (reason, error code).</summary>
    public event Action<string, ErrorCode>? SnapshotRequested;
    /// <summary>When the plugin sends Error.</summary>
    public event Action<ErrorMessage>? ErrorReceived;

    /// <summary>Handles one message. Returns true if it was a scene/batch message.</summary>
    public bool HandleMessage(Message message)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            try
            {
                return HandleCore(message);
            }
            catch (Exception e)
            {
                // Sink or internal failure: the sink may hold uncommitted edits; the next snapshot clears them.
                Fail($"internal error handling {message.Type}: {e.Message}", ErrorCode.Internal);
                return true;
            }
        }
    }

    /// <summary>A frame failed to decode: discard staged state and request a snapshot.</summary>
    public void HandleDecodeFailure(MessageType type, Exception error)
    {
        lock (_lock)
        {
            if (_disposed) return;
            Fail($"decode failure on type {(ushort)type}: {error.Message}", ErrorCode.DecodeFailure);
        }
    }

    /// <summary>
    /// The caller failed to deliver a message (e.g. its dispatch code threw): staged state can no
    /// longer be trusted, so discard it and request a snapshot.
    /// </summary>
    public void HandleDispatchFailure(MessageType type, Exception error)
    {
        lock (_lock)
        {
            if (_disposed) return;
            Fail($"dispatch failure on {type}: {error.Message}", ErrorCode.Internal);
        }
    }

    private bool HandleCore(Message message)
    {
        switch (message)
        {
            case SnapshotBegin sb:
                if (State is ReceiverState.ReceivingDelta or ReceiverState.ReceivingSnapshot)
                {
                    Fail($"SnapshotBegin r{sb.Revision} inside an open batch", ErrorCode.Internal);
                    return true;
                }
                if (LastAppliedRevision is not null && sb.Revision <= LastAppliedRevision.Value)
                {
                    // Revisions only increase within a session: this would roll the scene back.
                    if (State != ReceiverState.Recovering)
                        Fail($"snapshot r{sb.Revision} is not newer than applied r{LastAppliedRevision.Value}", ErrorCode.Internal);
                    return true;
                }
                DiscardStaging();
                _snapshot = new SnapshotStaging { Revision = sb.Revision };
                State = ReceiverState.ReceivingSnapshot;
                return true;

            case SnapshotEnd se:
                if (State == ReceiverState.ReceivingSnapshot) EndSnapshot(se);
                else if (State == ReceiverState.Recovering) AckMaps();
                else Fail("SnapshotEnd without SnapshotBegin", ErrorCode.Internal);
                return true;

            case DeltaBegin db:
                if (State == ReceiverState.Recovering) return true;
                if (State is ReceiverState.ReceivingDelta or ReceiverState.ReceivingSnapshot)
                {
                    Fail($"DeltaBegin r{db.Revision} inside an open batch", ErrorCode.Internal);
                    return true;
                }
                if (LastAppliedRevision is null || db.Revision != LastAppliedRevision.Value + 1)
                {
                    Fail($"revision gap: expected r{(LastAppliedRevision is null ? "<snapshot>" : (LastAppliedRevision.Value + 1).ToString())}, got delta r{db.Revision}", ErrorCode.Internal);
                    return true;
                }
                DiscardStaging();
                _stagingRevision = db.Revision;
                State = ReceiverState.ReceivingDelta;
                return true;

            case DeltaEnd de:
                if (State == ReceiverState.Recovering) { AckMaps(); return true; }
                if (State != ReceiverState.ReceivingDelta || de.Revision != _stagingRevision)
                {
                    Fail($"unexpected DeltaEnd r{de.Revision}", ErrorCode.Internal);
                    return true;
                }
                EndDelta();
                return true;

            case MeshDefine or MeshRelease or InstanceUpsert or InstanceRemove or MaterialUpsert or MaterialRemove or LayerUpsert or LayerRemove or CameraMessage or EnvironmentMessage:
                if (message is MeshDefine md0) _batchMaps.Add(md0.MapName);
                switch (State)
                {
                    case ReceiverState.Recovering: return true;
                    case ReceiverState.ReceivingSnapshot: StageSnapshot(message); return true;
                    case ReceiverState.ReceivingDelta: StageDelta(message); return true;
                    default:
                        Fail($"{message.Type} outside a batch", ErrorCode.Internal);
                        return true;
                }

            case ErrorMessage err:
                try { ErrorReceived?.Invoke(err); } catch { /* observer errors must not affect sync */ }
                return false;

            default:
                return false;
        }
    }

    // ------------------------------------------------------------ snapshot

    private void StageSnapshot(Message message)
    {
        var s = _snapshot!;
        switch (message)
        {
            case MeshDefine md:
                s.MeshMsgs++;
                if (!TryReadMesh(md, out var mesh)) return;
                s.Meshes[md.MeshId] = mesh!;
                break;
            case InstanceUpsert iu: s.InstanceMsgs++; s.Instances[iu.InstanceId] = iu; break;
            case MaterialUpsert mu: s.MaterialMsgs++; s.Materials[mu.MaterialId] = mu; break;
            case LayerUpsert lu: s.LayerMsgs++; s.Layers[lu.LayerId] = lu; break;
            case CameraMessage cm: s.CameraMsgs++; s.Camera = cm; break;
            case EnvironmentMessage em: s.EnvironmentMsgs++; s.Environment = em; break;
            default:
                Fail($"{message.Type} is not allowed inside a snapshot", ErrorCode.Internal);
                break;
        }
    }

    private void EndSnapshot(SnapshotEnd se)
    {
        var s = _snapshot!;
        if (se.Revision != s.Revision)
        {
            Fail($"SnapshotEnd r{se.Revision} does not match SnapshotBegin r{s.Revision}", ErrorCode.Internal);
            return;
        }
        if (se.MeshCount != s.MeshMsgs || se.InstanceCount != s.InstanceMsgs || se.MaterialCount != s.MaterialMsgs ||
            se.LayerCount != s.LayerMsgs || se.CameraCount != s.CameraMsgs || se.EnvironmentCount != s.EnvironmentMsgs)
        {
            Fail($"snapshot r{s.Revision} counts do not match (got meshes={s.MeshMsgs} instances={s.InstanceMsgs} materials={s.MaterialMsgs} " +
                 $"layers={s.LayerMsgs} camera={s.CameraMsgs} env={s.EnvironmentMsgs}; expected {se})", ErrorCode.Internal);
            return;
        }
        foreach (var inst in s.Instances.Values)
        {
            if (!s.Meshes.ContainsKey(inst.MeshId))
            {
                Fail($"snapshot r{s.Revision}: instance {inst.InstanceId:x16} references undefined mesh {inst.MeshId:x16}", ErrorCode.MissingMesh);
                return;
            }
        }

        _sink.Clear();
        foreach (var kv in s.Meshes) _sink.SetMesh(kv.Key, kv.Value);
        foreach (var m in s.Materials.Values) _sink.SetMaterial(m);
        foreach (var l in s.Layers.Values) _sink.SetLayer(l);
        foreach (var i in s.Instances.Values) _sink.SetInstance(i);
        if (s.Camera is not null) _sink.SetCamera(s.Camera);
        if (s.Environment is not null) _sink.SetEnvironment(s.Environment);
        _sink.Commit(s.Revision);

        _meshes.Clear(); _instanceMesh.Clear(); _meshRefs.Clear();
        foreach (var id in s.Meshes.Keys) _meshes.Add(id);
        foreach (var i in s.Instances.Values) { _instanceMesh[i.InstanceId] = i.MeshId; AddRef(_meshRefs, i.MeshId, 1); }

        _snapshot = null;
        FinishCommit(s.Revision, snapshot: true);
    }

    // ------------------------------------------------------------ delta

    private bool OverlayHasMesh(ulong id) => _overlayMeshes.TryGetValue(id, out var present) ? present : _meshes.Contains(id);

    private ulong? OverlayInstanceMesh(ulong id)
    {
        if (_overlayInstances.TryGetValue(id, out var m)) return m;
        return _instanceMesh.TryGetValue(id, out var c) ? c : null;
    }

    private int OverlayRefs(ulong meshId) =>
        (_meshRefs.TryGetValue(meshId, out var c) ? c : 0) + (_overlayRefDelta.TryGetValue(meshId, out var d) ? d : 0);

    private void StageDelta(Message message)
    {
        switch (message)
        {
            case MeshDefine md:
                if (!TryReadMesh(md, out var mesh)) return;
                _overlayMeshes[md.MeshId] = true;
                _deltaOps.Add(new StagedOp(md, mesh));
                return;
            case MeshRelease mr:
                if (OverlayRefs(mr.MeshId) > 0)
                {
                    Fail($"MeshRelease {mr.MeshId:x16} while {OverlayRefs(mr.MeshId)} instance(s) still reference it", ErrorCode.Internal);
                    return;
                }
                _overlayMeshes[mr.MeshId] = false;
                break;
            case InstanceUpsert iu:
                if (!OverlayHasMesh(iu.MeshId))
                {
                    Fail($"instance {iu.InstanceId:x16} references missing mesh {iu.MeshId:x16}", ErrorCode.MissingMesh);
                    return;
                }
                var old = OverlayInstanceMesh(iu.InstanceId);
                if (old is not null) AddRef(_overlayRefDelta, old.Value, -1);
                AddRef(_overlayRefDelta, iu.MeshId, 1);
                _overlayInstances[iu.InstanceId] = iu.MeshId;
                break;
            case InstanceRemove ir:
                var prev = OverlayInstanceMesh(ir.InstanceId);
                if (prev is not null) AddRef(_overlayRefDelta, prev.Value, -1);
                _overlayInstances[ir.InstanceId] = null;
                break;
        }
        _deltaOps.Add(new StagedOp(message, null));
    }

    private void EndDelta()
    {
        foreach (var op in _deltaOps)
        {
            switch (op.Message)
            {
                case MeshDefine md: _sink.SetMesh(md.MeshId, op.Mesh!); break;
                case MeshRelease mr: _sink.RemoveMesh(mr.MeshId); break;
                case InstanceUpsert iu: _sink.SetInstance(iu); break;
                case InstanceRemove ir: _sink.RemoveInstance(ir.InstanceId); break;
                case MaterialUpsert mu: _sink.SetMaterial(mu); break;
                case MaterialRemove mr2: _sink.RemoveMaterial(mr2.MaterialId); break;
                case LayerUpsert lu: _sink.SetLayer(lu); break;
                case LayerRemove lr: _sink.RemoveLayer(lr.LayerId); break;
                case CameraMessage cm: _sink.SetCamera(cm); break;
                case EnvironmentMessage em: _sink.SetEnvironment(em); break;
            }
        }
        _sink.Commit(_stagingRevision);

        foreach (var kv in _overlayMeshes)
        {
            if (kv.Value) _meshes.Add(kv.Key); else _meshes.Remove(kv.Key);
        }
        foreach (var kv in _overlayInstances)
        {
            if (kv.Value is null) _instanceMesh.Remove(kv.Key); else _instanceMesh[kv.Key] = kv.Value.Value;
        }
        foreach (var kv in _overlayRefDelta) AddRef(_meshRefs, kv.Key, kv.Value);

        ulong rev = _stagingRevision;
        DiscardStaging(ackMaps: false);
        FinishCommit(rev, snapshot: false);
    }

    // ------------------------------------------------------------ helpers

    private bool TryReadMesh(MeshDefine md, out MeshData? mesh)
    {
        try
        {
            mesh = _meshReader.Read(md);
            return true;
        }
        catch (MeshMapException e)
        {
            mesh = null;
            Fail($"missing mesh {md.MeshId:x16}: {e.Message}", ErrorCode.MissingMesh);
            return false;
        }
    }

    private static void AddRef(Dictionary<ulong, int> refs, ulong meshId, int delta)
    {
        int v = (refs.TryGetValue(meshId, out var c) ? c : 0) + delta;
        if (v == 0) refs.Remove(meshId); else refs[meshId] = v;
    }

    private void FinishCommit(ulong revision, bool snapshot)
    {
        LastAppliedRevision = revision;
        State = ReceiverState.Synced;
        AckMaps();
        _send(new Applied { Revision = revision });
        try { Committed?.Invoke(revision, snapshot); } catch { /* observer errors must not affect sync */ }
    }

    private void DiscardStaging(bool ackMaps = true)
    {
        _snapshot = null;
        _deltaOps.Clear();
        _overlayMeshes.Clear();
        _overlayInstances.Clear();
        _overlayRefDelta.Clear();
        if (ackMaps) AckMaps();
    }

    /// <summary>Tells the plugin it may dispose every map referenced since the last ack.</summary>
    private void AckMaps()
    {
        if (_batchMaps.Count == 0) return;
        foreach (var name in _batchMaps)
        {
            _meshReader.Close(name);
            _send(new MeshesReceived { MapName = name });
        }
        _batchMaps.Clear();
    }

    private void Fail(string reason, ErrorCode code)
    {
        DiscardStaging();
        if (State == ReceiverState.Recovering) return; // already asked; wait for the snapshot
        State = ReceiverState.Recovering;
        SnapshotRequestCount++;
        _send(new RequestSnapshot { Reason = reason });
        try { SnapshotRequested?.Invoke(reason, code); } catch { /* observer errors must not affect sync */ }
    }

    /// <summary>
    /// Fences the receiver: waits for any in-progress message to finish (it holds the same lock),
    /// after which every call is ignored, so a closed session can never touch the sink again.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            DiscardStaging(ackMaps: false);
        }
        if (_ownsReader) _meshReader.Dispose();
    }
}
