using System.Security.Cryptography;
using Rhinoscape.Protocol;

namespace Rhinoscape.App.Smoke;

/// <summary>Mirror only for the M0 test. Compare the scene received by the app
/// with an independently reopened document, across different allocation orders.</summary>
internal sealed class SceneProbe(ISceneSink target) : ISceneSink
{
    private readonly SceneModel _scene = new();
    public void Clear() { _scene.Clear(); target.Clear(); }
    public void SetMesh(ulong id, MeshData mesh) { _scene.SetMesh(id, mesh); target.SetMesh(id, mesh); }
    public void RemoveMesh(ulong id) { _scene.RemoveMesh(id); target.RemoveMesh(id); }
    public void SetInstance(InstanceUpsert i) { _scene.SetInstance(i); target.SetInstance(i); }
    public void RemoveInstance(ulong id) { _scene.RemoveInstance(id); target.RemoveInstance(id); }
    public void SetLayer(LayerUpsert l) { _scene.SetLayer(l); target.SetLayer(l); }
    public void RemoveLayer(uint id) { _scene.RemoveLayer(id); target.RemoveLayer(id); }
    public void SetMaterial(MaterialUpsert m) { _scene.SetMaterial(m); target.SetMaterial(m); }
    public void RemoveMaterial(uint id) { _scene.RemoveMaterial(id); target.RemoveMaterial(id); }
    public void SetCamera(CameraMessage c) { _scene.SetCamera(c); target.SetCamera(c); }
    public void SetEnvironment(EnvironmentMessage e) { _scene.SetEnvironment(e); target.SetEnvironment(e); }
    public void Commit(ulong revision) { _scene.Commit(revision); target.Commit(revision); }

    internal record Summary(string Hash, int Instances, int Meshes, int Triangles, int Mapped, int Transmissive);

    // Mesh IDs are content hashes. Dense object, layer and material indices
    // can differ between sessions. Resolve them before comparing references.
    internal Summary Describe(bool includeEnvironment = true)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var indices = new Dictionary<uint, uint>();
        var meshes = _scene.ReferencedMeshIds();
        int mapped = 0, transmissive = 0;
        foreach (var layer in _scene.Layers.Values.OrderBy(l => l.FullPath, StringComparer.Ordinal))
            hash.AppendData(MessageCodec.EncodePayload(layer).AsSpan(sizeof(uint)));
        foreach (var item in _scene.Instances.Values.OrderBy(i => i.InstanceId))
        {
            var i = item.Clone();
            if (!indices.TryGetValue(i.ObjectIndex, out uint index))
                indices.Add(i.ObjectIndex, index = (uint)indices.Count);
            i.ObjectIndex = index;
            i.MaterialId = i.LayerId = 0;
            hash.AppendData(MessageCodec.EncodePayload(i));
            if (_scene.Layers.TryGetValue(item.LayerId, out var l))
                hash.AppendData(MessageCodec.EncodePayload(l).AsSpan(sizeof(uint)));
            if (_scene.Materials.TryGetValue(item.MaterialId, out var m))
            {
                hash.AppendData(MessageCodec.EncodePayload(m).AsSpan(sizeof(uint)));
                if (m.Transmission > 0) transmissive++;
                if (!string.IsNullOrEmpty(m.BaseColorTexture) && File.Exists(m.BaseColorTexture)
                    && _scene.Meshes[item.MeshId].Uvs is { Length: > 0 }) mapped++;
            }
        }
        if (includeEnvironment && _scene.Environment is { } env) hash.AppendData(MessageCodec.EncodePayload(env));
        return new Summary(Convert.ToHexString(hash.GetHashAndReset()), _scene.Instances.Count, meshes.Count,
            meshes.Sum(id => _scene.Meshes[id].Indices.Length / 3), mapped, transmissive);
    }
}
