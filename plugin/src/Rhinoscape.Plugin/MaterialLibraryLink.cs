using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Render;
using Rhinoscape.Plugin.Core;
using Rhinoscape.Plugin.Core.MaterialLibrary;
using Rhinoscape.Protocol;
using Color4f = Rhino.Display.Color4f;

namespace Rhinoscape.Plugin;

/// <summary>
/// Material library (F8) for one document session: answers MaterialAssign requests by writing a
/// Rhino PBR material into the document and assigning it to the selection, a layer or the object
/// under a viewport drop, inside one undo record. Also tells the app how many objects are
/// selected.
///
/// Requests arrive on the pipe thread and are executed on Rhino's UI thread, after checking there
/// that the request's session is still the live one. The library is read from the installed app's
/// Materials folder; requests name materials by catalogue key only, and every file is verified
/// against its catalogue digest before Rhino sees its path.
/// </summary>
internal sealed class MaterialLibraryLink : IDisposable
{
    private readonly uint _docSerial;
    private readonly Func<SceneStore?> _store;
    private readonly Func<SceneServer?> _server;
    private readonly Func<string?> _appExePath;
    private readonly MaterialCatalogCache _catalogs = new();
    private bool _selectionPending;
    private uint? _lastSelectionSent;
    private Guid _lastSelectionSession;
    private bool _disposed;

    public MaterialLibraryLink(uint docSerial, Func<SceneStore?> store, Func<SceneServer?> server, Func<string?> appExePath)
    {
        _docSerial = docSerial;
        _store = store;
        _server = server;
        _appExePath = appExePath;
        RhinoDoc.SelectObjects += OnSelectionChanged;
        RhinoDoc.DeselectObjects += OnSelectionChanged;
        RhinoDoc.DeselectAllObjects += OnDeselectAll;
    }

    /// <summary>Hooks a (re)built server. Call on the UI thread after each Build.</summary>
    public void Attach(SceneServer server)
    {
        server.MaterialAssignRequested += (sessionId, request) =>
            RhinoApp.InvokeOnUiThread(new Action(() => HandleOnUi(server, sessionId, request)));
        server.SessionStarted += sessionId =>
            RhinoApp.InvokeOnUiThread(new Action(() => SendSelectionCount(force: true)));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RhinoDoc.SelectObjects -= OnSelectionChanged;
        RhinoDoc.DeselectObjects -= OnSelectionChanged;
        RhinoDoc.DeselectAllObjects -= OnDeselectAll;
    }

    public string LibraryStatus()
    {
        var root = LibraryRoot();
        var catalog = _catalogs.Get(root);
        return catalog == null
            ? $"material library: unavailable ({_catalogs.LastError ?? "no app found"})"
            : $"material library: {catalog.Materials.Count} materials in {root} (sha256 {catalog.Digest.Substring(0, 12)})";
    }

    private string? LibraryRoot() => MaterialLibraryPlanner.LibraryRootForApp(_appExePath());

    // ------------------------------------------------------------------ selection count

    private void OnSelectionChanged(object? sender, RhinoObjectSelectionEventArgs e)
    {
        if (e.Document?.RuntimeSerialNumber == _docSerial) QueueSelectionCount();
    }

    private void OnDeselectAll(object? sender, RhinoDeselectAllObjectsEventArgs e)
    {
        if (e.Document?.RuntimeSerialNumber == _docSerial) QueueSelectionCount();
    }

    private void QueueSelectionCount()
    {
        if (_selectionPending || _disposed) return;
        _selectionPending = true; // coalesce a burst of selection events into one message
        RhinoApp.InvokeOnUiThread(new Action(() => { _selectionPending = false; SendSelectionCount(force: false); }));
    }

    private void SendSelectionCount(bool force)
    {
        if (_disposed) return;
        var server = _server();
        var session = server?.SessionId;
        var doc = RhinoDoc.FromRuntimeSerialNumber(_docSerial);
        if (server == null || session == null || doc == null) return;
        uint count = (uint)SelectedTargets(doc).Count;
        if (!force && _lastSelectionSession == session.Value && _lastSelectionSent == count) return;
        if (server.SendMaterialLibrary(session.Value, new SelectionCount { Count = count }))
        {
            _lastSelectionSession = session.Value;
            _lastSelectionSent = count;
        }
    }

    // ------------------------------------------------------------------ assignment

    private void HandleOnUi(SceneServer server, Guid sessionId, MaterialAssign request)
    {
        MaterialAssignResult result;
        try { result = Execute(server, sessionId, request); }
        catch (Exception ex)
        {
            Log.Error($"material assignment #{request.RequestId} failed", ex);
            result = Result(request, MaterialAssignStatus.Failed, "Rhino could not apply the material: " + ex.Message);
        }
        result.RequestId = request.RequestId;
        if (!server.SendMaterialLibrary(sessionId, result))
            Log.Info($"material result #{request.RequestId} not delivered (session {sessionId:N} ended)", commandLine: false);
        else if (result.Status == MaterialAssignStatus.Applied)
            Log.Info($"applied '{result.MaterialName}' to {result.ObjectCount} object(s) ({request.Target})");
    }

    private MaterialAssignResult Execute(SceneServer server, Guid sessionId, MaterialAssign request)
    {
        // Bound to the live session, checked here on the UI thread: the server object must still be
        // the session's server and that connection must still be the one the request came in on.
        if (_disposed || !ReferenceEquals(_server(), server) || server.SessionId != sessionId)
            return Result(request, MaterialAssignStatus.StaleSession, "The Rhino session changed; nothing changed.");
        var doc = RhinoDoc.FromRuntimeSerialNumber(_docSerial);
        var store = _store();
        if (doc == null || store == null) return Result(request, MaterialAssignStatus.StaleSession, "The document is closed.");
        if (Command.InCommand())
            return Result(request, MaterialAssignStatus.Busy, "Finish the active Rhino command first.");

        var root = LibraryRoot();
        var catalog = _catalogs.Get(root);
        if (MaterialLibraryPlanner.Validate(request, sessionId, catalog) is { } rejected)
            return Result(request, rejected.Status, rejected.Message);
        var entry = catalog!.Find(request.MaterialKey)!;
        var plan = MaterialLibraryPlanner.TryPlan(root!, entry, out var notPlanned);
        if (plan == null) return Result(request, notPlanned!.Status, notPlanned.Message);

        switch (request.Target)
        {
            case MaterialTargetKind.Selection:
            {
                var objects = SelectedTargets(doc);
                if (objects.Count == 0) return Result(request, MaterialAssignStatus.NothingSelected, "Select objects in Rhino first.");
                return AssignToObjects(doc, plan, objects, request);
            }
            case MaterialTargetKind.Ray:
            {
                var hit = ScenePicker.Pick(store, ToVec(request.RayOrigin), ToVec(request.RayDirection));
                var id = hit is { } h ? store.RootObjectOf(h.InstanceId) : null;
                var obj = id is { } g ? doc.Objects.FindId(g) : null;
                if (obj == null || obj.IsDeleted) return Result(request, MaterialAssignStatus.NothingHit, "Drop the material onto an object.");
                if (IsLocked(doc, obj)) return Result(request, MaterialAssignStatus.Locked, "That object is locked.");
                return AssignToObjects(doc, plan, new List<RhinoObject> { obj }, request);
            }
            case MaterialTargetKind.Layer:
            {
                var gid = store.LayerGuidOf(request.LayerId);
                var layer = gid is { } lg ? doc.Layers.FindId(lg) : null;
                if (layer == null || layer.IsDeleted) return Result(request, MaterialAssignStatus.UnknownLayer, "That layer no longer exists.");
                if (!string.Equals(layer.FullPath, request.LayerPath, StringComparison.Ordinal))
                    return Result(request, MaterialAssignStatus.UnknownLayer, "The layer list was out of date; try again.");
                if (layer.IsLocked) return Result(request, MaterialAssignStatus.Locked, "Unlock that layer in Rhino first.");
                return AssignToLayer(doc, plan, layer, request);
            }
            default:
                return Result(request, MaterialAssignStatus.Invalid, "Unknown target.");
        }
    }

    private MaterialAssignResult AssignToObjects(RhinoDoc doc, LibraryMaterialPlan plan, List<RhinoObject> objects, MaterialAssign request)
    {
        uint changed = 0;
        string name = plan.Name;
        uint undo = doc.BeginUndoRecord($"Apply material {plan.Name}");
        if (undo == 0) return Result(request, MaterialAssignStatus.Failed, "Enable Undo in Rhino before applying a material.");
        RenderMaterial? created = null;
        try
        {
            var rm = FindOrCreate(doc, plan, out created);
            name = rm.Name;
            foreach (var obj in objects)
            {
                var attrs = obj.Attributes.Duplicate();
                attrs.RenderMaterial = rm; // also sets MaterialSource = MaterialFromObject
                attrs.MaterialSource = ObjectMaterialSource.MaterialFromObject;
                if (doc.Objects.ModifyAttributes(obj, attrs, true)) changed++;
            }
        }
        finally
        {
            try
            {
                if (changed == 0 && created != null) doc.RenderMaterials.Remove(created);
            }
            finally { doc.EndUndoRecord(undo); }
        }
        doc.Views.Redraw();
        if (changed > 0 && changed < objects.Count)
            return Result(request, MaterialAssignStatus.Failed,
                $"Only {changed} of {objects.Count} objects changed. Undo in Rhino to revert them.", name, changed);
        return changed == 0
            ? Result(request, MaterialAssignStatus.Failed, "Rhino did not accept the change.")
            : Result(request, MaterialAssignStatus.Applied, $"Applied {name} to {changed} object{(changed == 1 ? "" : "s")}. Undo in Rhino.", name, changed);
    }

    private MaterialAssignResult AssignToLayer(RhinoDoc doc, LibraryMaterialPlan plan, Layer layer, MaterialAssign request)
    {
        string name = plan.Name;
        bool ok = false;
        uint undo = doc.BeginUndoRecord($"Apply material {plan.Name} to layer {layer.Name}");
        if (undo == 0) return Result(request, MaterialAssignStatus.Failed, "Enable Undo in Rhino before applying a material.");
        RenderMaterial? created = null;
        try
        {
            var rm = FindOrCreate(doc, plan, out created);
            name = rm.Name;
            layer.RenderMaterial = rm; // a table layer: Modify commits the change (undoably)
            ok = doc.Layers.Modify(layer, layer.Index, true);
        }
        finally
        {
            try
            {
                if (!ok && created != null) doc.RenderMaterials.Remove(created);
            }
            finally { doc.EndUndoRecord(undo); }
        }
        doc.Views.Redraw();
        if (!ok) return Result(request, MaterialAssignStatus.Failed, "Rhino did not accept the layer change.");
        uint users = 0;
        foreach (var obj in doc.Objects.FindByLayer(layer) ?? Array.Empty<RhinoObject>())
            if (obj.Attributes.MaterialSource == ObjectMaterialSource.MaterialFromLayer) users++;
        string tail = users == 0 ? " No objects on it use the layer material yet." : $" {users} object{(users == 1 ? " uses" : "s use")} it.";
        return Result(request, MaterialAssignStatus.Applied, $"Applied {name} to layer {layer.FullPath}.{tail} Undo in Rhino.", name, users);
    }

    /// <summary>Reuses a material made earlier from the same library entry, else creates it.</summary>
    private static RenderMaterial FindOrCreate(RhinoDoc doc, LibraryMaterialPlan plan, out RenderMaterial? created)
    {
        created = null;
        foreach (var existing in doc.RenderMaterials)
            if (existing != null && MaterialLibraryPlanner.NotesMatch(existing.Notes, plan.Marker)) return existing;

        var material = new Material { Name = plan.Name };
        material.ToPhysicallyBased();
        var pbr = material.PhysicallyBased;
        pbr.BaseColor = new Color4f(plan.BaseColor.R, plan.BaseColor.G, plan.BaseColor.B, 1f);
        pbr.Metallic = plan.Metallic;
        pbr.Roughness = plan.Roughness;
        pbr.Specular = plan.Specular;
        pbr.Opacity = plan.Opacity;
        pbr.OpacityIOR = plan.OpacityIor;
        pbr.OpacityRoughness = plan.OpacityRoughness;
        foreach (var t in plan.Textures)
        {
            var texture = new Texture { FileName = t.Path, Enabled = true };
            pbr.SetTexture(texture, t.Slot switch
            {
                LibraryTextureSlot.BaseColor => TextureType.PBR_BaseColor,
                LibraryTextureSlot.Roughness => TextureType.PBR_Roughness,
                _ => TextureType.Bump, // the PBR "Bump / Normal" slot; Rhino detects normal maps
            });
        }

        var rm = RenderMaterial.FromMaterial(material, doc);
        rm.BeginChange(RenderContent.ChangeContexts.Program);
        try
        {
            rm.Name = plan.Name;
            rm.Notes = plan.Notes;
            foreach (var t in plan.Textures)
            {
                var slot = t.Slot switch
                {
                    LibraryTextureSlot.BaseColor => RenderMaterial.StandardChildSlots.PbrBaseColor,
                    LibraryTextureSlot.Roughness => RenderMaterial.StandardChildSlots.PbrRoughness,
                    _ => RenderMaterial.StandardChildSlots.Bump,
                };
                var tex = rm.GetTextureFromUsage(slot);
                if (tex == null)
                {
                    Log.Info($"material '{plan.Name}': no texture in slot {slot}; it keeps Rhino's default mapping", commandLine: false);
                    continue;
                }
                // Real-world size in every unit system: WCS box projection, repeat per metre.
                tex.BeginChange(RenderContent.ChangeContexts.Program);
                tex.SetProjectionMode(TextureProjectionMode.WcsBox, RenderContent.ChangeContexts.Program);
                tex.SetRepeatLocked(false, RenderContent.ChangeContexts.Program);
                tex.SetRepeat(new Rhino.Geometry.Vector3d(t.RepeatPerMetreX, t.RepeatPerMetreY, 1.0), RenderContent.ChangeContexts.Program);
                tex.EndChange();
            }
        }
        finally { rm.EndChange(); }
        if (rm.TypeId != ContentUuids.PhysicallyBasedMaterialType)
            Log.Info($"material '{plan.Name}' was created as {rm.TypeName}, not a Physically Based material", commandLine: false);
        if (!doc.RenderMaterials.Add(rm)) throw new InvalidOperationException("Rhino did not add the material to the document.");
        created = rm;
        return rm;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Selected objects a material can go on: renderable geometry and block instances, not locked.</summary>
    private static List<RhinoObject> SelectedTargets(RhinoDoc doc)
    {
        var list = new List<RhinoObject>();
        foreach (var obj in doc.Objects.GetSelectedObjects(false, false))
        {
            if (obj == null || obj.IsDeleted || !IsRenderable(obj.ObjectType) || IsLocked(doc, obj)) continue;
            list.Add(obj);
        }
        return list;
    }

    private static bool IsRenderable(ObjectType t) =>
        t is ObjectType.Brep or ObjectType.Surface or ObjectType.Extrusion or ObjectType.Mesh or ObjectType.SubD or ObjectType.InstanceReference;

    private static bool IsLocked(RhinoDoc doc, RhinoObject obj)
    {
        if (obj.IsLocked) return true;
        var layer = obj.Attributes.LayerIndex >= 0 && obj.Attributes.LayerIndex < doc.Layers.Count ? doc.Layers[obj.Attributes.LayerIndex] : null;
        return layer != null && layer.IsLocked;
    }

    private static MaterialAssignResult Result(MaterialAssign request, MaterialAssignStatus status, string message, string materialName = "", uint count = 0) => new()
    {
        RequestId = request.RequestId,
        Status = status,
        Message = message,
        MaterialName = materialName,
        ObjectCount = count,
    };

    private static Vec3 ToVec(Rhinoscape.Protocol.Vector3d v) => new(v.X, v.Y, v.Z);
}
