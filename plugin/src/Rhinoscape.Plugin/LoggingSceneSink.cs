using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin;

/// <summary>
/// Phase-1 sink: summarises each batch in the log. Phase 2 replaces it with an adapter onto
/// Rhinoscape.Protocol's ISceneSink / SceneSender.
/// </summary>
internal sealed class LoggingSceneSink : ISceneSink
{
    private BatchKind _kind;
    private int _materials, _layers, _layerRemoves, _defines, _releases, _upserts, _removes;
    private long _triangles;
    private CameraRecord? _camera;
    private EnvironmentRecord? _env;

    public long Batches { get; private set; }
    public string LastSummary { get; private set; } = "(none)";

    public void BeginBatch(BatchKind kind)
    {
        _kind = kind;
        _materials = _layers = _layerRemoves = _defines = _releases = _upserts = _removes = 0;
        _triangles = 0;
        _camera = null;
        _env = null;
    }

    public void DefineMesh(MeshRecord mesh) { _defines++; _triangles += mesh.TriangleCount; }
    public void ReleaseMesh(ulong meshId) => _releases++;
    public void UpsertInstance(InstanceRecord instance) => _upserts++;
    public void RemoveInstance(ulong instanceId) => _removes++;
    public void UpsertMaterial(MaterialRecord material) => _materials++;
    public void UpsertLayer(LayerRecord layer) => _layers++;
    public void RemoveLayer(uint layerId) => _layerRemoves++;
    public void SetCamera(CameraRecord camera) => _camera = camera;
    public void SetEnvironment(EnvironmentRecord environment) => _env = environment;

    public void EndBatch()
    {
        Batches++;
        var parts = new List<string>();
        if (_materials > 0) parts.Add($"materials {_materials}");
        if (_layers > 0) parts.Add($"layers {_layers}");
        if (_defines > 0) parts.Add($"mesh+ {_defines} ({_triangles} tris)");
        if (_removes > 0) parts.Add($"instance- {_removes}");
        if (_upserts > 0) parts.Add($"instance+ {_upserts}");
        if (_releases > 0) parts.Add($"mesh- {_releases}");
        if (_layerRemoves > 0) parts.Add($"layer- {_layerRemoves}");
        if (_camera != null)
            parts.Add(_camera.Projection == CameraProjection.Parallel
                ? $"camera parallel h={_camera.OrthoHeight:0.###}m eye={_camera.Eye}"
                : $"camera fov={_camera.FovYDeg:0.##} eye={_camera.Eye} shift=({_camera.LensShiftX:0.###},{_camera.LensShiftY:0.###})");
        if (_env != null) parts.Add($"env {_env.Kind} sun={_env.SunDirection}");
        LastSummary = $"{_kind} #{Batches}: " + (parts.Count > 0 ? string.Join(", ", parts) : "empty");
        // Camera-only batches are frequent while orbiting; keep them out of the command line.
        bool cameraOnly = _camera != null && parts.Count == 1;
        Log.Info(LastSummary, commandLine: !cameraOnly);
    }
}
