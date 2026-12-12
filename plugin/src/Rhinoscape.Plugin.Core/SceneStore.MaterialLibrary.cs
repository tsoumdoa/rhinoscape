namespace Rhinoscape.Plugin.Core;

// Read-only lookups for the material library (F8): picking what the app shows, and mapping
// session ids back to Rhino ids. Kept in a separate file so scene sync code stays untouched.
public sealed partial class SceneStore
{
    /// <summary>
    /// Visits every committed instance (what the app currently shows, sections included) with its
    /// committed mesh, under the store lock. Transforms are in metres, as sent to the app.
    /// </summary>
    public void VisitCommittedInstances(Action<InstanceRecord, MeshRecord> visit)
    {
        if (visit is null) throw new ArgumentNullException(nameof(visit));
        lock (_gate)
        {
            foreach (var i in _instances.Values)
                if (_meshes.TryGetValue(i.MeshId, out var mesh)) visit(i, mesh);
        }
    }

    /// <summary>
    /// The top-level Rhino object behind an instance id: the object itself, or for block content
    /// the outermost block instance. Null if the store no longer knows the instance. UI thread.
    /// </summary>
    public Guid? RootObjectOf(ulong instanceId)
    {
        if (!_cqByStable.TryGetValue(instanceId, out var cqs) || cqs.Count == 0) return null;
        if (!_sources.TryGetValue(cqs[cqs.Count - 1], out var src)) return null;
        return src.InstancePath.Count > 0 ? src.InstancePath[0] : src.ObjectId;
    }

    /// <summary>The Rhino layer id behind a session LayerId, or null if unknown. UI thread.</summary>
    public Guid? LayerGuidOf(uint layerId)
    {
        foreach (var gid in _layerSources.Keys)
            if (_layerIds.TryGet(gid, out var id) && id == layerId) return gid;
        return null;
    }
}
