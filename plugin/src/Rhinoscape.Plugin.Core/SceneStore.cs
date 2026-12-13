namespace Rhinoscape.Plugin.Core;

/// <summary>One mesh instance as the ChangeQueue reports it, with Rhino types stripped.</summary>
public sealed record InstanceSource
{
    /// <summary>
    /// Rhino object GUID of the leaf object (for block content: the definition object).
    /// Identity only: it feeds the stable InstanceId.
    /// </summary>
    public Guid ObjectId { get; init; }
    /// <summary>
    /// ChangeQueue mesh GUID (MeshInstance.MeshId), the key of <see cref="SceneStore.SetMesh"/>.
    /// Not the object GUID: Rhino 8 hands out a new one when an object's mesh is replaced, and
    /// block content shares one across all instances. Guid.Empty means "same as ObjectId".
    /// </summary>
    public Guid MeshSourceId { get; init; }
    /// <summary>Block instance object ids from the top-level instance down; empty for top-level geometry.</summary>
    public IReadOnlyList<Guid> InstancePath { get; init; } = Array.Empty<Guid>();
    /// <summary>Sub-mesh index (ChangeQueue MeshInstance.MeshIndex; always 0 in Rhino 8).</summary>
    public int MeshIndex { get; init; }

    internal Guid EffectiveMeshSourceId => MeshSourceId == Guid.Empty ? ObjectId : MeshSourceId;
    /// <summary>Object-to-world transform in model units, row-major.</summary>
    public double[] Transform { get; init; } = Matrix.Identity();
    /// <summary>ChangeQueue material id (render-content CRC).</summary>
    public uint MaterialKey { get; init; }
    /// <summary>Layer of the object (for nested blocks: the leaf object's layer).</summary>
    public Guid LayerId { get; init; }
    public bool CastShadows { get; init; } = true;
}

/// <summary>Counters for RhinoscapeStatus.</summary>
public sealed record SceneStats(int Instances, int Meshes, long Triangles, long MeshBytes, int Materials, int Layers,
    int PendingInstances, long BatchesEmitted);

/// <summary>
/// Holds the translated scene. Inputs arrive keyed the way the ChangeQueue keys them
/// (uint instance ids, mesh GUID + index); <see cref="Commit"/> turns the
/// accumulated changes into one ordered delta in protocol terms (stable u64 instance ids,
/// content-hashed meshes, dense u32 material/layer ids), and <see cref="WriteSnapshot"/>
/// replays the committed state so a reconnecting app can rebuild it from scratch.
/// Threading: inputs and <see cref="Commit"/> come from Rhino's UI thread.
/// <see cref="WriteCommittedSnapshot"/> may run on any thread (the protocol builds snapshots on
/// the thread pool); it only reads committed state, under the same lock Commit applies it with.
/// </summary>
public sealed partial class SceneStore
{
    private readonly record struct MeshKey(Guid ObjectId, int Index);

    private readonly double _metresPerUnit;
    private readonly object _gate = new();

    // ---- sources (what Rhino currently says) ----
    private readonly Dictionary<MeshKey, MeshRecord> _meshByKey = new();
    private readonly Dictionary<MeshKey, Vec3> _meshOrigins = new();                // rebase offsets, model units
    private readonly Dictionary<Guid, HashSet<int>> _meshIndicesByObject = new();
    private readonly Dictionary<uint, InstanceSource> _sources = new();          // CQ instance id -> source
    private readonly Dictionary<uint, ulong> _cqToStable = new();
    private readonly Dictionary<ulong, List<uint>> _cqByStable = new();          // newest last
    private readonly Dictionary<MeshKey, HashSet<uint>> _cqByMeshKey = new();
    private readonly Dictionary<uint, MaterialSource> _materialSources = new();  // CQ material key -> source
    private readonly Dictionary<Guid, ResolvedLayer> _layerSources = new();
    private CameraRecord? _camera;
    private EnvironmentRecord? _environment;
    private SectionPlane? _section;                                              // model units

    // ---- section clipping caches ----
    private readonly Dictionary<ulong, MeshBounds> _meshBounds = new();          // source MeshId -> local bounds
    private readonly Dictionary<ulong, MeshRecord> _clippedMeshes = new();       // built during one commit

    // ---- dirty tracking ----
    private readonly HashSet<ulong> _dirtyInstances = new();
    private readonly HashSet<uint> _dirtyMaterials = new();
    private readonly HashSet<Guid> _dirtyLayers = new();
    private readonly HashSet<Guid> _purgedLayers = new();

    // ---- ids ----
    private readonly IdAllocator<uint> _materialIds = new();
    private readonly IdAllocator<Guid> _layerIds = new();
    private readonly IdAllocator<Guid> _objectIndices = new();

    // ---- committed (what the sink has been told) ----
    private readonly Dictionary<ulong, InstanceRecord> _instances = new();
    private readonly Dictionary<ulong, MeshRecord> _meshes = new();
    private readonly Dictionary<ulong, int> _meshRefs = new();
    private readonly Dictionary<uint, MaterialRecord> _materials = new();
    private readonly Dictionary<uint, LayerRecord> _layers = new();
    private CameraRecord? _committedCamera;
    private EnvironmentRecord? _committedEnvironment;
    private long _batches;

    private readonly SectionMesher? _mesher;

    public SceneStore(double metresPerUnit, SectionMesher? mesher = null)
    {
        _mesher = mesher;
        if (!(metresPerUnit > 0)) throw new ArgumentOutOfRangeException(nameof(metresPerUnit));
        _metresPerUnit = metresPerUnit;
    }

    public double MetresPerUnit => _metresPerUnit;

    // ======================================================================== inputs

    /// <summary>
    /// Sets (adds or replaces) the render mesh for one ChangeQueue mesh id. Null clears it.
    /// <paramref name="origin"/> is where the mesh's local origin sits in model space (see
    /// <see cref="MeshBuilder.FromRhinoFacesRebased"/>); it is folded into every instance transform.
    /// </summary>
    public void SetMesh(Guid objectId, int meshIndex, MeshRecord? mesh, Vec3 origin = default)
    {
        var key = new MeshKey(objectId, meshIndex);
        if (mesh == null)
        {
            _meshOrigins.Remove(key);
            if (!_meshByKey.Remove(key)) return;
            if (_meshIndicesByObject.TryGetValue(objectId, out var set)) { set.Remove(meshIndex); if (set.Count == 0) _meshIndicesByObject.Remove(objectId); }
        }
        else
        {
            if (_meshByKey.TryGetValue(key, out var old) && old.MeshId == mesh.MeshId &&
                _meshOrigins.TryGetValue(key, out var oldOrigin) && oldOrigin == origin) return;
            _meshByKey[key] = mesh;
            _meshOrigins[key] = origin;
            if (!_meshIndicesByObject.TryGetValue(objectId, out var set)) _meshIndicesByObject[objectId] = set = new HashSet<int>();
            set.Add(meshIndex);
        }
        if (_cqByMeshKey.TryGetValue(key, out var users))
            foreach (var cq in users) _dirtyInstances.Add(_cqToStable[cq]);
    }

    /// <summary>Removes every sub-mesh of a ChangeQueue mesh id (ChangeQueue mesh delete).</summary>
    public void RemoveMeshes(Guid objectId)
    {
        if (!_meshIndicesByObject.TryGetValue(objectId, out var set)) return;
        foreach (var i in set.ToArray()) SetMesh(objectId, i, null);
    }

    /// <summary>Adds or replaces a ChangeQueue mesh instance.</summary>
    public void UpsertInstance(uint cqInstanceId, InstanceSource source)
    {
        if (source.Transform is null || source.Transform.Length != 16) throw new ArgumentException("Transform must have 16 elements.", nameof(source));
        RemoveInstance(cqInstanceId);
        var stable = SceneIds.InstanceId(source.ObjectId, source.InstancePath, source.MeshIndex);
        _sources[cqInstanceId] = source;
        _cqToStable[cqInstanceId] = stable;
        if (!_cqByStable.TryGetValue(stable, out var list)) _cqByStable[stable] = list = new List<uint>(1);
        list.Add(cqInstanceId);
        var key = new MeshKey(source.EffectiveMeshSourceId, source.MeshIndex);
        if (!_cqByMeshKey.TryGetValue(key, out var users)) _cqByMeshKey[key] = users = new HashSet<uint>();
        users.Add(cqInstanceId);
        _dirtyInstances.Add(stable);
    }

    public void RemoveInstance(uint cqInstanceId)
    {
        if (!_sources.TryGetValue(cqInstanceId, out var src)) return;
        var stable = _cqToStable[cqInstanceId];
        _sources.Remove(cqInstanceId);
        _cqToStable.Remove(cqInstanceId);
        var list = _cqByStable[stable];
        list.Remove(cqInstanceId);
        if (list.Count == 0) _cqByStable.Remove(stable);
        var key = new MeshKey(src.EffectiveMeshSourceId, src.MeshIndex);
        if (_cqByMeshKey.TryGetValue(key, out var users)) { users.Remove(cqInstanceId); if (users.Count == 0) _cqByMeshKey.Remove(key); }
        _dirtyInstances.Add(stable);
    }

    /// <summary>Dynamic transform (ChangeQueue ApplyDynamicObjectTransforms), model units.</summary>
    public bool SetInstanceTransform(uint cqInstanceId, double[] transform)
    {
        if (!_sources.TryGetValue(cqInstanceId, out var src)) return false;
        _sources[cqInstanceId] = src with { Transform = transform };
        _dirtyInstances.Add(_cqToStable[cqInstanceId]);
        return true;
    }

    /// <summary>Material reassignment for one instance (ChangeQueue ApplyMaterialChanges).</summary>
    public bool SetInstanceMaterial(uint cqInstanceId, uint materialKey)
    {
        if (!_sources.TryGetValue(cqInstanceId, out var src)) return false;
        _sources[cqInstanceId] = src with { MaterialKey = materialKey };
        _dirtyInstances.Add(_cqToStable[cqInstanceId]);
        return true;
    }

    public bool HasMaterial(uint materialKey) => _materialSources.ContainsKey(materialKey);

    /// <summary>Reuse the queue's key after undo even when RenderHash differs from the queue CRC.</summary>
    public uint ResolveMaterialKey(uint renderHash, MaterialSource material)
    {
        if (_materialSources.TryGetValue(renderHash, out var current) && current == material)
            return renderHash;
        foreach (var existing in _materialSources)
            if (existing.Value == material) return existing.Key;
        // A pre-existing queue material with the same hash can still be in use.
        while (_materialSources.ContainsKey(renderHash)) renderHash = unchecked(renderHash + 1);
        SetMaterial(renderHash, material);
        return renderHash;
    }

    /// <summary>Rhino can change object materials without sending an instance delta.
    /// Resolve only affected top-level objects, keeping the queue authoritative for block leaves.</summary>
    public void RefreshObjectMaterials(IReadOnlyDictionary<Guid, uint> materials)
    {
        if (materials.Count == 0) return;
        var changes = new List<(uint Id, uint Key)>();
        foreach (var pair in _sources)
        {
            var src = pair.Value;
            if (src.InstancePath.Count == 0 && materials.TryGetValue(src.ObjectId, out var key) &&
                src.MaterialKey != key) changes.Add((pair.Key, key));
        }
        foreach (var change in changes) SetInstanceMaterial(change.Id, change.Key);
    }

    public void SetMaterial(uint materialKey, MaterialSource source)
    {
        if (_materialSources.TryGetValue(materialKey, out var old) && old == source) return;
        _materialSources[materialKey] = source;
        _dirtyMaterials.Add(materialKey);
    }

    /// <summary>Replaces the whole layer table.</summary>
    public void SetLayers(IEnumerable<LayerSource> layers)
    {
        var resolved = LayerResolver.Resolve(layers);
        var seen = new HashSet<Guid>();
        var visibilityChanged = new HashSet<Guid>();
        foreach (var l in resolved)
        {
            seen.Add(l.Id);
            if (_layerSources.TryGetValue(l.Id, out var old) && old == l) continue;
            if ((old?.EffectiveVisible ?? true) != l.EffectiveVisible) visibilityChanged.Add(l.Id);
            _layerSources[l.Id] = l;
            _dirtyLayers.Add(l.Id);
        }
        // Layers that vanished from the table (purged) are removed from the scene on the next commit.
        foreach (var id in _layerSources.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _layerSources.Remove(id);
            _dirtyLayers.Remove(id);
            _purgedLayers.Add(id);
        }
        _purgedLayers.ExceptWith(seen); // purged and back (undo)

        // Rhino 8 can send just a layer event, without removing the affected
        // instances from the ChangeQueue. Keep sources for a later show/undo.
        if (visibilityChanged.Count > 0)
            foreach (var pair in _sources)
                if (visibilityChanged.Contains(pair.Value.LayerId)) _dirtyInstances.Add(_cqToStable[pair.Key]);
    }

    public void SetCamera(CameraRecord camera) => _camera = camera;

    /// <summary>The active section plane (model space, model units), or null for none.</summary>
    public SectionPlane? Section => _section;

    /// <summary>
    /// Sets the single global section plane, in model space and model units (the store applies
    /// the metre scale afterwards, like for every transform). Null or an invalid plane clears it.
    /// Every instance is re-evaluated on the next commit: meshes wholly on the kept side stay
    /// shared, meshes wholly on the removed side drop their instance, cut meshes get a clipped
    /// per-instance mesh in the same local frame.
    /// </summary>
    public void SetSection(SectionPlane? plane)
    {
        if (plane is { IsValid: false }) plane = null;
        if (Equals(plane, _section)) return;
        _section = plane;
        foreach (var stable in _cqByStable.Keys) _dirtyInstances.Add(stable);
    }

    public void SetEnvironment(EnvironmentRecord environment) => _environment = environment;

    // The ChangeQueue reports sun independently of the document's other lights.
    public void SetSun(EnvironmentRecord sun) => _environment = _environment == null ? sun : sun with
    {
        Lights = _environment.Lights, GroundMode = _environment.GroundMode,
        GroundElevation = _environment.GroundElevation, GroundShadowCatcher = _environment.GroundShadowCatcher
    };

    public void SetLighting(Rhinoscape.Protocol.DocumentLight[] lights, uint mode, double z, bool shadowOnly)
    {
        var current = _environment ?? new EnvironmentRecord { SunStrength = 0 };
        if (mode == current.GroundMode && z == current.GroundElevation &&
            shadowOnly == current.GroundShadowCatcher && current.Lights.SequenceEqual(lights)) return;
        _environment = current with { Lights = lights, GroundMode = mode, GroundElevation = z, GroundShadowCatcher = shadowOnly };
    }

    public bool HasPendingChanges =>
        _dirtyInstances.Count > 0 || _dirtyMaterials.Count > 0 || _dirtyLayers.Count > 0 || _purgedLayers.Count > 0 ||
        !Equals(_camera, _committedCamera) || !Equals(_environment, _committedEnvironment);

    public SceneStats Stats
    {
        get
        {
            lock (_gate)
            {
            long tris = 0, bytes = 0;
            foreach (var m in _meshes.Values) { tris += m.TriangleCount; bytes += m.ByteLength; }
            int pending = _cqByStable.Values.Count(ids =>
            {
                var src = _sources[ids[ids.Count - 1]];
                return !_meshByKey.ContainsKey(new MeshKey(src.EffectiveMeshSourceId, src.MeshIndex));
            });
            return new SceneStats(_instances.Count, _meshes.Count, tris, bytes, _materials.Count, _layers.Count, pending, _batches);
            }
        }
    }

    // ======================================================================== output

    /// <summary>
    /// Applies pending changes to the committed state and reports them to <paramref name="sink"/>
    /// as one delta. Returns false (and calls nothing) when there was nothing to send.
    /// Pass a null sink to apply silently (used before a snapshot).
    /// </summary>
    public bool Commit(ISceneSink? sink)
    {
        if (!HasPendingChanges) return false;
        lock (_gate)
        {
            try { return CommitLocked(sink); }
            finally { TrimClipCaches(); }
        }
    }

    /// <summary>
    /// Clipped meshes are only needed until the commit has defined them (afterwards the committed
    /// map holds them); bounds are kept for meshes Rhino still holds.
    /// </summary>
    private void TrimClipCaches()
    {
        _clippedMeshes.Clear();
        if (_meshBounds.Count <= 2 * _meshByKey.Count + 64) return;
        var live = new HashSet<ulong>(_meshByKey.Values.Select(m => m.MeshId));
        foreach (var id in _meshBounds.Keys.Where(k => !live.Contains(k)).ToList()) _meshBounds.Remove(id);
    }

    private bool CommitLocked(ISceneSink? sink)
    {

        // 1. Desired instance records for every dirty stable id.
        var removals = new List<ulong>();
        var upserts = new List<InstanceRecord>();
        foreach (var stable in _dirtyInstances)
        {
            var desired = BuildInstance(stable);
            _instances.TryGetValue(stable, out var current);
            if (desired == null) { if (current != null) removals.Add(stable); }
            else if (!desired.Equals(current)) upserts.Add(desired);
        }
        _dirtyInstances.Clear();

        // 2. Mesh reference counts.
        var defines = new List<MeshRecord>();
        var releases = new List<ulong>();
        var touched = new HashSet<ulong>();
        foreach (var r in removals) { Unref(_instances[r].MeshId, touched); }
        foreach (var u in upserts)
        {
            if (_instances.TryGetValue(u.InstanceId, out var cur)) Unref(cur.MeshId, touched);
            Ref(u.MeshId, touched);
        }
        Dictionary<ulong, MeshRecord>? pool = null;
        foreach (var id in touched)
        {
            int refs = _meshRefs.TryGetValue(id, out var n) ? n : 0;
            bool known = _meshes.ContainsKey(id);
            if (refs > 0 && !known) defines.Add(FindMesh(id, ref pool));
            else if (refs <= 0 && known) releases.Add(id);
            else if (refs <= 0) _meshRefs.Remove(id);
        }

        // 3. Materials: dirty ones plus any referenced id that has never been sent.
        var materialOut = new List<MaterialRecord>();
        var materialOutIds = new HashSet<uint>();
        foreach (var key in _dirtyMaterials)
        {
            if (!_materialIds.TryGet(key, out var id)) continue; // not referenced yet
            var rec = MaterialTranslator.Translate(id, _materialSources[key]);
            if (!_materials.TryGetValue(id, out var cur) || cur != rec)
            {
                materialOut.Add(rec);
                materialOutIds.Add(rec.MaterialId);
            }
        }
        _dirtyMaterials.Clear();
        foreach (var u in upserts)
        {
            if (_materials.ContainsKey(u.MaterialId) || !materialOutIds.Add(u.MaterialId)) continue;
            materialOut.Add(MaterialTranslator.DefaultMaterial(u.MaterialId));
        }

        // 4. Layers: dirty ones plus any referenced id that has never been sent.
        var layerOut = new List<LayerRecord>();
        var layerOutIds = new HashSet<uint>();
        foreach (var gid in _dirtyLayers)
        {
            var rec = ToLayerRecord(gid);
            if (!_layers.TryGetValue(rec.LayerId, out var cur) || cur != rec)
            {
                layerOut.Add(rec);
                layerOutIds.Add(rec.LayerId);
            }
        }
        _dirtyLayers.Clear();
        foreach (var u in upserts)
        {
            if (_layers.ContainsKey(u.LayerId) || !layerOutIds.Add(u.LayerId)) continue;
            layerOut.Add(new LayerRecord { LayerId = u.LayerId, FullPath = "", Visible = true });
        }

        // Purged layers that were sent and that no instance will reference any more.
        var layerRemovals = new List<uint>();
        if (_purgedLayers.Count > 0)
        {
            var removalSet = removals.Count > 0 ? new HashSet<ulong>(removals) : null;
            var stillUsed = new HashSet<uint>();
            foreach (var inst in _instances.Values)
            {
                if (removalSet is null || !removalSet.Contains(inst.InstanceId))
                    stillUsed.Add(inst.LayerId);
            }
            foreach (var u in upserts) stillUsed.Add(u.LayerId);
            foreach (var gid in _purgedLayers.ToList())
            {
                if (!_layerIds.TryGet(gid, out var id) || !_layers.ContainsKey(id)) { _purgedLayers.Remove(gid); continue; }
                if (stillUsed.Contains(id)) continue; // keep until its last instance is gone
                layerRemovals.Add(id);
                _purgedLayers.Remove(gid);
            }
        }

        bool cameraChanged = _camera != null && !Equals(_camera, _committedCamera);
        bool envChanged = _environment != null && !Equals(_environment, _committedEnvironment);

        bool any = materialOut.Count + layerOut.Count + defines.Count + removals.Count + upserts.Count + releases.Count + layerRemovals.Count > 0 || cameraChanged || envChanged;
        if (!any) return false;

        // 5. Apply to committed state.
        foreach (var m in materialOut) _materials[m.MaterialId] = m;
        foreach (var l in layerOut) _layers[l.LayerId] = l;
        foreach (var d in defines) _meshes[d.MeshId] = d;
        foreach (var r in removals) _instances.Remove(r);
        foreach (var u in upserts) _instances[u.InstanceId] = u;
        foreach (var r in releases) { _meshes.Remove(r); _meshRefs.Remove(r); }
        foreach (var l in layerRemovals) _layers.Remove(l);
        if (cameraChanged) _committedCamera = _camera;
        if (envChanged) _committedEnvironment = _environment;

        // 6. Emit.
        if (sink != null)
        {
            sink.BeginBatch(BatchKind.Delta);
            foreach (var m in materialOut) sink.UpsertMaterial(m);
            foreach (var l in layerOut) sink.UpsertLayer(l);
            foreach (var d in defines) sink.DefineMesh(d);
            foreach (var r in removals) sink.RemoveInstance(r);
            foreach (var u in upserts) sink.UpsertInstance(u);
            foreach (var r in releases) sink.ReleaseMesh(r);
            foreach (var l in layerRemovals) sink.RemoveLayer(l);
            if (cameraChanged) sink.SetCamera(_committedCamera!);
            if (envChanged) sink.SetEnvironment(_committedEnvironment!);
            sink.EndBatch();
            _batches++;
        }
        return true;
    }

    /// <summary>Commits pending changes silently, then writes the whole committed scene as a snapshot.</summary>
    public void WriteSnapshot(ISceneSink sink)
    {
        Commit(null);
        WriteCommittedSnapshot(sink);
    }

    /// <summary>
    /// Writes the committed scene (what the last delta left the app with) as a snapshot.
    /// Thread-safe against <see cref="Commit"/>; pending, uncommitted changes are not included.
    /// </summary>
    public void WriteCommittedSnapshot(ISceneSink sink)
    {
        lock (_gate) WriteCommittedLocked(sink);
    }

    /// <summary>A committed mesh by id (for re-defining a mesh the transport no longer holds). Call from a sink during Commit or snapshot.</summary>
    public bool TryGetCommittedMesh(ulong meshId, out MeshRecord mesh)
    {
        lock (_gate) return _meshes.TryGetValue(meshId, out mesh!);
    }

    private void WriteCommittedLocked(ISceneSink sink)
    {
        sink.BeginBatch(BatchKind.Snapshot);
        foreach (var m in _materials.Values.OrderBy(m => m.MaterialId)) sink.UpsertMaterial(m);
        foreach (var l in _layers.Values.OrderBy(l => l.LayerId)) sink.UpsertLayer(l);
        foreach (var mesh in _meshes.Values) sink.DefineMesh(mesh);
        foreach (var i in _instances.Values) sink.UpsertInstance(i);
        if (_committedCamera != null) sink.SetCamera(_committedCamera);
        if (_committedEnvironment != null) sink.SetEnvironment(_committedEnvironment);
        sink.EndBatch();
        _batches++;
    }

    // ======================================================================== helpers

    private InstanceRecord? BuildInstance(ulong stable)
    {
        if (!_cqByStable.TryGetValue(stable, out var cqs) || cqs.Count == 0) return null;
        var src = _sources[cqs[cqs.Count - 1]];
        if (_layerSources.TryGetValue(src.LayerId, out var layer) && !layer.EffectiveVisible) return null;
        var key = new MeshKey(src.EffectiveMeshSourceId, src.MeshIndex);
        if (!_meshByKey.TryGetValue(key, out var mesh)) return null; // mesh not (yet) known
        var transform = _meshOrigins.TryGetValue(key, out var o) && o != default
            ? Matrix.Multiply(src.Transform, Matrix.Translation(o)) // world = T * (origin + local)
            : src.Transform;
        if (_section is { } section)
        {
            if (!_meshBounds.TryGetValue(mesh.MeshId, out var bounds)) _meshBounds[mesh.MeshId] = bounds = MeshBounds.Of(mesh);
            var clip = SectionClipper.Clip(mesh, transform, section, bounds, _mesher);
            if (clip.Kind == SectionClipKind.Drop) return null;
            if (clip.Kind == SectionClipKind.Clipped)
            {
                mesh = clip.Mesh!;
                _clippedMeshes[mesh.MeshId] = mesh;
            }
        }
        var root = src.InstancePath.Count > 0 ? src.InstancePath[0] : src.ObjectId;
        // A mesh or layer may have held this instance back when its material
        // first arrived. Translate the stored material on first use as well.
        if (!_materialIds.TryGet(src.MaterialKey, out _) && _materialSources.ContainsKey(src.MaterialKey))
            _dirtyMaterials.Add(src.MaterialKey);
        return new InstanceRecord
        {
            InstanceId = stable,
            MeshId = mesh.MeshId,
            Transform = Matrix.PreScale(transform, _metresPerUnit),
            MaterialId = _materialIds.GetOrAdd(src.MaterialKey),
            LayerId = _layerIds.GetOrAdd(src.LayerId),
            ObjectIndex = _objectIndices.GetOrAdd(root),
            Visible = true,
            CastShadows = src.CastShadows,
        };
    }

    private LayerRecord ToLayerRecord(Guid gid)
    {
        var l = _layerSources[gid];
        return new LayerRecord { LayerId = _layerIds.GetOrAdd(gid), FullPath = l.FullPath, Color = l.LinearColor, Visible = l.EffectiveVisible };
    }

    private void Ref(ulong meshId, HashSet<ulong> touched)
    {
        _meshRefs[meshId] = (_meshRefs.TryGetValue(meshId, out var n) ? n : 0) + 1;
        touched.Add(meshId);
    }

    private void Unref(ulong meshId, HashSet<ulong> touched)
    {
        _meshRefs[meshId] = (_meshRefs.TryGetValue(meshId, out var n) ? n : 0) - 1;
        touched.Add(meshId);
    }

    private MeshRecord FindMesh(ulong meshId, ref Dictionary<ulong, MeshRecord>? pool)
    {
        if (_clippedMeshes.TryGetValue(meshId, out var clipped)) return clipped;
        if (pool == null)
        {
            pool = new Dictionary<ulong, MeshRecord>();
            foreach (var m in _meshByKey.Values) pool[m.MeshId] = m;
        }
        return pool.TryGetValue(meshId, out var mesh)
            ? mesh
            : throw new InvalidOperationException($"Mesh {meshId:x16} is referenced but not stored.");
    }
}
