namespace Rhinoscape.Protocol;

public sealed class SceneSenderOptions
{
    /// <summary>Coalesce (hold back deltas) while more than this many revisions are unacknowledged (spec: 2).</summary>
    public int MaxUnacknowledged { get; set; } = 2;
    public Action<string>? Log { get; set; }
}

/// <summary>
/// Plugin side, one per session. The host describes changes through <see cref="SceneBatch"/>es
/// (<see cref="BeginDelta"/>, <see cref="BeginSnapshot"/>). The sender assigns revisions,
/// defines each mesh once per session (MeshDefine only for MeshIds the app does not hold),
/// releases meshes when no instance references them, coalesces deltas while more than
/// <see cref="SceneSenderOptions.MaxUnacknowledged"/> revisions are unacknowledged, and answers
/// RequestSnapshot by asking the host for a full scene through the fill callback.
/// Thread-safe. Snapshots are self-contained: they define every mesh they reference.
/// <para>
/// Capture fence: from <see cref="BeginSnapshot"/> until that batch is committed or disposed, no
/// delta is sent. On commit, coalesced edits committed <em>before</em> the capture began are dropped
/// (the host's scene already contains them) and edits committed <em>during</em> the capture are sent
/// after the snapshot. This requires the host to update the scene it snapshots before committing
/// the delta describing that update — the natural order. The fill callback holds no sender lock,
/// so it may marshal to the host's UI thread while that thread commits deltas.
/// </para>
/// <para>
/// Any failure to build or send a batch (oversized frame, map allocation, snapshot fill throwing)
/// faults the sender: nothing more is sent and <see cref="Faulted"/> is raised; the server then
/// drops the connection so the app reconnects into a fresh session.
/// </para>
/// </summary>
public sealed class SceneSender : IDisposable
{
    private readonly object _lock = new();
    private readonly Action<Message> _send;
    private readonly Action<Message, byte[]>? _sendEncoded;
    private readonly Action<SceneBatch> _fillSnapshot;
    private readonly SceneSenderOptions _options;
    private readonly MeshMapWriter _maps;

    // What the app holds (assuming it applies everything we sent).
    private HashSet<ulong> _definedMeshes = new();
    private Dictionary<ulong, ulong> _instanceMesh = new();
    private Dictionary<ulong, int> _meshRefs = new();
    private HashSet<uint> _sentMaterials = new();
    private HashSet<uint> _sentLayers = new();

    // Coalesced, not yet sent. Each entry remembers the commit sequence that last wrote it.
    private readonly Dictionary<ulong, Pending<InstanceUpsert>> _pendingInstances = new();   // Value null = remove
    private readonly Dictionary<uint, Pending<MaterialUpsert>> _pendingMaterials = new();    // Value null = remove
    private readonly Dictionary<uint, Pending<LayerUpsert>> _pendingLayers = new();          // Value null = remove
    private readonly Dictionary<ulong, MeshData> _pendingMeshData = new();
    private Pending<CameraMessage>? _pendingCamera;
    private Pending<EnvironmentMessage>? _pendingEnvironment;

    private long _commitSeq;      // incremented per committed delta batch
    private int _activeCaptures;  // snapshot batches begun but not yet committed/disposed
    private ulong _revision;
    private ulong _lastAcked;
    private bool _snapshotRunning;
    private bool _disposed;
    private bool _faulted;

    private sealed class Pending<T> where T : class
    {
        public Pending(T? value, long seq) { Value = value; Seq = seq; }
        public T? Value { get; }
        public long Seq { get; }
    }

    /// <param name="sessionId">The session minted for this connection (also names the mesh maps).</param>
    /// <param name="send">Queues a message on the connection, in order.</param>
    /// <param name="fillSnapshot">Called (on a thread-pool thread) to write the full current scene into a snapshot batch. Do not call Commit in it.</param>
    public SceneSender(Guid sessionId, Action<Message> send, Action<SceneBatch> fillSnapshot, SceneSenderOptions? options = null)
        : this(sessionId, send, sendEncoded: null, fillSnapshot, options) { }

    internal SceneSender(Guid sessionId, Action<Message> send, Action<Message, byte[]>? sendEncoded,
        Action<SceneBatch> fillSnapshot, SceneSenderOptions? options = null)
    {
        SessionId = sessionId;
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _sendEncoded = sendEncoded;
        _fillSnapshot = fillSnapshot ?? throw new ArgumentNullException(nameof(fillSnapshot));
        _options = options ?? new SceneSenderOptions();
        _maps = new MeshMapWriter(sessionId);
    }

    public Guid SessionId { get; }
    /// <summary>Revision of the last batch sent.</summary>
    public ulong Revision { get { lock (_lock) return _revision; } }
    /// <summary>Highest revision the app acknowledged with Applied.</summary>
    public ulong LastAcknowledged { get { lock (_lock) return _lastAcked; } }
    public int UnacknowledgedCount { get { lock (_lock) return (int)(_revision - _lastAcked); } }
    public bool HasPendingChanges { get { lock (_lock) return HasPendingLocked; } }
    public int LiveMeshMapCount => _maps.LiveMapCount;
    public int SnapshotsSent { get; private set; }
    public int DeltasSent { get; private set; }
    /// <summary>True once a batch could not be built or sent; the session must be dropped.</summary>
    public bool IsFaulted { get { lock (_lock) return _faulted; } }

    /// <summary>Raised when the app asks for a snapshot (before the host is asked to fill it).</summary>
    public event Action<string>? SnapshotRequested;
    /// <summary>Raised once when the sender faults (reason, exception). The owner must drop the connection.</summary>
    public event Action<string, Exception?>? Faulted;

    /// <summary>True if the app holds this mesh, or it is queued for definition: the host may skip building its buffers.</summary>
    public bool IsMeshAvailable(ulong meshId)
    {
        lock (_lock) return _definedMeshes.Contains(meshId) || _pendingMeshData.ContainsKey(meshId);
    }

    public SceneBatch BeginDelta() => new(this, snapshot: false, captureSeq: 0);

    /// <summary>
    /// Starts a snapshot capture. Deltas are held until this batch is committed or disposed —
    /// always do one of the two.
    /// </summary>
    public SceneBatch BeginSnapshot()
    {
        lock (_lock)
        {
            _activeCaptures++;
            return new SceneBatch(this, snapshot: true, captureSeq: _commitSeq);
        }
    }

    /// <summary>
    /// Asks the host for a full scene (fill callback, on the thread pool) and sends it as a snapshot.
    /// If one is already being built, this call is satisfied by it. A throwing fill callback faults the sender.
    /// </summary>
    public Task SendSnapshotAsync(string reason)
    {
        lock (_lock)
        {
            if (_disposed || _faulted || _snapshotRunning) return Task.CompletedTask;
            _snapshotRunning = true;
        }
        Log($"building snapshot ({reason})");
        return Task.Run(() =>
        {
            SceneBatch? batch = null;
            try
            {
                batch = BeginSnapshot();
                _fillSnapshot(batch);
                batch.Commit();
            }
            catch (Exception e)
            {
                batch?.Dispose();
                Fault("snapshot build failed", e);
            }
            finally
            {
                lock (_lock) _snapshotRunning = false;
            }
        });
    }

    /// <summary>Handles app → plugin scene messages (Applied, MeshesReceived, RequestSnapshot). Returns true if handled.</summary>
    public bool HandleMessage(Message message)
    {
        switch (message)
        {
            case Applied a:
                lock (_lock)
                {
                    if (a.Revision <= _revision && a.Revision > _lastAcked) _lastAcked = a.Revision;
                    TryFlushLocked();
                }
                return true;
            case MeshesReceived mr:
                _maps.Release(mr.MapName);
                return true;
            case RequestSnapshot rs:
                Log($"app requested snapshot: {rs.Reason}");
                SnapshotRequested?.Invoke(rs.Reason);
                _ = SendSnapshotAsync(rs.Reason);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Diagnostics (simulator, tests): consumes one revision number without sending it, so the
    /// app sees a gap on the next delta and must recover via RequestSnapshot.
    /// </summary>
    public void InjectRevisionGap()
    {
        lock (_lock) _revision++;
    }

    /// <summary>Sends coalesced changes now if flow control allows.</summary>
    public void Flush()
    {
        lock (_lock) TryFlushLocked();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            ClearPendingLocked();
        }
        _maps.Dispose();
    }

    private void Log(string s) => _options.Log?.Invoke(s);

    private bool Dead => _disposed || _faulted;

    private bool HasPendingLocked =>
        _pendingInstances.Count > 0 || _pendingMaterials.Count > 0 || _pendingLayers.Count > 0 || _pendingCamera is not null || _pendingEnvironment is not null;

    private void ClearPendingLocked()
    {
        _pendingInstances.Clear(); _pendingMaterials.Clear(); _pendingLayers.Clear(); _pendingMeshData.Clear();
        _pendingCamera = null; _pendingEnvironment = null;
    }

    private void Fault(string reason, Exception? e)
    {
        lock (_lock)
        {
            if (_faulted || _disposed) return;
            _faulted = true;
            ClearPendingLocked();
        }
        Log($"sender faulted: {reason}: {e}");
        try { Faulted?.Invoke(reason, e); } catch (Exception he) { Log($"Faulted handler threw: {he}"); }
    }

    /// <summary>Validates (encodes) every message once, then sends them in order. Returns false (and faults) on failure.</summary>
    private bool SendBatchLocked(List<Message> batch, string what)
    {
        var encoded = _sendEncoded is not null ? new byte[batch.Count][] : null;
        try
        {
            for (int i = 0; i < batch.Count; i++)
            {
                var frame = MessageCodec.EncodeFrame(batch[i]); // throws before anything is queued
                if (encoded is not null) encoded[i] = frame;
            }
        }
        catch (Exception e)
        {
            ScheduleFault($"{what} could not be encoded", e);
            return false;
        }
        try
        {
            if (encoded is not null)
            {
                for (int i = 0; i < batch.Count; i++) _sendEncoded!(batch[i], encoded[i]);
            }
            else
            {
                foreach (var m in batch) _send(m);
            }
        }
        catch (Exception e)
        {
            ScheduleFault($"{what} could not be sent", e);
            return false;
        }
        return true;
    }

    /// <summary>Marks faulted under the lock; raises the event outside it.</summary>
    private void ScheduleFault(string reason, Exception? e)
    {
        if (_faulted) return;
        _faulted = true;
        ClearPendingLocked();
        Task.Run(() =>
        {
            Log($"sender faulted: {reason}: {e}");
            try { Faulted?.Invoke(reason, e); } catch (Exception he) { Log($"Faulted handler threw: {he}"); }
        });
    }

    // ------------------------------------------------------------ commit (called by SceneBatch)

    internal void EndCapture(SceneBatch b)
    {
        lock (_lock)
        {
            _activeCaptures--;
            TryFlushLocked();
        }
    }

    internal void CommitDelta(SceneBatch b)
    {
        lock (_lock)
        {
            if (Dead) return;
            foreach (var u in b.Instances.Values)
            {
                if (u is null) continue;
                if (!b.Meshes.ContainsKey(u.MeshId) && !_definedMeshes.Contains(u.MeshId) && !_pendingMeshData.ContainsKey(u.MeshId))
                    throw new InvalidOperationException($"Instance {u.InstanceId:x16} references mesh {u.MeshId:x16}, which was never defined in this session. Call DefineMesh.");
            }
            long seq = ++_commitSeq;
            foreach (var kv in b.Meshes)
                if (!_definedMeshes.Contains(kv.Key)) _pendingMeshData[kv.Key] = kv.Value;
            foreach (var kv in b.Instances) _pendingInstances[kv.Key] = new(kv.Value, seq);
            foreach (var kv in b.Materials) _pendingMaterials[kv.Key] = new(kv.Value, seq);
            foreach (var kv in b.Layers) _pendingLayers[kv.Key] = new(kv.Value, seq);
            if (b.Camera is not null) _pendingCamera = new(b.Camera, seq);
            if (b.Environment is not null) _pendingEnvironment = new(b.Environment, seq);
            TryFlushLocked();
        }
    }

    internal void CommitSnapshot(SceneBatch b)
    {
        lock (_lock)
        {
            _activeCaptures--;
            if (Dead) return;
            foreach (var u in b.Instances.Values)
                if (u is not null && !b.Meshes.ContainsKey(u.MeshId))
                    throw new InvalidOperationException($"Snapshot instance {u.InstanceId:x16} references mesh {u.MeshId:x16}, which the snapshot does not define.");

            var referenced = new HashSet<ulong>();
            foreach (var u in b.Instances.Values) if (u is not null) referenced.Add(u.MeshId);
            var meshes = b.Meshes.Where(kv => referenced.Contains(kv.Key)).ToList();
            IReadOnlyList<MeshDefine> defines;
            try { defines = _maps.WriteMeshes(meshes); }
            catch (Exception e) { ScheduleFault("snapshot mesh maps could not be written", e); return; }

            ulong rev = ++_revision;
            var batch = new List<Message>(defines.Count + b.Instances.Count + 16) { new SnapshotBegin { Revision = rev } };
            batch.AddRange(defines);
            foreach (var m in b.Materials.Values) batch.Add(m!);
            foreach (var l in b.Layers.Values) batch.Add(l!);
            uint instances = 0;
            foreach (var u in b.Instances.Values) { if (u is null) continue; batch.Add(u); instances++; }
            if (b.Camera is not null) batch.Add(b.Camera);
            if (b.Environment is not null) batch.Add(b.Environment);
            batch.Add(new SnapshotEnd
            {
                Revision = rev,
                MeshCount = (uint)defines.Count,
                InstanceCount = instances,
                MaterialCount = (uint)b.Materials.Count,
                LayerCount = (uint)b.Layers.Count,
                CameraCount = b.Camera is null ? 0u : 1u,
                EnvironmentCount = b.Environment is null ? 0u : 1u,
            });
            if (!SendBatchLocked(batch, $"snapshot r{rev}")) return;

            _lastAcked = rev - 1; // older unacknowledged batches are superseded
            _snapshotRunning = false;
            _definedMeshes.Clear(); _instanceMesh.Clear(); _meshRefs.Clear(); _sentMaterials.Clear(); _sentLayers.Clear();
            foreach (var d in defines) _definedMeshes.Add(d.MeshId);
            foreach (var m in b.Materials.Values) _sentMaterials.Add(m!.MaterialId);
            foreach (var l in b.Layers.Values) _sentLayers.Add(l!.LayerId);
            foreach (var u in b.Instances.Values)
            {
                if (u is null) continue;
                _instanceMesh[u.InstanceId] = u.MeshId;
                AddRef(u.MeshId, 1);
            }
            SnapshotsSent++;
            Log($"sent snapshot r{rev}: {defines.Count} meshes, {instances} instances");

            // Edits committed before this capture began are contained in it: drop them, so an older
            // coalesced value cannot overwrite the newer captured one. Edits committed during the
            // capture are sent on top.
            DropPendingUpTo(b.CaptureSeq);
            TryFlushLocked();
        }
    }

    private void DropPendingUpTo(long seq)
    {
        foreach (var k in _pendingInstances.Where(kv => kv.Value.Seq <= seq).Select(kv => kv.Key).ToList()) _pendingInstances.Remove(k);
        foreach (var k in _pendingMaterials.Where(kv => kv.Value.Seq <= seq).Select(kv => kv.Key).ToList()) _pendingMaterials.Remove(k);
        foreach (var k in _pendingLayers.Where(kv => kv.Value.Seq <= seq).Select(kv => kv.Key).ToList()) _pendingLayers.Remove(k);
        if (_pendingCamera is not null && _pendingCamera.Seq <= seq) _pendingCamera = null;
        if (_pendingEnvironment is not null && _pendingEnvironment.Seq <= seq) _pendingEnvironment = null;
        if (!HasPendingLocked) _pendingMeshData.Clear();
    }

    // ------------------------------------------------------------ flush

    private void TryFlushLocked()
    {
        if (Dead || !HasPendingLocked) return;
        if (_activeCaptures > 0) return; // capture fence: hold deltas until the snapshot is queued
        if (_revision - _lastAcked > (ulong)_options.MaxUnacknowledged) return; // coalesce until acks arrive

        bool missingData = false;

        // Meshes that instance upserts need and the app does not hold.
        var toDefine = new List<KeyValuePair<ulong, MeshData>>();
        var seen = new HashSet<ulong>();
        foreach (var kv in _pendingInstances.ToList())
        {
            var u = kv.Value.Value;
            if (u is null || _definedMeshes.Contains(u.MeshId) || !seen.Add(u.MeshId)) continue;
            if (_pendingMeshData.TryGetValue(u.MeshId, out var data)) toDefine.Add(new KeyValuePair<ulong, MeshData>(u.MeshId, data));
            else
            {
                // Should not happen (validated at commit); heal with a snapshot instead of sending a dangling reference.
                Log($"no buffers for mesh {u.MeshId:x16}; dropping instance {u.InstanceId:x16} and scheduling a snapshot");
                _pendingInstances.Remove(kv.Key);
                missingData = true;
            }
        }
        var stillUsed = new HashSet<ulong>(_pendingInstances.Values.Where(p => p.Value is not null).Select(p => p.Value!.MeshId));
        toDefine.RemoveAll(kv => !stillUsed.Contains(kv.Key));
        IReadOnlyList<MeshDefine> defines;
        try { defines = _maps.WriteMeshes(toDefine); }
        catch (Exception e) { ScheduleFault("delta mesh maps could not be written", e); return; }

        ulong rev = _revision + 1;

        // Fast path: camera / environment-only deltas do not touch meshes, instances,
        // materials or layers — avoid cloning thousands of bookkeeping entries per tick.
        if (defines.Count == 0 && _pendingInstances.Count == 0 && _pendingMaterials.Count == 0 && _pendingLayers.Count == 0)
        {
            var smallBatch = new List<Message>(4) { new DeltaBegin { Revision = rev } };
            if (_pendingCamera?.Value is not null) smallBatch.Add(_pendingCamera.Value);
            if (_pendingEnvironment?.Value is not null) smallBatch.Add(_pendingEnvironment.Value);
            smallBatch.Add(new DeltaEnd { Revision = rev });
            if (!SendBatchLocked(smallBatch, $"delta r{rev}")) return;
            _revision = rev;
            DeltasSent++;
            ClearPendingLocked();
            if (missingData) _ = SendSnapshotAsync("sender missing mesh buffers");
            return;
        }

        // Build the whole batch against copies of the bookkeeping; commit them only once it is sent.
        var definedMeshes = new HashSet<ulong>(_definedMeshes);
        var instanceMesh = new Dictionary<ulong, ulong>(_instanceMesh);
        var meshRefs = new Dictionary<ulong, int>(_meshRefs);
        var sentMaterials = new HashSet<uint>(_sentMaterials);
        var sentLayers = new HashSet<uint>(_sentLayers);

        var batch = new List<Message>(defines.Count + _pendingInstances.Count + _pendingMaterials.Count + _pendingLayers.Count + 4)
        {
            new DeltaBegin { Revision = rev }
        };
        foreach (var d in defines) { batch.Add(d); definedMeshes.Add(d.MeshId); }
        // Upserts before instances (instances may reference them); removes after.
        foreach (var kv in _pendingMaterials)
            if (kv.Value.Value is not null) { batch.Add(kv.Value.Value); sentMaterials.Add(kv.Key); }
        foreach (var kv in _pendingLayers)
            if (kv.Value.Value is not null) { batch.Add(kv.Value.Value); sentLayers.Add(kv.Key); }

        var releaseCandidates = new HashSet<ulong>();
        foreach (var kv in _pendingInstances)
        {
            var u = kv.Value.Value;
            bool existed = instanceMesh.TryGetValue(kv.Key, out var oldMesh);
            if (u is null)
            {
                if (!existed) continue; // the app never had it
                batch.Add(new InstanceRemove { InstanceId = kv.Key });
                instanceMesh.Remove(kv.Key);
                AddRef(meshRefs, oldMesh, -1);
                releaseCandidates.Add(oldMesh);
            }
            else
            {
                batch.Add(u);
                if (existed) { AddRef(meshRefs, oldMesh, -1); releaseCandidates.Add(oldMesh); }
                instanceMesh[kv.Key] = u.MeshId;
                AddRef(meshRefs, u.MeshId, 1);
            }
        }
        foreach (var id in releaseCandidates)
            if (!meshRefs.ContainsKey(id) && definedMeshes.Remove(id)) batch.Add(new MeshRelease { MeshId = id });
        foreach (var kv in _pendingMaterials)
            if (kv.Value.Value is null && sentMaterials.Remove(kv.Key)) batch.Add(new MaterialRemove { MaterialId = kv.Key });
        foreach (var kv in _pendingLayers)
            if (kv.Value.Value is null && sentLayers.Remove(kv.Key)) batch.Add(new LayerRemove { LayerId = kv.Key });
        if (_pendingCamera?.Value is not null) batch.Add(_pendingCamera.Value);
        if (_pendingEnvironment?.Value is not null) batch.Add(_pendingEnvironment.Value);
        batch.Add(new DeltaEnd { Revision = rev });

        if (!SendBatchLocked(batch, $"delta r{rev}")) return;

        _revision = rev;
        _definedMeshes = definedMeshes;
        _instanceMesh = instanceMesh;
        _meshRefs = meshRefs;
        _sentMaterials = sentMaterials;
        _sentLayers = sentLayers;
        DeltasSent++;
        ClearPendingLocked();

        if (missingData) _ = SendSnapshotAsync("sender missing mesh buffers");
    }

    private void AddRef(ulong meshId, int delta) => AddRef(_meshRefs, meshId, delta);

    private static void AddRef(Dictionary<ulong, int> refs, ulong meshId, int delta)
    {
        int v = (refs.TryGetValue(meshId, out var c) ? c : 0) + delta;
        if (v <= 0) refs.Remove(meshId); else refs[meshId] = v;
    }
}

/// <summary>
/// A set of scene changes, sent as one revision on <see cref="Commit"/>. Disposing without
/// committing abandons it. Delta batches coalesce per key (last write wins). Snapshot batches
/// must describe the whole scene and cannot contain removes; while one is open, deltas are held.
/// Not thread-safe; build one batch per thread.
/// </summary>
public sealed class SceneBatch : IDisposable
{
    private readonly SceneSender _owner;
    private bool _done;

    internal SceneBatch(SceneSender owner, bool snapshot, long captureSeq)
    {
        _owner = owner; IsSnapshot = snapshot; CaptureSeq = captureSeq;
    }

    public bool IsSnapshot { get; }
    internal long CaptureSeq { get; }
    internal Dictionary<ulong, MeshData> Meshes { get; } = new();
    internal Dictionary<ulong, InstanceUpsert?> Instances { get; } = new();
    internal Dictionary<uint, MaterialUpsert?> Materials { get; } = new();
    internal Dictionary<uint, LayerUpsert?> Layers { get; } = new();
    internal CameraMessage? Camera { get; private set; }
    internal EnvironmentMessage? Environment { get; private set; }

    /// <summary>Provides mesh buffers, computing the MeshId by content hash. Returns the MeshId.</summary>
    public ulong DefineMesh(MeshData mesh)
    {
        ulong id = MeshHasher.Compute(mesh);
        DefineMesh(id, mesh);
        return id;
    }

    /// <summary>
    /// Provides mesh buffers for a MeshId (normally <see cref="MeshHasher.Compute"/>). Cheap if the
    /// app already holds the mesh: it is only sent when needed. The array contents must not change afterwards.
    /// </summary>
    public void DefineMesh(ulong meshId, MeshData mesh)
    {
        Check();
        Meshes[meshId] = mesh ?? throw new ArgumentNullException(nameof(mesh));
    }

    public void UpsertInstance(InstanceUpsert instance) { Check(); Instances[instance.InstanceId] = instance.Clone(); }

    public void RemoveInstance(ulong instanceId)
    {
        Check();
        if (IsSnapshot) throw new InvalidOperationException("A snapshot cannot contain removes.");
        Instances[instanceId] = null;
    }

    public void UpsertMaterial(MaterialUpsert material) { Check(); Materials[material.MaterialId] = material; }
    public void UpsertLayer(LayerUpsert layer) { Check(); Layers[layer.LayerId] = layer; }

    /// <summary>Removes a material (delta only). Instances should no longer reference it.</summary>
    public void RemoveMaterial(uint materialId)
    {
        Check();
        if (IsSnapshot) throw new InvalidOperationException("A snapshot cannot contain removes.");
        Materials[materialId] = null;
    }

    /// <summary>Removes a layer (delta only).</summary>
    public void RemoveLayer(uint layerId)
    {
        Check();
        if (IsSnapshot) throw new InvalidOperationException("A snapshot cannot contain removes.");
        Layers[layerId] = null;
    }
    public void SetCamera(CameraMessage camera) { Check(); Camera = camera; }
    public void SetEnvironment(EnvironmentMessage environment) { Check(); Environment = environment; }

    /// <summary>Hands the batch to the sender (sent now, or coalesced if the app is behind).</summary>
    public void Commit()
    {
        Check();
        _done = true;
        if (IsSnapshot) _owner.CommitSnapshot(this); else _owner.CommitDelta(this);
    }

    /// <summary>Abandons the batch if not committed (for a snapshot, also releases the capture fence).</summary>
    public void Dispose()
    {
        if (_done) return;
        _done = true;
        if (IsSnapshot) _owner.EndCapture(this);
    }

    private void Check()
    {
        if (_done) throw new InvalidOperationException("Batch already committed or disposed.");
    }
}
