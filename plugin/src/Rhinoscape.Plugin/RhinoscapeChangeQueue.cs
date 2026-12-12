using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Render.ChangeQueue;
using Rhinoscape.Plugin.Core;
using CqClippingPlane = Rhino.Render.ChangeQueue.ClippingPlane;
using CqLight = Rhino.Render.ChangeQueue.Light;
using CqMaterial = Rhino.Render.ChangeQueue.Material;
using CqMesh = Rhino.Render.ChangeQueue.Mesh;

namespace Rhinoscape.Plugin;

/// <summary>
/// ChangeQueue for one document, outside any display mode. Apply* callbacks run inside
/// <see cref="ChangeQueue.Flush"/>, which the session calls from RhinoApp.Idle on the UI
/// thread; they translate straight into the Rhino-independent <see cref="SceneStore"/>.
/// Order within one Flush (RhinoCommon docs): view, dynamic transforms, ..., sun, lights,
/// materials, meshes, mesh instances.
/// </summary>
internal sealed class RhinoscapeChangeQueue : ChangeQueue
{
    private readonly uint _docSerial;
    private readonly SceneStore _store;
    private readonly Action _changesAvailable;
    private readonly Dictionary<string, long> _calls = new();
    private readonly Dictionary<Guid, ClipSource> _clippingPlanes = new();
    private Guid _loggedSectionId;
    private const int SubMeshIndex = 0;
    private static readonly bool Verbose = System.Environment.GetEnvironmentVariable("RHINOSCAPE_VERBOSE") == "1";

    /// <remarks>
    /// Uses the same base constructor as RhinoCycles' viewport engine:
    /// (pluginId, doc, view, attributes, bRespectDisplayPipelineAttributes, bNotifyChanges).
    /// bRespectDisplayPipelineAttributes = false: we want the scene as the Render command sees
    /// it, not filtered by the viewport's display mode. bNotifyChanges = true: keep listening
    /// to document events after CreateWorld so later Flush calls deliver deltas.
    /// </remarks>
    public RhinoscapeChangeQueue(Guid pluginId, uint docSerial, ViewInfo view, DisplayPipelineAttributes attributes,
        SceneStore store, Action changesAvailable)
        : base(pluginId, docSerial, view, attributes, false, true)
    {
        _docSerial = docSerial;
        _store = store;
        _changesAvailable = changesAvailable;
    }

    /// <summary>How often each callback has fired; RhinoscapeStatus prints it to verify the queue works.</summary>
    public IReadOnlyDictionary<string, long> CallCounts => _calls;

    public bool ViewChanged { get; set; }

    private void Count(string name, long n = 1) => _calls[name] = (_calls.TryGetValue(name, out var c) ? c : 0) + n;

    /// <summary>
    /// Set when a callback threw: the store may then hold a partial update (e.g. removals without
    /// the matching adds), so the session must not commit it and rebuilds from a fresh queue.
    /// </summary>
    public bool Failed { get; private set; }
    public string? FailureReason { get; private set; }

    private void Guard(string name, Action body)
    {
        Count(name);
        try { body(); }
        catch (Exception ex)
        {
            // never throw back into native code
            Failed = true;
            FailureReason ??= $"{name}: {ex.Message}";
            Log.Error($"{name} failed", ex);
        }
    }

    protected override bool ProvideOriginalObject() => false;

    // Forward file-backed bitmaps without baking procedural textures.
    protected override BakingFunctions BakeFor() => BakingFunctions.None;

    protected override void NotifyBeginUpdates() => Count(nameof(NotifyBeginUpdates));

    protected override void NotifyEndUpdates()
    {
        Count(nameof(NotifyEndUpdates));
        _changesAvailable();
    }

    protected override void NotifyDynamicUpdatesAreAvailable()
    {
        Count(nameof(NotifyDynamicUpdatesAreAvailable));
        _changesAvailable();
    }

    protected override void ApplyViewChange(ViewInfo viewInfo) => Guard(nameof(ApplyViewChange), () => ViewChanged = true);

    protected override void ApplyDynamicObjectTransforms(List<DynamicObjectTransform> dynamicObjectTransforms) =>
        Guard(nameof(ApplyDynamicObjectTransforms), () =>
        {
            foreach (var d in dynamicObjectTransforms)
                _store.SetInstanceTransform(d.MeshInstanceId, RhinoConvert.ToArray(d.Transform));
        });

    protected override void ApplySunChanges(Rhino.Geometry.Light sun) =>
        Guard(nameof(ApplySunChanges), () => _store.SetSun(RhinoConvert.Sun(sun)));

    // DocumentLights reads the entire active light table immediately after each flush.
    protected override void ApplyLightChanges(List<CqLight> lights) => Count(nameof(ApplyLightChanges), lights.Count);

    protected override void ApplyMaterialChanges(List<CqMaterial> mats) =>
        Guard(nameof(ApplyMaterialChanges), () =>
        {
            foreach (var m in mats)
            {
                EnsureMaterial(m.Id, null);
                _store.SetInstanceMaterial(m.MeshInstanceId, m.Id);
            }
        });

    protected override void ApplyMeshChanges(Guid[] deleted, List<CqMesh> added) =>
        Guard(nameof(ApplyMeshChanges), () =>
        {
            foreach (var g in deleted) _store.RemoveMeshes(g);
            if (Verbose) Log.Info($"  mesh deletes [{string.Join(",", deleted)}] adds [{string.Join(",", added.Select(m => m.Id()))}]", commandLine: false);
            foreach (var cqm in added)
            {
                var id = cqm.Id();
                _store.RemoveMeshes(id); // drop sub-meshes that no longer exist
                // Rhino 8 delivers exactly one mesh per ChangeQueue mesh (Mesh.SingleMesh) and
                // MeshInstance.MeshIndex is obsolete and always 0, so the sub-mesh index is 0.
                var mesh = cqm.SingleMesh;
                var rec = mesh != null ? RhinoConvert.ToMesh(mesh) : null;
                if (rec != null) _store.SetMesh(id, SubMeshIndex, rec.Mesh, rec.Origin);
                Count(rec != null ? "meshes" : "meshesEmpty");
            }
        });

    protected override void ApplyMeshInstanceChanges(List<uint> deleted, List<MeshInstance> addedOrChanged) =>
        Guard(nameof(ApplyMeshInstanceChanges), () =>
        {
            var doc = RhinoDoc.FromRuntimeSerialNumber(_docSerial);
            foreach (var d in deleted) _store.RemoveInstance(d);
            if (Verbose && deleted.Count > 0) Log.Info("  instance deletes: " + string.Join(",", deleted), commandLine: false);
            foreach (var mi in addedOrChanged)
            {
                EnsureMaterial(mi.MaterialId, mi);
                var attrs = mi.ObjectAttributes;
                var path = InstancePath(mi);
                var src = new InstanceSource
                {
                    ObjectId = LeafObjectId(mi, attrs, path),
                    MeshSourceId = mi.MeshId,
                    InstancePath = path,
                    MeshIndex = SubMeshIndex,
                    Transform = RhinoConvert.ToArray(mi.Transform),
                    MaterialKey = mi.MaterialId,
                    LayerId = LayerOf(doc, attrs),
                    CastShadows = attrs?.CastsShadows ?? true,
                };
                if (Verbose)
                    Log.Info($"  instance {mi.InstanceId}: object {src.ObjectId} (attrs {attrs?.ObjectId}) mesh {mi.MeshId} root {mi.RootId} parent {mi.ParentId} path [{string.Join(",", src.InstancePath)}] material {mi.MaterialId} -> {SceneIds.InstanceId(src.ObjectId, src.InstancePath, 0):x16}", commandLine: false);
                _store.UpsertInstance(mi.InstanceId, src);
            }
            Count("instances", addedOrChanged.Count);
        });

    /// <summary>A clipping plane as the queue last reported it (copied: the queue's objects are transient).</summary>
    private sealed class ClipSource
    {
        public ClipSource(bool enabled, SectionPlane plane, Guid[] viewIds) { Enabled = enabled; Plane = plane; ViewIds = viewIds; }
        public bool Enabled { get; }
        public SectionPlane Plane { get; }
        public Guid[] ViewIds { get; }
    }

    protected override void ApplyClippingPlaneChanges(Guid[] deleted, List<CqClippingPlane> addedOrModified) =>
        Guard(nameof(ApplyClippingPlaneChanges), () =>
        {
            foreach (var id in deleted) _clippingPlanes.Remove(id);
            foreach (var cp in addedOrModified) StoreClippingPlane(cp);
        });

    protected override void ApplyDynamicClippingPlaneChanges(List<CqClippingPlane> changed) =>
        Guard(nameof(ApplyDynamicClippingPlaneChanges), () =>
        {
            foreach (var cp in changed) StoreClippingPlane(cp);
        });

    private void StoreClippingPlane(CqClippingPlane cp)
    {
        var plane = cp.Plane;
        var views = cp.ViewIds?.ToArray() ?? Array.Empty<Guid>();
        _clippingPlanes[cp.Id] = new ClipSource(cp.IsEnabled, new SectionPlane(RhinoConvert.ToVec(plane.Origin), RhinoConvert.ToVec(plane.ZAxis)), views);
        if (Verbose) Log.Info($"  clipping plane {cp.Id}: enabled {cp.IsEnabled}, origin {plane.Origin}, normal {plane.ZAxis}, views [{string.Join(",", views)}]", commandLine: false);
    }

    /// <summary>
    /// The one section plane for a viewport (model units): the enabled clipping plane that clips
    /// it. M0 supports a single plane; with several, the lowest id wins and the rest are logged
    /// and ignored. Plane depth and participation lists are ignored (infinite, global).
    /// </summary>
    public SectionPlane? SectionFor(Guid viewportId)
    {
        Guid bestId = Guid.Empty;
        SectionPlane? best = null;
        int count = 0;
        foreach (var pair in _clippingPlanes)
        {
            var c = pair.Value;
            if (!c.Enabled || !c.Plane.IsValid || Array.IndexOf(c.ViewIds, viewportId) < 0) continue;
            count++;
            if (best == null || pair.Key.CompareTo(bestId) < 0) { best = c.Plane; bestId = pair.Key; }
        }
        if (count > 1 && bestId != _loggedSectionId)
        {
            Log.Info($"{count} clipping planes clip the active viewport; only {bestId} is used (M0 supports one section plane)");
            _loggedSectionId = bestId;
        }
        return best;
    }

    private void EnsureMaterial(uint key, MeshInstance? mi)
    {
        if (_store.HasMaterial(key)) return;
        var rm = mi?.RenderMaterial ?? MaterialFromId(key);
        _store.SetMaterial(key, RhinoConvert.Material(rm, _store.MetresPerUnit));
    }

    /// <summary>
    /// Block instance object ids, outermost first. Observed in Rhino 8.36: Ancestry is already
    /// root-first (first record == RootId, last == ParentId) and empty for top-level objects.
    /// </summary>
    private static IReadOnlyList<Guid> InstancePath(MeshInstance mi)
    {
        var path = new List<Guid>();
        var ancestry = mi.Ancestry;
        if (ancestry == null) return path;
        foreach (var rec in ancestry)
        {
            path.Add(rec.ReferenceId);
            rec.Dispose();
        }
        return path;
    }

    /// <summary>
    /// The Rhino object GUID of the leaf object. MeshInstance.MeshId is a ChangeQueue mesh id
    /// that changes when the object is edited (observed: moving a box gives a new MeshId while
    /// RootId stays), so it cannot be the identity. ObjectAttributes.ObjectId is the leaf object
    /// (for block content, the definition object); RootId is the object itself at top level.
    /// </summary>
    private static Guid LeafObjectId(MeshInstance mi, ObjectAttributes? attrs, IReadOnlyList<Guid> path)
    {
        if (attrs != null && attrs.ObjectId != Guid.Empty) return attrs.ObjectId;
        if (path.Count == 0 && mi.RootId != Guid.Empty) return mi.RootId;
        return mi.MeshId; // last resort: still unique, but changes on edit
    }

    private static Guid LayerOf(RhinoDoc? doc, ObjectAttributes? attrs)
    {
        if (doc == null || attrs == null) return Guid.Empty;
        var layer = doc.Layers.FindIndex(attrs.LayerIndex);
        return layer?.Id ?? Guid.Empty;
    }
}
