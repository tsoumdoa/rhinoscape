namespace Rhinoscape.Plugin.Core;

/// <summary>Forwards every call to two sinks (e.g. the protocol and a log).</summary>
public sealed class TeeSink : ISceneSink
{
    private readonly ISceneSink _a, _b;
    public TeeSink(ISceneSink a, ISceneSink b) { _a = a; _b = b; }
    public void BeginBatch(BatchKind kind) { _a.BeginBatch(kind); _b.BeginBatch(kind); }
    public void DefineMesh(MeshRecord mesh) { _a.DefineMesh(mesh); _b.DefineMesh(mesh); }
    public void ReleaseMesh(ulong meshId) { _a.ReleaseMesh(meshId); _b.ReleaseMesh(meshId); }
    public void UpsertInstance(InstanceRecord instance) { _a.UpsertInstance(instance); _b.UpsertInstance(instance); }
    public void RemoveInstance(ulong instanceId) { _a.RemoveInstance(instanceId); _b.RemoveInstance(instanceId); }
    public void UpsertMaterial(MaterialRecord material) { _a.UpsertMaterial(material); _b.UpsertMaterial(material); }
    public void UpsertLayer(LayerRecord layer) { _a.UpsertLayer(layer); _b.UpsertLayer(layer); }
    public void RemoveLayer(uint layerId) { _a.RemoveLayer(layerId); _b.RemoveLayer(layerId); }
    public void SetCamera(CameraRecord camera) { _a.SetCamera(camera); _b.SetCamera(camera); }
    public void SetEnvironment(EnvironmentRecord environment) { _a.SetEnvironment(environment); _b.SetEnvironment(environment); }
    public void EndBatch() { _a.EndBatch(); _b.EndBatch(); }
}
