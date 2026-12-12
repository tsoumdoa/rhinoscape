using System.Diagnostics;
using Rhinoscape.App.Scene;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Sync;

/// <summary>
/// The protocol's <see cref="P.ISceneSink"/> over the app's scene layer.
/// The protocol's SceneReceiver calls this on the pipe's receive thread with one
/// complete, validated batch per Commit. Edits are buffered and replayed onto the
/// target in one go under <see cref="SceneLock"/> at Commit, so the UI thread
/// (preset/time-of-day commits) can never interleave with a half-applied batch.
/// If applying or rs_scene_commit fails, the exception propagates to the receiver,
/// which discards its state and sends RequestSnapshot; until that snapshot lands
/// <see cref="NeedsSnapshot"/> is set and the UI holds back its own commits.
///
/// - Environment: follow the document sun on request. Otherwise use the local lighting.
/// - Camera lock: Rhino cameras are recorded but not applied; geometry still is.
/// - Layer visibility: never used to hide instances (layers go to the core as visible).
/// - Snapshot Clear resets the core's camera and environment. The app environment is
///   re-applied; the previous camera only when locked. An unlocked snapshot without a
///   camera falls back to the core default and drops Rhino's viewport metadata, as a fresh load would.
/// </summary>
public sealed class ProtocolSceneSink : P.ISceneSink
{
    private readonly ISceneSink _target;
    private readonly List<Action> _ops = new();
    private bool _batchHasClear;
    private CameraData? _batchCamera;
    private P.EnvironmentMessage? _batchEnvironment;
    private volatile bool _cameraLocked;
    private volatile bool _needsSnapshot;

    public ProtocolSceneSink(ISceneSink target, object? sceneLock = null)
    {
        _target = target;
        SceneLock = sceneLock ?? new object();
    }

    /// <summary>Held while a batch is replayed and committed. Share it with every other committer.</summary>
    public object SceneLock { get; }

    /// <summary>The app-owned environment, re-applied after every snapshot Clear.</summary>
    public Func<EnvironmentData>? EnvironmentProvider { get; set; }
    public bool FollowRhinoSun { get; set; }
    public EnvironmentData? AppliedEnvironment { get; private set; }

    public bool CameraLocked { get => _cameraLocked; set => _cameraLocked = value; }

    /// <summary>A commit failed; a snapshot has been requested and has not arrived yet.</summary>
    public bool NeedsSnapshot => _needsSnapshot;

    /// <summary>Last camera actually sent to the core (Rhino's or a locked one).</summary>
    public CameraData? AppliedCamera { get; private set; }

    /// <summary>Latest camera Rhino sent, applied or not.</summary>
    public CameraData? LatestRemoteCamera { get; private set; }

    /// <summary>Rhino viewport aspect (width / height) if the protocol provides it.</summary>
    public double? FrustumAspect { get; private set; }

    public P.EnvironmentMessage? RemoteEnvironment { get; private set; }

    public long MeshesSet, MeshesRemoved, InstancesSet, InstancesRemoved, MaterialsSet, LayersSet, CamerasApplied, Commits, FailedCommits;

    /// <summary>Raised (receive thread, under the scene lock) just before rs_scene_commit: (revision, Stopwatch timestamp, isSnapshot).</summary>
    public event Action<ulong, long, bool>? Committing;

    /// <summary>Raised after a successful commit: (revision, wasSnapshot).</summary>
    public event Action<ulong, bool>? Committed;

    /// <summary>Raised when Rhino's viewport aspect changes.</summary>
    public event Action<double?>? FrustumAspectChanged;

    // ---- P.ISceneSink ----

    public void Clear()
    {
        _ops.Clear(); // anything left from an aborted batch is void
        _batchCamera = null;
        _batchEnvironment = null;
        _batchHasClear = true;
        _ops.Add(_target.Clear);
    }

    public void SetMesh(ulong meshId, P.MeshData mesh)
    {
        var m = new MeshData(mesh.Positions, mesh.Indices, mesh.Normals, mesh.Uvs);
        _ops.Add(() => { _target.UpsertMesh(meshId, m); MeshesSet++; });
    }

    public void RemoveMesh(ulong meshId) => _ops.Add(() => { _target.RemoveMesh(meshId); MeshesRemoved++; });

    public void SetInstance(P.InstanceUpsert i)
    {
        var data = Map(i);
        ulong id = i.InstanceId;
        _ops.Add(() => { _target.UpsertInstance(id, data); InstancesSet++; });
    }

    public void RemoveInstance(ulong instanceId) => _ops.Add(() => { _target.RemoveInstance(instanceId); InstancesRemoved++; });

    public void SetMaterial(P.MaterialUpsert m)
    {
        var data = Map(m);
        uint id = m.MaterialId;
        _ops.Add(() => { _target.UpsertMaterial(id, data); MaterialsSet++; });
    }

    public void SetLayer(P.LayerUpsert l)
    {
        var data = Map(l);
        uint id = l.LayerId;
        _ops.Add(() => { _target.UpsertLayer(id, data); LayersSet++; });
    }

    /// <summary>
    /// The core has no material removal; instances that used it are re-sent by the
    /// plugin, so this is a no-op for rendering.
    /// </summary>
    public void RemoveMaterial(uint materialId) { }

    /// <summary>The core has no layer removal; a no-op (layers never hide instances anyway).</summary>
    public void RemoveLayer(uint layerId) { }

    public void SetCamera(P.CameraMessage camera)
    {
        var c = Map(camera);
        LatestRemoteCamera = c;
        _batchCamera = c;
        var aspect = ReadFrustumAspect(camera);
        if (aspect != FrustumAspect)
        {
            FrustumAspect = aspect;
            FrustumAspectChanged?.Invoke(aspect);
        }
    }

    public void SetEnvironment(P.EnvironmentMessage environment) => _batchEnvironment = environment;

    // Called under SceneLock for snapshots, sun changes and local lighting switches.
    private EnvironmentData? ResolveEnvironment(P.EnvironmentMessage? remote)
    {
        if (FollowRhinoSun && remote is { Kind: P.EnvironmentKind.Uniform or P.EnvironmentKind.SunSky })
        {
            var sun = V(remote.SunDirection);
            var sky = remote.SkyColor;
            if (double.IsFinite(sun.Length) && sun.Length > 1e-8 &&
                float.IsFinite(sky.R) && float.IsFinite(sky.G) && float.IsFinite(sky.B) &&
                float.IsFinite(remote.Strength) && float.IsFinite(remote.SunStrength) && float.IsFinite(remote.SunAngleDeg))
            {
                bool enabled = remote.Kind == P.EnvironmentKind.SunSky;
                return new(enabled ? EnvironmentKind.SunSky : EnvironmentKind.Uniform, C(sky),
                    Math.Max(0, remote.Strength), sun.Normalized(), enabled ? Math.Max(0, remote.SunStrength) : 0,
                    Math.Clamp(remote.SunAngleDeg, 0, 180));
            }
        }
        return EnvironmentProvider?.Invoke();
    }

    internal void ApplyLighting()
    {
        if (ResolveEnvironment(RemoteEnvironment) is { } env)
        {
            _target.SetEnvironment(env);
            AppliedEnvironment = env;
        }
    }

    public void Commit(ulong revision)
    {
        bool snapshot = _batchHasClear;
        bool resetAspect = false;
        lock (SceneLock)
        {
            var previousLight = AppliedEnvironment;
            try
            {
                foreach (var op in _ops) op();
                var remote = _batchEnvironment ?? (snapshot ? null : RemoteEnvironment);
                if (snapshot || (FollowRhinoSun && _batchEnvironment != null))
                {
                    AppliedEnvironment = ResolveEnvironment(remote);
                    if (AppliedEnvironment != null) _target.SetEnvironment(AppliedEnvironment);
                }
                if (_cameraLocked)
                {
                    // Locked: the frozen camera survives a snapshot (Clear reset the core's).
                    if (snapshot && AppliedCamera is { } keep) _target.SetCamera(keep);
                }
                else if (_batchCamera is { } cam) ApplyCamera(cam);
                else if (snapshot)
                {
                    // A snapshot without a camera loads like a fresh scene: the core default
                    // camera (already reset by Clear) and no stale viewport metadata.
                    AppliedCamera = null;
                    LatestRemoteCamera = null;
                    resetAspect = FrustumAspect is not null;
                    FrustumAspect = null;
                }
                Committing?.Invoke(revision, Stopwatch.GetTimestamp(), snapshot);
                _target.Commit(revision);
                RemoteEnvironment = remote;
                Commits++;
                _needsSnapshot = false;
            }
            catch
            {
                AppliedEnvironment = previousLight;
                FailedCommits++;
                _needsSnapshot = true;
                throw; // SceneReceiver turns this into RequestSnapshot
            }
            finally
            {
                _ops.Clear();
                _batchCamera = null;
                _batchEnvironment = null;
                _batchHasClear = false;
            }
        }
        if (resetAspect) FrustumAspectChanged?.Invoke(null);
        Committed?.Invoke(revision, snapshot);
    }

    /// <summary>Called by the render controller (under <see cref="SceneLock"/>) when it applies a camera itself.</summary>
    public void NoteAppliedCamera(CameraData camera) => AppliedCamera = camera;

    private void ApplyCamera(CameraData cam)
    {
        _target.SetCamera(cam);
        AppliedCamera = cam;
        CamerasApplied++;
    }

    // ---- mapping ----

    public static InstanceData Map(P.InstanceUpsert i)
        => new(i.MeshId, (double[])i.Transform.Clone(), i.MaterialId, i.LayerId, i.ObjectIndex, i.Visible, i.CastShadows);

    public static MaterialData Map(P.MaterialUpsert m)
        => new(C(m.BaseColor), m.Metallic, m.Roughness, m.Specular, m.Transmission, m.Ior, m.Alpha,
            C(m.EmissionColor), m.EmissionStrength, m.ThinWalled, m.BaseColorTexture, m.Name);

    /// <summary>Visible is forced on: layer visibility must not hide instances (the plugin handles visibility).</summary>
    public static LayerData Map(P.LayerUpsert l) => new(C(l.Color), Visible: true, l.FullPath);

    public static CameraData Map(P.CameraMessage c)
        => new(V(c.Eye), V(c.Target), V(c.Up),
            c.Projection == P.Projection.Parallel ? Projection.Parallel : Projection.Perspective,
            c.FovYDeg, c.OrthoHeight, c.LensShiftX, c.LensShiftY, c.NearClip, c.FarClip);

    /// <summary>Rhino's viewport aspect, or null when the plugin sends 0 (unknown).</summary>
    public static double? ReadFrustumAspect(P.CameraMessage c)
        => double.IsFinite(c.FrustumAspect) && c.FrustumAspect > 0 ? c.FrustumAspect : null;

    private static Rgb C(P.Color3 c) => new(c.R, c.G, c.B);
    private static Vec3 V(P.Vector3d v) => new(v.X, v.Y, v.Z);
}
