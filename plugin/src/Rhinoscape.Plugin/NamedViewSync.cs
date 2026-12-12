using Rhino;
using Rhinoscape.Plugin.Core;
using Rhinoscape.Plugin.Core.NamedViews;
using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin;

/// <summary>
/// Connects <see cref="NamedViewSettingsService"/> (F10: app settings per named view) to one
/// Rhino document and to the session's pipe server. Server events arrive on pipe threads and are
/// marshalled to Rhino's UI thread; all document access happens there. Settings are written to
/// the document's data strings only when the app explicitly saves; the .3dm on disk is only
/// written when the user saves it in Rhino.
/// </summary>
internal sealed class NamedViewSync : INamedViewDocument
{
    private const double PollIntervalMs = 250;

    private readonly uint _docSerial;
    private readonly NamedViewSettingsService _service;
    private SceneServer? _server;
    private double _lastPollMs = double.NegativeInfinity;
    private bool _disposed;

    public NamedViewSync(uint docSerial)
    {
        _docSerial = docSerial;
        _service = new NamedViewSettingsService(this, Send, s => Log.Info("named views: " + s, commandLine: false));
    }

    /// <summary>Follows a (re)built bridge's server. The previous server, if any, is already disposed.</summary>
    public void Attach(SceneServer server)
    {
        _server = server;
        server.SessionStarted += id => OnUi(() => { if (_server == server) _service.SessionStarted(id); });
        server.SessionEnded += (id, _) => OnUi(() => _service.SessionEnded(id));
        server.ViewSettingsReceived += (id, m) => OnUi(() => { if (_server == server) _service.Handle(id, m); });
    }

    /// <summary>Called from the session tick on the UI thread; throttled.</summary>
    public void Tick(double nowMs)
    {
        if (_disposed || nowMs - _lastPollMs < PollIntervalMs) return;
        _lastPollMs = nowMs;
        try { _service.Poll(); }
        catch (Exception ex) { Log.Error("named view poll failed", ex); }
    }

    public void Dispose()
    {
        _disposed = true;
        _server = null;
    }

    private bool Send(Guid session, Message m) => _server?.SendViewSettings(session, m) ?? false;

    private void OnUi(Action a) => RhinoApp.InvokeOnUiThread(new Action(() =>
    {
        if (_disposed) return;
        try { a(); }
        catch (Exception ex) { Log.Error("named view settings failed", ex); }
    }));

    private RhinoDoc? Doc => RhinoDoc.FromRuntimeSerialNumber(_docSerial);

    // ------------------------------------------------------------------ INamedViewDocument

    public IReadOnlyList<NamedViewInfo> NamedViews()
    {
        var doc = Doc;
        if (doc == null) return Array.Empty<NamedViewInfo>();
        var table = doc.NamedViews;
        var list = new List<NamedViewInfo>(table.Count);
        for (int i = 0; i < table.Count; i++)
        {
            var vi = table[i];
            var vp = vi?.Viewport;
            if (vi == null || vp == null || string.IsNullOrEmpty(vi.Name)) continue;
            list.Add(new NamedViewInfo(vi.Name, vi.NamedViewId,
                new CameraPose(V(vp.CameraLocation), V(vp.CameraDirection), V(vp.CameraUp), vp.IsParallelProjection)));
        }
        return list;
    }

    public CameraPose? ActiveCamera()
    {
        var vp = Doc?.Views.ActiveView?.ActiveViewport;
        if (vp == null) return null;
        return new CameraPose(V(vp.CameraLocation), V(vp.CameraDirection), V(vp.CameraUp), vp.IsParallelProjection);
    }

    public string? ReadData(string entry)
    {
        var v = Doc?.Strings.GetValue(ViewSettingsFormat.Section, entry);
        return string.IsNullOrEmpty(v) ? null : v;
    }

    public void WriteData(string entry, string value)
    {
        var doc = Doc ?? throw new InvalidOperationException("The document is closed.");
        doc.Strings.SetString(ViewSettingsFormat.Section, entry, value);
    }

    public void DeleteData(string entry)
    {
        // Never pass null: StringTable.Delete(section, null) would delete the whole section.
        if (string.IsNullOrEmpty(entry)) return;
        Doc?.Strings.Delete(ViewSettingsFormat.Section, entry);
    }

    private static Vec3 V(Rhino.Geometry.Point3d p) => new(p.X, p.Y, p.Z);
    private static Vec3 V(Rhino.Geometry.Vector3d v) => new(v.X, v.Y, v.Z);
}
