using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Library;

/// <summary>A layer the app can target: the session's LayerId with its full Rhino path.</summary>
public sealed record LayerTarget(uint LayerId, string FullPath)
{
    public int Depth => FullPath.Split(new[] { "::" }, StringSplitOptions.None).Length - 1;
    public string Leaf => FullPath.Split(new[] { "::" }, StringSplitOptions.None)[^1];
    /// <summary>Indented leaf name for lists.</summary>
    public string Display => new string(' ', Depth * 3) + Leaf;
    public override string ToString() => FullPath;
}

/// <summary>
/// Decorates the protocol sink to keep the committed list of layers (id and full path), which
/// the material library needs for layer targets. Staged per batch exactly like the scene: changes
/// only become visible when the inner sink commits, and a snapshot's Clear starts over.
/// Called on the pipe's receive thread; <see cref="Changed"/> is raised there.
/// </summary>
public sealed class LayerDirectorySink : P.ISceneSink
{
    private readonly P.ISceneSink _inner;
    private readonly Dictionary<uint, string> _committed = new();
    private readonly List<(uint Id, string? Path)> _staged = new();
    private bool _cleared;

    public LayerDirectorySink(P.ISceneSink inner) => _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <summary>The committed layers, sorted by path. Raised after each commit that changed them.</summary>
    public event Action<IReadOnlyList<LayerTarget>>? Changed;

    public IReadOnlyList<LayerTarget> Current
    {
        get { lock (_committed) return Sorted(); }
    }

    public void Clear() { _staged.Clear(); _cleared = true; _inner.Clear(); }
    public void SetMesh(ulong meshId, P.MeshData mesh) => _inner.SetMesh(meshId, mesh);
    public void RemoveMesh(ulong meshId) => _inner.RemoveMesh(meshId);
    public void SetInstance(P.InstanceUpsert instance) => _inner.SetInstance(instance);
    public void RemoveInstance(ulong instanceId) => _inner.RemoveInstance(instanceId);
    public void SetMaterial(P.MaterialUpsert material) => _inner.SetMaterial(material);
    public void RemoveMaterial(uint materialId) => _inner.RemoveMaterial(materialId);
    public void SetLayer(P.LayerUpsert layer) { _staged.Add((layer.LayerId, layer.FullPath)); _inner.SetLayer(layer); }
    public void RemoveLayer(uint layerId) { _staged.Add((layerId, null)); _inner.RemoveLayer(layerId); }
    public void SetCamera(P.CameraMessage camera) => _inner.SetCamera(camera);
    public void SetEnvironment(P.EnvironmentMessage environment) => _inner.SetEnvironment(environment);

    public void Commit(ulong revision)
    {
        try { _inner.Commit(revision); }
        catch
        {
            // The receiver discards this batch and asks for a snapshot (which starts with Clear).
            _staged.Clear();
            _cleared = false;
            throw;
        }
        bool changed = _cleared || _staged.Count > 0;
        IReadOnlyList<LayerTarget> list;
        lock (_committed)
        {
            if (_cleared) _committed.Clear();
            foreach (var (id, path) in _staged)
            {
                if (path is null) _committed.Remove(id);
                else _committed[id] = path;
            }
            list = Sorted();
        }
        _staged.Clear();
        _cleared = false;
        if (changed) Changed?.Invoke(list);
    }

    private List<LayerTarget> Sorted() =>
        _committed.Select(kv => new LayerTarget(kv.Key, kv.Value))
                  .OrderBy(l => l.FullPath, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.LayerId).ToList();
}
