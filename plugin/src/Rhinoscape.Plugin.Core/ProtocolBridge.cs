using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin.Core;

/// <summary>
/// Connects a <see cref="SceneStore"/> to the protocol's <see cref="SceneServer"/>:
/// every <see cref="Commit"/> (one per ChangeQueue flush) becomes one delta batch, and the
/// server's snapshot callback replays the store's committed state as a self-contained snapshot.
/// With no app connected the store still commits, so the next session's snapshot is current.
/// </summary>
public sealed class ProtocolBridge : IDisposable
{
    private readonly SceneStore _store;

    public ProtocolBridge(SceneStore store, string pipeName, SceneServerOptions options)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        Server = new SceneServer(pipeName, FillSnapshot, options);
        Server.SessionStarted += id =>
        {
            // The server drops the connection on a fault (the app reconnects into a fresh
            // session whose snapshot comes from the store's committed state); we only report it.
            var sender = Server.Sender;
            if (sender != null) sender.Faulted += (reason, e) => Faulted?.Invoke(id, reason, e);
        };
    }

    public SceneServer Server { get; }

    /// <summary>Optional second sink that sees every delta (logging). Called on the UI thread.</summary>
    public ISceneSink? Observer { get; set; }

    /// <summary>A session's sender faulted (the server drops that connection). Raised on a pool thread.</summary>
    public event Action<Guid, string, Exception?>? Faulted;

    public void Start() => Server.Start();

    /// <summary>
    /// Commits pending store changes as one delta (UI thread). Returns true if the store changed.
    /// Ordering contract with SceneSender's capture fence: the store applies the change to its
    /// committed state before the matching delta batch is committed, both under the store lock
    /// that the snapshot fill also takes. So a snapshot captured before the delta's commit either
    /// already contains it (the sender drops the delta) or the delta is sent after the snapshot.
    /// </summary>
    public bool Commit()
    {
        if (!_store.HasPendingChanges) return false;
        ISceneSink sink = new BatchSink(_store, Server);
        return _store.Commit(Observer == null ? sink : new TeeSink(sink, Observer));
    }

    public Task StopAsync(string reason) => Server.StopAsync(reason);

    public void Dispose() => Server.Dispose();

    // Thread-pool thread (SceneSender.SendSnapshotAsync).
    private void FillSnapshot(SceneBatch batch) => _store.WriteCommittedSnapshot(new BatchSink(_store, Server, batch));

    /// <summary>Writes store output into a protocol batch.</summary>
    private sealed class BatchSink : ISceneSink
    {
        private readonly SceneStore _store;
        private readonly SceneServer _server;
        private SceneBatch? _batch;
        private SceneSender? _sender;

        public BatchSink(SceneStore store, SceneServer server, SceneBatch? snapshotBatch = null)
        {
            _store = store;
            _server = server;
            _batch = snapshotBatch;
        }

        public void BeginBatch(BatchKind kind)
        {
            if (kind == BatchKind.Delta)
            {
                _sender = _server.Sender;
                _batch = _sender?.BeginDelta(); // null: no app; the store still commits
            }
        }

        public void DefineMesh(MeshRecord mesh) => _batch?.DefineMesh(mesh.MeshId, mesh.Data);
        public void ReleaseMesh(ulong meshId) { } // the sender releases meshes by reference counting

        public void UpsertInstance(InstanceRecord i)
        {
            if (_batch == null) return;
            // Defensive: if the app does not hold the mesh (e.g. a reconnect raced this delta),
            // provide the buffers again; the sender only sends them if needed.
            if (!_batch.IsSnapshot && _sender != null && !_sender.IsMeshAvailable(i.MeshId) &&
                _store.TryGetCommittedMesh(i.MeshId, out var mesh))
                _batch.DefineMesh(mesh.MeshId, mesh.Data);
            _batch.UpsertInstance(ProtocolMapping.ToMessage(i));
        }

        public void RemoveInstance(ulong instanceId) => _batch?.RemoveInstance(instanceId);
        public void RemoveLayer(uint layerId) => _batch?.RemoveLayer(layerId);
        public void UpsertMaterial(MaterialRecord m) => _batch?.UpsertMaterial(ProtocolMapping.ToMessage(m));
        public void UpsertLayer(LayerRecord l) => _batch?.UpsertLayer(ProtocolMapping.ToMessage(l));
        public void SetCamera(CameraRecord c) => _batch?.SetCamera(ProtocolMapping.ToMessage(c));
        public void SetEnvironment(EnvironmentRecord e) => _batch?.SetEnvironment(ProtocolMapping.ToMessage(e));

        public void EndBatch()
        {
            if (_batch != null && !_batch.IsSnapshot) _batch.Commit(); // snapshots are committed by the sender
            _batch = null;
        }
    }
}

/// <summary>Field-by-field copies from plugin records to protocol messages.</summary>
public static class ProtocolMapping
{
    public static Color3 ToColor(Rgb c) => new(c.R, c.G, c.B);
    public static Vector3d ToVector(Vec3 v) => new(v.X, v.Y, v.Z);

    public static InstanceUpsert ToMessage(InstanceRecord i) => new()
    {
        InstanceId = i.InstanceId,
        MeshId = i.MeshId,
        Transform = (double[])i.Transform.Clone(),
        MaterialId = i.MaterialId,
        LayerId = i.LayerId,
        ObjectIndex = i.ObjectIndex,
        Visible = i.Visible,
        CastShadows = i.CastShadows,
    };

    public static MaterialUpsert ToMessage(MaterialRecord m) => new()
    {
        MaterialId = m.MaterialId,
        Name = m.Name,
        BaseColor = ToColor(m.BaseColor),
        Metallic = m.Metallic,
        Roughness = m.Roughness,
        Specular = m.Specular,
        Transmission = m.Transmission,
        Ior = m.Ior,
        Alpha = m.Alpha,
        EmissionColor = ToColor(m.EmissionColor),
        EmissionStrength = m.EmissionStrength,
        ThinWalled = m.ThinWalled,
        BaseColorTexture = m.BaseColorTexture,
        SpecularTint = m.SpecularTint,
        Anisotropic = m.Anisotropic,
        AnisotropicRotation = m.AnisotropicRotation,
        Sheen = m.Sheen,
        SheenTint = m.SheenTint,
        Clearcoat = m.Clearcoat,
        ClearcoatRoughness = m.ClearcoatRoughness,
        Subsurface = m.Subsurface,
        SubsurfaceColor = ToColor(m.SubsurfaceColor),
        SubsurfaceRadius = m.SubsurfaceRadius,
        DisplacementScale = m.DisplacementScale,
        DisplacementMidlevel = m.DisplacementMidlevel,
        DisplacementMethod = m.DisplacementMethod,
        Textures = m.Textures.Select(ToMessage).ToList(),
    };

    public static MaterialTexture ToMessage(TextureRecord t) => new()
    {
        Slot = t.Slot,
        Path = t.Path,
        Amount = t.Amount,
        Flags = t.Flags,
        Projection = t.Projection,
        Transform = t.Transform?.ToArray(),
        BoxBlend = t.BoxBlend,
    };

    public static LayerUpsert ToMessage(LayerRecord l) => new()
    {
        LayerId = l.LayerId,
        FullPath = l.FullPath,
        Color = ToColor(l.Color),
        Visible = l.Visible,
    };

    public static CameraMessage ToMessage(CameraRecord c) => new()
    {
        Projection = (Projection)(uint)c.Projection,
        Eye = ToVector(c.Eye),
        Target = ToVector(c.Target),
        Up = ToVector(c.Up),
        FovYDeg = c.FovYDeg,
        OrthoHeight = c.OrthoHeight,
        LensShiftX = c.LensShiftX,
        LensShiftY = c.LensShiftY,
        NearClip = c.NearClip,
        FarClip = c.FarClip,
        ViewportName = c.ViewportName,
        NamedView = c.NamedView,
        FrustumAspect = c.FrustumAspect,
    };

    public static EnvironmentMessage ToMessage(EnvironmentRecord e) => new()
    {
        Kind = (Rhinoscape.Protocol.EnvironmentKind)(uint)e.Kind,
        SkyColor = ToColor(e.SkyColor),
        Strength = e.Strength,
        SunDirection = ToVector(e.SunDirection),
        SunStrength = e.SunStrength,
        SunAngleDeg = e.SunAngleDeg,
        HdriPath = e.HdriPath,
        HdriRotationDeg = e.HdriRotationDeg,
        GroundShadowCatcher = e.GroundShadowCatcher,
        GroundMode = e.GroundMode,
        GroundElevation = e.GroundElevation,
        Lights = e.Lights,
    };
}
