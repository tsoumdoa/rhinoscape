namespace Rhinoscape.App.Scene;

/// <summary>
/// An <see cref="ISceneSink"/> decorator that forwards every call and keeps the
/// latest committed scene, for <see cref="SceneFile"/>. Edits are staged and only
/// become part of the recorded scene once the inner commit succeeds, so a rejected
/// batch never reaches a saved file. Without an inner sink it only records.
/// </summary>
public sealed class SceneRecorder(ISceneSink? inner = null) : ISceneSink
{
    private readonly object _gate = new();
    private readonly List<Action> _staged = [];
    private readonly Dictionary<ulong, MeshData> _meshes = [];
    private readonly Dictionary<ulong, InstanceData> _instances = [];
    private readonly Dictionary<uint, MaterialData> _materials = [];
    private readonly Dictionary<uint, LayerData> _layers = [];
    private CameraData? _camera;
    private EnvironmentData? _environment;

    public long Commits { get; private set; }

    /// <summary>Raised after a successful commit, on the committing thread.</summary>
    public event Action<ulong>? Committed;

    private void Stage(Action apply)
    {
        lock (_gate) _staged.Add(apply);
    }

    public void Clear()
    {
        inner?.Clear();
        Stage(() =>
        {
            _meshes.Clear(); _instances.Clear(); _materials.Clear(); _layers.Clear();
            _camera = null; _environment = null;
        });
    }

    public void UpsertMesh(ulong meshId, MeshData mesh) { inner?.UpsertMesh(meshId, mesh); Stage(() => _meshes[meshId] = mesh); }
    public void RemoveMesh(ulong meshId) { inner?.RemoveMesh(meshId); Stage(() => _meshes.Remove(meshId)); }
    public void UpsertInstance(ulong instanceId, InstanceData instance) { inner?.UpsertInstance(instanceId, instance); Stage(() => _instances[instanceId] = instance); }
    public void RemoveInstance(ulong instanceId) { inner?.RemoveInstance(instanceId); Stage(() => _instances.Remove(instanceId)); }
    public void UpsertMaterial(uint materialId, MaterialData material) { inner?.UpsertMaterial(materialId, material); Stage(() => _materials[materialId] = material); }
    public void UpsertLayer(uint layerId, LayerData layer) { inner?.UpsertLayer(layerId, layer); Stage(() => _layers[layerId] = layer); }
    public void SetCamera(CameraData camera) { inner?.SetCamera(camera); Stage(() => _camera = camera); }
    public void SetEnvironment(EnvironmentData environment) { inner?.SetEnvironment(environment); Stage(() => _environment = environment); }

    public void Commit(ulong revision)
    {
        try
        {
            inner?.Commit(revision);
        }
        catch
        {
            lock (_gate) _staged.Clear(); // the batch was rejected; a snapshot follows
            throw;
        }
        lock (_gate)
        {
            foreach (var apply in _staged) apply();
            _staged.Clear();
            Commits++;
        }
        Committed?.Invoke(revision);
    }

    /// <summary>The committed scene. A camera, frustum aspect or environment passed here
    /// replaces the recorded one (for example Rhino's view and lighting rather than the app's).</summary>
    public SceneSnapshot Snapshot(CameraData? camera = null, double? frustumAspect = null, EnvironmentData? environment = null)
    {
        lock (_gate)
        {
            return new SceneSnapshot(camera ?? _camera, frustumAspect ?? 0, environment ?? _environment,
                _layers.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)).ToArray(),
                _materials.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)).ToArray(),
                _meshes.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)).ToArray(),
                _instances.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)).ToArray());
        }
    }
}

/// <summary>
/// Writes the newest scene to one file in the background, atomically. A save
/// requested while a write runs replaces any older pending one, so the file
/// always ends up holding the latest complete scene.
/// </summary>
public sealed class SceneFileSaver(string path)
{
    private readonly object _gate = new();
    private SceneSnapshot? _pending;
    private Task _worker = Task.CompletedTask;
    private bool _running;

    public string Path { get; } = System.IO.Path.GetFullPath(path);
    public long Writes { get; private set; }

    /// <summary>Raised on the writer thread after each write (message) or failure (exception message).</summary>
    public event Action<string>? Log;

    public void Save(SceneSnapshot scene)
    {
        lock (_gate)
        {
            _pending = scene;
            if (!_running)
            {
                _running = true;
                _worker = Task.Run(Drain);
            }
        }
    }

    private void Drain()
    {
        while (true)
        {
            SceneSnapshot? scene;
            lock (_gate)
            {
                scene = _pending;
                _pending = null;
                if (scene is null)
                {
                    _running = false;
                    return;
                }
            }
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                SceneFile.WriteAtomic(Path, scene);
                Writes++;
                Log?.Invoke($"saved {Path}: {scene.Instances.Count} instances, {scene.Meshes.Count} meshes, " +
                    $"{scene.TriangleCount} triangles in {clock.ElapsedMilliseconds} ms");
            }
            catch (Exception ex)
            {
                Log?.Invoke($"could not save {Path}: {ex.Message}");
            }
        }
    }

    /// <summary>Waits for pending writes. False on timeout.</summary>
    public bool Flush(TimeSpan timeout)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            Task worker;
            lock (_gate)
            {
                if (!_running) return true;
                worker = _worker;
            }
            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero) return false;
            try { worker.Wait(left); } catch { /* logged by Drain */ }
        }
    }
}
