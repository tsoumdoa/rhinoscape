using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.DocObjects.Tables;
using Rhinoscape.Plugin.Core;
using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin;

/// <summary>
/// Live sync of one document: owns the ChangeQueue, the scene store, the pipe server and the
/// app process. Flush is driven from RhinoApp.Idle; each flush becomes one protocol delta.
/// Everything here runs on Rhino's UI thread except the server's own callbacks.
/// </summary>
internal sealed class Session : IDisposable
{
    private const string DocStringSection = "rhinoscape";
    private const string DocStringDocumentId = "DocumentId";
    private static readonly Dictionary<uint, Session> Sessions = new();

    private const int MaxConsecutiveRebuilds = 3;

    private readonly Guid _pluginId;
    private readonly LoggingSceneSink _log = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    // Rebuilt together (unit change, translation failure): never mix a queue with another store.
    private SceneStore _store = null!;
    private ProtocolBridge? _bridge;
    private RhinoscapeChangeQueue? _queue;
    private FlushThrottle _throttle = new();
    private Process? _app;
    private bool _layersDirty = true;
    private bool _cameraDirty = true;
    private bool _inFlush;
    private bool _disposed;
    private NamedViewSync? _namedViews;
    private MaterialLibraryLink? _materials;
    private readonly HashSet<Guid> _materialEdits = new();
    private readonly HashSet<Guid> _materialLayers = new();
    private int _consecutiveRebuilds;
    private long _rebuilds;
    private double _lastCameraMs = double.NegativeInfinity;
    private long _flushes;
    private double _lastFlushMs, _maxFlushMs, _firstFlushMs = -1;

    private Session(Guid pluginId, RhinoDoc doc)
    {
        _pluginId = pluginId;
        DocSerial = doc.RuntimeSerialNumber;
        DocName = string.IsNullOrEmpty(doc.Name) ? "(untitled)" : doc.Name;
        DocumentId = GetOrCreateDocumentId(doc);
        PipeName = $"rhinoscape-{Process.GetCurrentProcess().Id}-{doc.RuntimeSerialNumber}";
    }

    public uint DocSerial { get; }
    public string DocName { get; }
    public Guid DocumentId { get; }
    public string PipeName { get; }
    public AppLocation? App { get; private set; }

    public static Session? Find(uint docSerial) => Sessions.TryGetValue(docSerial, out var s) ? s : null;
    public static IReadOnlyCollection<Session> All => Sessions.Values;

    public static Session Open(Guid pluginId, RhinoDoc doc)
    {
        if (Sessions.TryGetValue(doc.RuntimeSerialNumber, out var existing)) return existing;
        var s = new Session(pluginId, doc);
        s.Build(doc, "opened");
        s.Hook();
        Sessions[doc.RuntimeSerialNumber] = s;
        foreach (var line in s.StatusLines()) Log.Info(line);
        return s;
    }

    public static void CloseAll(string reason)
    {
        foreach (var s in Sessions.Values.ToList()) s.Close(reason);
    }

    /// <summary>
    /// The .3dm's stable id: stored in the document's string table (saved with the file); for a
    /// saved but untagged file it is derived from the path, so reopening without saving keeps it.
    /// </summary>
    private static Guid GetOrCreateDocumentId(RhinoDoc doc)
    {
        var stored = doc.Strings.GetValue(DocStringSection, DocStringDocumentId);
        var id = DocumentIds.Resolve(stored, doc.Path);
        if (!Guid.TryParse(stored, out var s) || s != id)
            doc.Strings.SetString(DocStringSection, DocStringDocumentId, id.ToString("D"));
        return id;
    }

    /// <summary>
    /// Creates store + ChangeQueue, translates the whole document, commits it, and only then
    /// starts the pipe server, so the first snapshot an app can receive is complete.
    /// </summary>
    private void Build(RhinoDoc doc, string reason)
    {
        var view = doc.Views.ActiveView ?? doc.Views.FirstOrDefault()
            ?? throw new InvalidOperationException("The document has no view to seed the ChangeQueue with.");
        var attributes = view.ActiveViewport.DisplayMode?.DisplayAttributes
            ?? DisplayModeDescription.GetDisplayMode(DisplayModeDescription.ShadedId)?.DisplayAttributes
            ?? throw new InvalidOperationException("No display attributes available.");

        var sw = Stopwatch.StartNew();
        var store = new SceneStore(RhinoConvert.MetresPerUnit(doc));
        var throttle = new FlushThrottle(minIntervalMs: 50, pollIntervalMs: 500);
        var queue = new RhinoscapeChangeQueue(_pluginId, DocSerial, new ViewInfo(view.ActiveViewport), attributes, store, throttle.MarkDirty);
        queue.CreateWorld(); // must run on the main thread (RhinoCycles does the same)
        queue.Flush();
        throttle.Flushed(_clock.Elapsed.TotalMilliseconds);
        if (queue.Failed)
        {
            queue.Dispose();
            throw new InvalidOperationException("translating the document failed: " + queue.FailureReason);
        }
        store.SetLayers(RhinoConvert.Layers(doc));
        DocumentLights.Refresh(doc, store);
        var vp = doc.Views.ActiveView?.ActiveViewport;
        if (vp != null) store.SetCamera(CameraMath.ToCamera(RhinoConvert.Camera(vp), store.MetresPerUnit));
        store.SetSection(vp != null ? queue.SectionFor(vp.Id) : null);
        store.Commit(_log); // complete scene, before any app can connect

        var bridge = new ProtocolBridge(store, PipeName, new SceneServerOptions
        {
            DocumentId = DocumentId,
            DocumentName = DocName,
            RhinoVersion = RhinoApp.Version.ToString(),
            UnitScaleToMetres = store.MetresPerUnit,
            Log = s => Log.Info("server: " + s, commandLine: false),
        })
        { Observer = _log };
        bridge.Server.SessionStarted += id => OnUi($"app connected (session {id:N})");
        bridge.Server.SessionEnded += (id, info) => OnUi($"app disconnected (session {id:N}): {info}");
        bridge.Faulted += (id, why, e) => OnUi($"session {id:N} faulted ({why}); the app reconnects into a fresh snapshot");
        (_namedViews ??= new NamedViewSync(DocSerial)).Attach(bridge.Server); // F10, before Start so the first session is seen
        (_materials ??= new MaterialLibraryLink(DocSerial, () => _store, () => _bridge?.Server,
            () => (App ?? RhinoscapePlugIn.Instance?.LocateApp())?.Path)).Attach(bridge.Server); // F8, before Start

        (_store, _queue, _throttle, _bridge) = (store, queue, throttle, bridge);
        _layersDirty = false;
        _cameraDirty = false;
        bridge.Start();
        Log.Info($"scene built ({reason}) for '{DocName}' (doc {DocSerial}, id {DocumentId}), {store.MetresPerUnit} m/unit, {sw.ElapsedMilliseconds} ms; serving \\\\.\\pipe\\{PipeName}");
    }

    /// <summary>
    /// Throws away store, queue and server, and builds them again. The app's connection is
    /// dropped without Goodbye, so it reconnects into a new session with a fresh snapshot
    /// (and the new UnitScaleToMetres).
    /// </summary>
    private void Rebuild(RhinoDoc doc, string reason)
    {
        Log.Info("rebuilding the scene: " + reason);
        _rebuilds++;
        _bridge?.Dispose(); // aborts the connection and stops accepting
        _bridge = null;
        _queue?.Dispose();
        _queue = null;
        if (++_consecutiveRebuilds > MaxConsecutiveRebuilds)
        {
            Log.Error($"giving up after {MaxConsecutiveRebuilds} rebuilds in a row; run RhinoscapeOpen to retry");
            Close("translation keeps failing");
            return;
        }
        try { Build(doc, reason); }
        catch (Exception ex)
        {
            Log.Error("rebuild failed", ex);
            Close("rebuild failed");
        }
    }

    private void Hook()
    {
        RhinoApp.Idle += OnIdle;
        RhinoDoc.LayerTableEvent += OnLayerTable;
        RhinoDoc.ModifyObjectAttributes += OnObjectAttributes;
        RhinoDoc.CloseDocument += OnCloseDocument;
        RhinoView.Modified += OnViewModified;
        RhinoView.SetActive += OnViewModified;
    }

    // ------------------------------------------------------------------ app process

    /// <summary>Launches the app with --pipe, or focuses it if this session already started one that is still running.</summary>
    public void LaunchOrFocusApp(AppLocation app)
    {
        App = app;
        if (_app is { HasExited: false })
        {
            Focus(_app);
            Log.Info($"app already running (pid {_app.Id}); focused");
            return;
        }
        if (!app.Found)
        {
            Log.Info($"app not found; tried: {string.Join("; ", app.Tried)}. Start it yourself with --pipe {PipeName}");
            return;
        }
        var psi = new ProcessStartInfo(app.Path!, $"--pipe {PipeName}")
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(app.Path!) ?? "",
        };
        _app = Process.Start(psi);
        Log.Info($"launched app (pid {_app?.Id}): {app.Path} --pipe {PipeName} [{app.Source}]");
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private static void Focus(Process p)
    {
        try
        {
            p.Refresh();
            var h = p.MainWindowHandle;
            if (h == IntPtr.Zero) return;
            ShowWindow(h, 9 /* SW_RESTORE */);
            SetForegroundWindow(h);
        }
        catch (Exception ex) { Log.Error("could not focus the app", ex); }
    }

    // ------------------------------------------------------------------ lifetime

    /// <summary>Sends Goodbye to the app (if connected), stops the pipe server and the queue.</summary>
    public void Close(string reason)
    {
        if (_disposed) return;
        _disposed = true;
        RhinoApp.Idle -= OnIdle;
        RhinoDoc.LayerTableEvent -= OnLayerTable;
        RhinoDoc.ModifyObjectAttributes -= OnObjectAttributes;
        RhinoDoc.CloseDocument -= OnCloseDocument;
        RhinoView.Modified -= OnViewModified;
        RhinoView.SetActive -= OnViewModified;
        var bridge = _bridge;
        if (bridge != null)
        {
            try
            {
                // StopAsync uses ConfigureAwait(false) throughout, so a bounded wait on the UI thread is safe.
                if (!Task.Run(() => bridge.StopAsync(reason)).Wait(TimeSpan.FromSeconds(3)))
                    Log.Info("pipe server did not stop within 3 s");
            }
            catch (Exception ex) { Log.Error("stopping the pipe server failed", ex); }
            bridge.Dispose();
        }
        _bridge = null;
        _queue?.Dispose();
        _queue = null;
        _namedViews?.Dispose();
        _materials?.Dispose();
        Sessions.Remove(DocSerial);
        Log.Info($"session closed for '{DocName}' (doc {DocSerial}): {reason}");
    }

    public void Dispose() => Close("disposed");

    private static void OnUi(string message) => RhinoApp.InvokeOnUiThread(new Action(() => Log.Info(message)));

    private void OnCloseDocument(object? sender, DocumentEventArgs e)
    {
        if (e.DocumentSerialNumber == DocSerial) Close("document closed");
    }

    private void OnLayerTable(object? sender, LayerTableEventArgs e)
    {
        if (e.Document?.RuntimeSerialNumber != DocSerial) return;
        _layersDirty = true;
        if (e.NewState is { } layer && e.OldState is { } old &&
            (old.RenderMaterialIndex != layer.RenderMaterialIndex || old.RenderMaterial?.Id != layer.RenderMaterial?.Id))
            _materialLayers.Add(layer.Id);
    }

    private void OnObjectAttributes(object? sender, RhinoModifyObjectAttributesEventArgs e)
    {
        if (e.Document?.RuntimeSerialNumber == DocSerial && e.RhinoObject is { } obj)
            _materialEdits.Add(obj.Id);
    }

    private void RefreshMaterialEdits(RhinoDoc doc)
    {
        foreach (var id in _materialLayers)
        {
            var layer = doc.Layers.FindId(id);
            if (layer == null || layer.IsDeleted) continue;
            foreach (var obj in doc.Objects.FindByLayer(layer) ?? Array.Empty<RhinoObject>())
                if (obj.Attributes.MaterialSource == ObjectMaterialSource.MaterialFromLayer)
                    _materialEdits.Add(obj.Id);
        }
        _materialLayers.Clear();
        if (_materialEdits.Count == 0) return;
        var bindings = new Dictionary<Guid, uint>();
        var translated = new Dictionary<Guid, uint>();
        foreach (var id in _materialEdits)
        {
            var obj = doc.Objects.FindId(id);
            if (obj == null || obj.IsDeleted) continue;
            var material = obj.GetRenderMaterial(true);
            var materialId = material?.Id ?? Guid.Empty;
            if (!translated.TryGetValue(materialId, out var key))
            {
                key = _store.ResolveMaterialKey(material?.RenderHash ?? 0, RhinoConvert.Material(material, _store.MetresPerUnit));
                translated[materialId] = key;
            }
            bindings[id] = key;
        }
        _materialEdits.Clear();
        _store.RefreshObjectMaterials(bindings);
    }

    private void OnViewModified(object? sender, ViewEventArgs e)
    {
        _cameraDirty = true;
        // Idle does not fire while the user drags the camera, so push camera-only batches
        // from here, throttled to ~30 Hz.
        double now = _clock.Elapsed.TotalMilliseconds;
        if (now - _lastCameraMs >= 33) Tick(flushQueue: false);
    }

    private void OnIdle(object? sender, EventArgs e) => Tick(flushQueue: true);

    // ------------------------------------------------------------------ sync

    /// <summary>Flushes the queue (throttled), refreshes layers and camera, commits one delta.</summary>
    public void Tick(bool flushQueue, bool force = false)
    {
        if (_queue == null || _bridge == null || _inFlush || _disposed) return;
        var doc = RhinoDoc.FromRuntimeSerialNumber(DocSerial);
        if (doc == null) return;
        _inFlush = true;
        string? rebuild = null;
        try
        {
            // Model units changed (with or without scaling): every transform and the session's
            // UnitScaleToMetres change, so start over.
            double scale = RhinoConvert.MetresPerUnit(doc);
            if (Math.Abs(scale - _store.MetresPerUnit) > 1e-12 * Math.Max(scale, _store.MetresPerUnit))
            {
                rebuild = $"model units changed ({_store.MetresPerUnit} -> {scale} m/unit)";
                return;
            }

            double now = _clock.Elapsed.TotalMilliseconds;
            if (flushQueue && (force || _throttle.ShouldFlush(now)))
            {
                var sw = Stopwatch.StartNew();
                _queue.Flush();
                _throttle.Flushed(now);
                _flushes++;
                _lastFlushMs = sw.Elapsed.TotalMilliseconds;
                _maxFlushMs = Math.Max(_maxFlushMs, _lastFlushMs);
                if (_firstFlushMs < 0) _firstFlushMs = _lastFlushMs;
                if (_queue.Failed)
                {
                    // The store may hold half a flush (removals without the adds): never commit it.
                    rebuild = "translation failed: " + _queue.FailureReason;
                    return;
                }
                if (_queue.ViewChanged) { _cameraDirty = true; _queue.ViewChanged = false; }
                DocumentLights.Refresh(doc, _store);
                RefreshMaterialEdits(doc);
            }
            if (_layersDirty)
            {
                _store.SetLayers(RhinoConvert.Layers(doc));
                _layersDirty = false;
            }
            // Camera: on view events, plus a cheap poll (programmatic camera changes and
            // active-view switches do not always raise RhinoView.Modified).
            if (_cameraDirty || force || now - _lastCameraMs >= 200)
            {
                var vp = doc.Views.ActiveView?.ActiveViewport;
                if (vp != null) _store.SetCamera(CameraMath.ToCamera(RhinoConvert.Camera(vp), _store.MetresPerUnit));
                _cameraDirty = false;
                _lastCameraMs = now;
            }
            // Section follows the active viewport (cheap; SetSection ignores an unchanged plane).
            var activeVp = doc.Views.ActiveView?.ActiveViewport;
            _store.SetSection(activeVp != null ? _queue.SectionFor(activeVp.Id) : null);
            _bridge.Commit();
            _consecutiveRebuilds = 0;
            _namedViews?.Tick(now);
        }
        catch (Exception ex)
        {
            Log.Error("sync tick failed", ex);
            rebuild = "sync failed: " + ex.Message;
        }
        finally
        {
            _inFlush = false;
            if (rebuild != null) Rebuild(doc, rebuild);
        }
    }

    /// <summary>Replays the committed scene (what a reconnecting app receives) into a sink.</summary>
    public void WriteCommittedSnapshot(Core.ISceneSink sink) => _store.WriteCommittedSnapshot(sink);

    public IEnumerable<string> StatusLines()
    {
        var st = _store.Stats;
        yield return $"document '{DocName}' (serial {DocSerial}, id {DocumentId}), {_store.MetresPerUnit} m per model unit";
        yield return $"scene: {st.Instances} instances, {st.Meshes} unique meshes, {st.Triangles} triangles, {st.MeshBytes / (1024.0 * 1024.0):0.0} MiB mesh data, {st.Materials} materials, {st.Layers} layers, {st.PendingInstances} instances waiting for a mesh";
        yield return $"flushes: {_flushes} (first {_firstFlushMs:0.0} ms, last {_lastFlushMs:0.0} ms, max {_maxFlushMs:0.0} ms), batches committed: {st.BatchesEmitted}, rebuilds: {_rebuilds}";
        yield return "last batch: " + _log.LastSummary;
        if (_queue != null)
            yield return "ChangeQueue callbacks: " + string.Join(", ", _queue.CallCounts.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}"));
        var sender = _bridge?.Server.Sender;
        yield return sender == null
            ? $"pipe \\\\.\\pipe\\{PipeName}: no app connected"
            : $"pipe \\\\.\\pipe\\{PipeName}: session {sender.SessionId:N}, revision {sender.Revision}, acked {sender.LastAcknowledged}, snapshots {sender.SnapshotsSent}, deltas {sender.DeltasSent}, live mesh maps {sender.LiveMeshMapCount}";
        yield return _app == null ? "app process: not launched" : _app.HasExited ? $"app process: exited ({_app.ExitCode})" : $"app process: pid {_app.Id}";
        yield return App is { Found: true } ? $"app: {App.Path} ({App.Source})" : "app: not found (tried " + string.Join("; ", App?.Tried ?? Array.Empty<string>()) + ")";
        if (_materials != null) yield return _materials.LibraryStatus();
        yield return "log: " + Log.FilePath;
    }
}
