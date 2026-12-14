using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Scene;
using Rhinoscape.App.Sync;

namespace Rhinoscape.App.Rendering;

/// <summary>
/// Owns the UI side of one core session. Protocol commits run on the pipe
/// thread and share a scene lock with UI edits. A ~30 fps tick
/// coalesces pending edits (camera, environment, look, restarts) and pulls the
/// newest display frame into one of two WriteableBitmaps (double-buffered so
/// the Image always gets a new Source and never shows a half-written bitmap).
/// </summary>
public sealed class RenderController : IRenderHost, IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan MotionInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan ResizeQuiet = TimeSpan.FromMilliseconds(200);

    private readonly CoreSession _session;
    private readonly CoreSceneSink _sink;
    private CameraData? _demoCamera;
    private readonly ProtocolSceneSink? _remote;
    private readonly object _sceneLock = new();
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _resizeDebounce;

    private ulong _revision;
    private long _commitCount;
    private volatile bool _hasScene;
    private EnvironmentData? _environment;
    private double? _aspect;
    // The frame shape each picture was rendered for: the render in progress,
    // the path-traced bitmap, and whichever bitmap was published last.
    private double? _startedAspect, _frontAspect, _shownAspect;
    // Frames the render thread delivered, as opposed to a look change re-applied
    // to the retained picture, and that count when the current render started.
    private long _renderFrames, _framesAtStart;
    private int _lookThread;
    private CameraData? _pendingCamera;
    private readonly NavigationCache _navigation;
    private readonly ShadedPreview _shading = new();
    private WriteableBitmap? _shadedFront, _shadedBack;
    private long _lastMotion, _motionVersion, _startedVersion, _displayedVersion, _drawingVersion;
    private bool _drawing, _renderPaused;
    private CameraData? _previousRhinoCamera;
    private sealed record RhinoView(CameraData Camera, double? Aspect);
    private volatile RhinoView? _rhinoView;
    private (EnvironmentData Light, bool FollowSun)? _pendingEnvironment;
    private string? _pendingGhost;
    public void SetGhost(string? path) => _pendingGhost = path ?? "";
    private LookData? _pendingLook;
    private volatile bool _restartPending;
    private RenderParams _options = new(ViewMode.Photo, 256, 1.0);
    private Size _viewport;
    internal Size? BenchmarkViewport { get; set; }
    private bool _exporting;
    private string? _renderError;

    private WriteableBitmap? _front, _back;
    private long _lastCounter = -1;
    private long _snapshot, _displayedSnapshot = -1;
    private int _framePosted;
    private volatile bool _disposed;

    public event Action<IImage, rs_frame_info>? FrameUpdated;

    /// <summary>Raised when a core call fails; the message is user-facing.</summary>
    public event Action<string>? Error;
    public event Action<string?>? RenderErrorChanged;

    private volatile SessionInfo _info;
    private int _infoStale; // set by commits (any thread), consumed on the UI tick
    public SessionInfo SessionInfo => _info;
    public CoreSession Session => _session;
    public ISceneSink Sink => _sink;
    public ulong Revision => Volatile.Read(ref _revision);

    /// <summary>The protocol sink when connected to Rhino (null in demo mode).</summary>
    public ProtocolSceneSink? Remote => _remote;

    private RenderController(CoreSession session, OrbitCamera? orbit, bool remote,
                             Func<ISceneSink, ISceneSink>? wrapRemoteTarget = null, bool demoBackdrop = true)
    {
        _session = session;
        _info = session.GetInfo();
        _navigation = new NavigationCache(remote || !demoBackdrop ? null : DemoScene.GroundMeshId);
        _sink = new CoreSceneSink(session) { Navigation = _navigation };
        // Commits happen on the UI thread (demo, presets) or the pipe thread (protocol).
        _sink.Committed += rev =>
        {
            // Don't query the session (or enumerate devices for a CPU-fallback
            // message) on the pipe thread for every commit; the UI tick refreshes it.
            Volatile.Write(ref _infoStale, 1);
            Volatile.Write(ref _revision, rev);
            Interlocked.Increment(ref _commitCount);
            if (!_hasScene) { _hasScene = true; _restartPending = true; }
        };
        _demoCamera = orbit?.ToCameraData();
        if (remote)
        {
            _remote = new ProtocolSceneSink(wrapRemoteTarget?.Invoke(_sink) ?? _sink, _sceneLock)
            {
                EnvironmentProvider = () => _environment ?? Look.Presets.Default.Environment(Look.Presets.Default.DefaultHour),
            };
            _remote.Committed += (_, _) =>
                _rhinoView = _remote.LatestRemoteCamera is { } view ? new(view, _remote.FrustumAspect) : null;
            _remote.Committing += (_, _, snapshot) =>
            {
                // Reconnects may reuse a revision. Ignore the pre-snapshot bitmap even in that case.
                if (snapshot)
                {
                    Interlocked.Increment(ref _snapshot);
                    Interlocked.Exchange(ref _lastCounter, _session.FrameCounter);
                }
                if (!_remote.CameraLocked)
                {
                    ApplyAspect(_remote.FrustumAspect);
                    if (!snapshot && _remote.AppliedCamera != _previousRhinoCamera)
                    {
                        // Stop automatic path-tracing restarts on every Rhino camera commit.
                        PauseRender();
                        MarkMotion();
                    }
                    _previousRhinoCamera = _remote.AppliedCamera;
                }
            };
        }
        _session.FrameAvailable += OnFrameAvailable;
        _tick = new DispatcherTimer(TickInterval, DispatcherPriority.Render, (_, _) => Tick());
        _resizeDebounce = new DispatcherTimer { Interval = ResizeQuiet };
        _resizeDebounce.Tick += (_, _) => { _resizeDebounce.Stop(); _restartPending = true; };
        _tick.Start();
    }

    /// <summary>A controller fed by the protocol: hand <see cref="Remote"/> to a SceneClient.</summary>
    /// <param name="wrapRemoteTarget">Optional decorator between the protocol sink and the core (e.g. a <see cref="SceneRecorder"/>).</param>
    public static RenderController CreateConnected(CoreSession session, Func<ISceneSink, ISceneSink>? wrapRemoteTarget = null) =>
        new(session, null, remote: true, wrapRemoteTarget);

    /// <summary>
    /// A controller on a saved scene, navigated freely like the demo. The file's camera is the
    /// starting camera and its viewport aspect frames the view as Rhino's would. Lamps and
    /// ground from the file's environment are kept under whichever sky the user picks.
    /// </summary>
    public static RenderController CreateFromScene(CoreSession session, SceneSnapshot scene, EnvironmentData environment, LookData look)
    {
        var orbit = new OrbitCamera();
        var c = new RenderController(session, orbit, remote: false, demoBackdrop: false);
        c._documentEnvironment = scene.Environment;
        c._environment = environment;
        c._aspect = scene.Aspect;
        SceneFile.Replay(scene, c._sink, camera: false);
        c._sink.SetEnvironment(SceneFile.WithDocumentLighting(environment, scene.Environment));
        var camera = SceneFile.StartCamera(scene, orbit.ToCameraData(), 16.0 / 9);
        c._sink.SetCamera(camera);
        c._demoCamera = camera;
        session.SetLook(look.ToNative());
        c._sink.Commit(++c._revision);
        return c;
    }

    private EnvironmentData? _documentEnvironment;

    /// <summary>A controller with the built-in demo scene and an orbit camera.</summary>
    public static RenderController CreateDemo(CoreSession session, EnvironmentData environment, LookData look)
    {
        var orbit = new OrbitCamera();
        var c = new RenderController(session, orbit, remote: false);
        c._environment = environment;
        DemoScene.Build(c._sink, orbit.ToCameraData(), environment);
        session.SetLook(look.ToNative());
        c._sink.Commit(++c._revision);
        return c;
    }

    // ---- IRenderHost ----

    public void SetEnvironment(EnvironmentData environment, bool followRhinoSun = false)
    {
        // Before the first snapshot the pipe must already know the selected light.
        if (_remote != null && !_hasScene && Monitor.TryEnter(_sceneLock))
        {
            try
            {
                if (!_hasScene)
                {
                    _environment = environment;
                    _remote.FollowRhinoSun = followRhinoSun;
                    _pendingEnvironment = null;
                    return;
                }
            }
            finally { Monitor.Exit(_sceneLock); }
        }
        _pendingEnvironment = (environment, followRhinoSun);
    }

    // Copy one complete committed view, including the frame shape. Keep Free
    // active so the next camera-only delta cannot move the local camera.
    public bool MatchRhinoView()
    {
        if (_exporting || _remote is not { CameraLocked: true, NeedsSnapshot: false } || _rhinoView is not { } view)
            return false;
        ApplyAspect(view.Aspect);
        _pendingCamera = view.Camera;
        MarkMotion();
        return true;
    }

    public void SetCameraLocked(bool locked)
    {
        if (_remote is null) return; // demo: the view model already blocks navigation
        if (_remote.CameraLocked == locked) return;
        _remote.CameraLocked = locked;

        // Rejoining sync discards uncommitted local movement and catches up with Rhino.
        if (!locked)
        {
            ApplyAspect(_remote.FrustumAspect);
            _pendingCamera = _remote.LatestRemoteCamera;
            if (_pendingCamera != null) MarkMotion();
        }
    }

    private void ApplyAspect(double? aspect)
    {
        if (_aspect == aspect) return;
        _aspect = aspect;
        _restartPending = true;
    }

    public void SetLook(LookData look) => _pendingLook = look;

    public void SetRenderOptions(RenderParams options)
    {
        if (options == _options) return;
        _options = options;
        _restartPending = true;
    }

    public void SetViewportSize(double width, double height)
    {
        var size = new Size(width, height);
        if (size == _viewport) return;
        bool first = _viewport == default;
        _viewport = size;
        if (first) { _restartPending = true; return; }
        _resizeDebounce.Stop();
        _resizeDebounce.Start();
    }

    public void Navigate(NavigateKind kind, double dx, double dy, double viewHeight)
    {
        if (Camera is not { } camera) return;
        camera = camera with { NearClip = 0, FarClip = 0 };
        double k = Math.PI / Math.Max(200, viewHeight);
        SetLocalCamera(kind switch
        {
            NavigateKind.Pan => ViewCamera.Pan(camera, dx, dy, viewHeight),
            NavigateKind.Zoom => ViewCamera.Zoom(camera, dy),
            NavigateKind.Orbit => ViewCamera.Turn(camera, dx * k, ViewCamera.Pitch(camera) - dy * k * 180 / Math.PI, true),
            _ => ViewCamera.Turn(camera, dx * k, ViewCamera.Pitch(camera) - dy * k * 180 / Math.PI)
        });
    }

    public double? GroundHeight(Vec3 eye)
    {
        var scene = _navigation.Current;
        var hit = scene.GroundHeight(eye);
        if (_options.Mode != ViewMode.Photo || !_options.Flags.HasFlag(RenderFlags.Ground) ||
            _remote?.AppliedEnvironment is not { GroundMode: > 0 } env || scene.Extents is not { } bounds)
            return hit;

        // Match the finite document ground generated by Cycles in sync_room.
        var size = bounds.Max - bounds.Min;
        double radius = 8 * Math.Max(1, Math.Max(size.X, Math.Max(size.Y, size.Z)));
        double z = env.GroundMode == 2 ? bounds.Min.Z - .0001 : env.GroundElevation;
        if (Math.Abs(eye.X - bounds.Centre.X) > radius || Math.Abs(eye.Y - bounds.Centre.Y) > radius ||
            z > eye.Z || hit >= z) return hit;
        return z;
    }
    public Bounds3? Extents => _navigation.Current.Extents;
    public Bounds3? Pick(double x, double y) => Camera is { } c ? _navigation.Current.Pick(c, x, y) : null;
    public double Aspect => _aspect ?? (_viewport.Height > 0 ? _viewport.Width / _viewport.Height : 1);
    /// <summary>The frame shape of the picture on screen. Rhino's newer shape
    /// applies once a picture rendered for it is shown.</summary>
    public double? FrameAspect => _shownAspect;

    // The core renders whole pixels, so the frame must fit the raster's shape,
    // not the pane's: at a low preview scale the two differ by a visible row.
    private static double Overscan(double? aspect, uint width, uint height) =>
        ViewCamera.Overscan(aspect, (double)width / height);

    // Called under the scene lock. The preview fills its pane, so widen the core
    // camera until Rhino's frame fits. A scale of 1 renders that frame alone.
    private void SetOverscan(double scale)
    {
        if (!_sink.SetOverscan(scale)) return;
        PauseRender();
        _sink.Commit(_remote is null ? Volatile.Read(ref _revision) + 1 : Volatile.Read(ref _revision));
    }
    public CameraData? Camera => _pendingCamera ?? _remote?.AppliedCamera ?? _demoCamera;

    public void SetLocalCamera(CameraData camera)
    {
        if (_exporting || _remote is { CameraLocked: false } || camera == Camera) return;
        _pendingCamera = camera;
        MarkMotion();
    }

    // Called under the scene lock. Keep the core inactive between camera
    // changes, including when incoming edits cause a native scene commit.
    private void PauseRender()
    {
        if (_renderPaused) return;
        _session.CancelRender();
        _renderPaused = true;
    }

    private void MarkMotion()
    {
        Interlocked.Exchange(ref _lastMotion, Environment.TickCount64);
        Interlocked.Increment(ref _motionVersion);
    }

    // ---- tick ----

    private void OnFrameAvailable(rs_frame_info _)
    {
        if (_disposed) return;
        // A look change calls back on the thread that set it, with the picture the
        // core already had. Only the render thread brings a new one.
        if (Environment.CurrentManagedThreadId != Volatile.Read(ref _lookThread)) Interlocked.Increment(ref _renderFrames);
        if (Interlocked.Exchange(ref _framePosted, 1) == 0)
            Dispatcher.UIThread.Post(OnFrameReady, DispatcherPriority.Render);
    }

    private void OnFrameReady()
    {
        Volatile.Write(ref _framePosted, 0);
        if (_disposed) return;
        try
        {
            PumpFrame();
        }
        catch (CoreException ex)
        {
            Error?.Invoke(ex.Message);
        }
    }

    private void Tick()
    {
        try
        {
            if (Interlocked.Exchange(ref _infoStale, 0) != 0) _info = _session.GetInfo();
            if (!_exporting)
            {
                ApplyPending();
                var error = _session.GetRenderError();
                if (error != _renderError)
                {
                    _renderError = error;
                    RenderErrorChanged?.Invoke(error);
                }
            }
            PumpFrame();
        }
        catch (CoreException ex)
        {
            Error?.Invoke(ex.Message);
        }
    }

    private void ApplyPending(bool restart = true)
    {
        long version = Interlocked.Read(ref _motionVersion);
        if (_startedVersion != version)
        {
            _restartPending = true;
            if (restart)
            {
                _tick.Interval = MotionInterval;
                RequestShading(version);
                if (!_renderPaused && Monitor.TryEnter(_sceneLock))
                {
                    try { PauseRender(); }
                    finally { Monitor.Exit(_sceneLock); }
                }
                if (Environment.TickCount64 - Interlocked.Read(ref _lastMotion) < 180) return;
            }
        }
        if (_hasScene && (_pendingCamera != null || _pendingEnvironment != null || _pendingGhost != null))
        {
            CommitPendingScene(_restartPending || !restart);
            if (_pendingCamera != null) return;
        }
        if (_pendingLook is { } look)
        {
            Volatile.Write(ref _lookThread, Environment.CurrentManagedThreadId);
            try { _session.SetLook(look.ToNative()); } // fires the frame callback (API 0.2), so the pump re-reads
            finally { Volatile.Write(ref _lookThread, 0); }
            _pendingLook = null;
        }
        if (restart && _restartPending && _hasScene && _viewport.Width >= 1 && _viewport.Height >= 1
            && Monitor.TryEnter(_sceneLock))
        {
            try
            {
                if (_remote is { NeedsSnapshot: true }) return;
                if (version != _motionVersion) return;
                _restartPending = false;
                var viewport = BenchmarkViewport ?? _viewport;
                var (w, h) = RenderSize(viewport.Width, viewport.Height, _options.ResolutionScale);
                _startedAspect = _aspect;
                SetOverscan(Overscan(_aspect, w, h));
                long before = Start(w, h, _options.MaxSamples, RenderFlags.Preview);
                // Local poses reuse Rhino's revision. Drain the prior pose even in that case.
                Interlocked.Exchange(ref _lastCounter, before);
                _startedVersion = version;
                _tick.Interval = TickInterval;
            }
            finally { Monitor.Exit(_sceneLock); }
        }
    }

    /// <summary>
    /// UI-originated scene edits (camera, environment). Never blocks the UI on a
    /// protocol batch: if the pipe thread holds the scene, try again next tick.
    /// While a requested snapshot is outstanding nothing is committed, so the
    /// view never shows a scene the core rejected.
    /// </summary>
    private void CommitPendingScene(bool restarting)
    {
        if (_remote is { NeedsSnapshot: true }) return;
        if (!Monitor.TryEnter(_sceneLock)) return;
        try
        {
            if (_pendingGhost is { } path)
            {
                _remote?.ApplyGhost(path);
                _pendingGhost = null;
            }
            if (_pendingCamera is { } cam)
            {
                if (_remote is { CameraLocked: false })
                {
                    cam = _remote.LatestRemoteCamera ?? cam;
                    ApplyAspect(_remote.FrustumAspect);
                }
                if (_remote is null) _demoCamera = cam;
                _sink.SetCamera(cam);
                _remote?.NoteAppliedCamera(cam);
                _pendingCamera = null;
            }
            if (_pendingEnvironment is { } env)
            {
                _environment = env.Light;
                if (_remote == null) _sink.SetEnvironment(SceneFile.WithDocumentLighting(env.Light, _documentEnvironment));
                else
                {
                    _remote.FollowRhinoSun = env.FollowSun;
                    _remote.ApplyLighting();
                }
                _pendingEnvironment = null;
            }
            // Demo revisions are ours to count; when connected they belong to Rhino,
            // so a local edit re-commits the current revision.
            ulong rev = _remote is null ? Volatile.Read(ref _revision) + 1 : Volatile.Read(ref _revision);
            // An active session automatically renders on commit. Avoid starting
            // an obsolete resolution immediately before a resize or export.
            if (restarting) PauseRender();
            _sink.Commit(rev);
        }
        finally { Monitor.Exit(_sceneLock); }
    }

    /// <summary>The preview always fills its pane: logical size x scale.</summary>
    public static (uint W, uint H) RenderSize(double viewWidth, double viewHeight, double scale) =>
        ((uint)Math.Max(16, Math.Round(viewWidth * scale)), (uint)Math.Max(16, Math.Round(viewHeight * scale)));

    /// <summary>The largest centred rectangle of the given shape inside a pane.</summary>
    public static Rect FrameIn(Size pane, double? aspect)
    {
        double w = pane.Width, h = pane.Height;
        if (aspect is > 0 and var a && w > 0 && h > 0)
        {
            if (w / h > a) w = h * a; else h = w / a;
        }
        return new Rect((pane.Width - w) / 2, (pane.Height - h) / 2, w, h);
    }

    /// <summary>The camera's frame as displayed: the bitmap is fitted to the pane,
    /// and the frame sits inside the bitmap. Until a resized pane has a new
    /// render, the old bitmap is letterboxed and its frame moves with it.</summary>
    public static Rect FrameIn(Size pane, Size? image, double? aspect)
    {
        var shown = image is { Width: > 0, Height: > 0 } i ? FrameIn(pane, i.Width / i.Height) : new Rect(pane);
        var frame = FrameIn(shown.Size, aspect);
        return new Rect(shown.X + frame.X, shown.Y + frame.Y, frame.Width, frame.Height);
    }

    // Never queue a backlog of mouse positions. Render the latest pose once
    // the previous bitmap is on screen, even if there were many input events.
    private async void RequestShading(long version)
    {
        if (_drawing || _drawingVersion == version || Camera is not { } camera ||
            _viewport.Width < 1 || _viewport.Height < 1 || _remote is { NeedsSnapshot: true }) return;
        var scene = _navigation.Current;
        var viewport = BenchmarkViewport ?? _viewport;
        var (w, h) = RenderSize(viewport.Width, viewport.Height, 1);
        var aspect = _aspect;
        camera = ViewCamera.Widen(camera, Overscan(aspect, w, h));
        var snapshot = Interlocked.Read(ref _snapshot);
        _drawingVersion = version;
        _drawing = true;
        try
        {
            var pixels = await Task.Run(() => _shading.Draw(scene, camera, (int)w, (int)h));
            if (_disposed || _exporting || snapshot != Interlocked.Read(ref _snapshot) ||
                scene != _navigation.Current || _displayedVersion == Interlocked.Read(ref _motionVersion) ||
                _remote is { NeedsSnapshot: true }) return;
            var size = new PixelSize((int)w, (int)h);
            if (_shadedBack == null || _shadedBack.PixelSize != size)
            {
                _shadedBack?.Dispose();
                _shadedBack = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
            }
            using (var fb = _shadedBack.Lock())
                for (int y = 0; y < h; y++)
                    System.Runtime.InteropServices.Marshal.Copy(pixels, y * (int)w, fb.Address + y * fb.RowBytes, (int)w);
            (_shadedFront, _shadedBack) = (_shadedBack, _shadedFront);
            _shownAspect = aspect;
            FrameUpdated?.Invoke(_shadedFront, new rs_frame_info { width = w, height = h, scene_revision = Revision });
        }
        catch (Exception ex) { if (!_disposed) Error?.Invoke("Shaded preview unavailable. " + ex.Message); }
        finally { _drawing = false; }
    }

    private long Start(uint width, uint height, uint maxSamples, RenderFlags extraFlags = RenderFlags.None)
    {
        var s = rs_render_settings.Create();
        s.width = width;
        s.height = height;
        s.mode = (RsMode)(int)_options.Mode;
        s.max_samples = maxSamples;
        s.preview_scale = 1f;
        s.ao_distance = 1f;
        s.flags = _options.Flags | extraFlags;
        PauseRender();
        long before = _session.FrameCounter;
        _framesAtStart = Interlocked.Read(ref _renderFrames);
        _session.StartRender(s);
        _renderPaused = false;
        _info = _session.GetInfo();
        return before;
    }

    private void PumpFrame()
    {
        if (_startedVersion != Interlocked.Read(ref _motionVersion)) return;
        long snapshot = Interlocked.Read(ref _snapshot);
        long counter = _session.FrameCounter;
        if (counter == Interlocked.Read(ref _lastCounter)) return;
        // The core keeps the previous render's picture across a restart, and a look
        // change republishes it. Wait for the current render's own first frame.
        if (Interlocked.Read(ref _renderFrames) == _framesAtStart) return;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (!_session.TryQueryDisplaySize(out uint w, out uint h)) return;
            var size = new PixelSize((int)w, (int)h);
            if (_back is null || _back.PixelSize != size)
            {
                _back?.Dispose();
                _back = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Premul);
            }
            rs_frame_info info;
            bool sizeChanged;
            using (var fb = _back.Lock())
            {
                if (!_session.TryReadDisplayDirect(fb.Address, fb.RowBytes, w, h, out info, out sizeChanged))
                {
                    if (sizeChanged) continue;
                    return;
                }
            }
            if (info.width == 0 || info.height == 0) return;
            if (info.width != w || info.height != h) continue;
            if (_remote != null && (info.scene_revision != Revision || _remote.NeedsSnapshot)) return;
            if (!Monitor.TryEnter(_sceneLock)) return;
            try
            {
                if (_startedVersion != _motionVersion || snapshot != _snapshot || (_remote != null && info.scene_revision != Revision)) return;
                Interlocked.Exchange(ref _lastCounter, counter);
            }
            finally { Monitor.Exit(_sceneLock); }
            (_front, _back) = (_back, _front);
            _frontAspect = _shownAspect = _startedAspect;
            _displayedSnapshot = snapshot;
            _displayedVersion = _startedVersion;
            FrameUpdated?.Invoke(_front!, info);
            return;
        }
    }

    // ---- export ----

    public Task<string> ExportPngAsync(string path, ExportSize size, IProgress<string>? progress = null,
                                       CancellationToken cancellationToken = default) =>
        ExportAsync(path, size, false, progress, cancellationToken);

    public async Task<string> ExportAsync(string path, ExportSize size, bool exr, IProgress<string>? progress = null,
                                          CancellationToken cancellationToken = default)
    {
        if (_exporting) throw new InvalidOperationException("An export is already running.");
        if (exr && size.IsCurrentFrame) throw new ArgumentException("Choose a width for an EXR render.");
        cancellationToken.ThrowIfCancellationRequested();
        _exporting = true;
        bool started = false;
        try
        {
            if (size.IsCurrentFrame)
            {
                // The core can already be several samples ahead of the UI.
                if (_front is null || _displayedVersion != Interlocked.Read(ref _motionVersion) ||
                    _displayedSnapshot != Interlocked.Read(ref _snapshot) || _remote is { NeedsSnapshot: true })
                    throw new InvalidOperationException("Waiting for a fresh preview.");
                // The pane can show more than the camera's frame. Save the frame alone,
                // in the shape this picture was rendered for.
                var frame = FrameIn(_front.PixelSize.ToSize(1), _frontAspect);
                int left = (int)Math.Round(frame.X), top = (int)Math.Round(frame.Y);
                int width = Math.Max(1, (int)Math.Round(frame.Width)), height = Math.Max(1, (int)Math.Round(frame.Height));
                int row = width * 4;
                var copy = new byte[row * height];
                using (var fb = _front.Lock())
                    for (int y = 0; y < height; y++)
                        System.Runtime.InteropServices.Marshal.Copy(fb.Address + (top + y) * fb.RowBytes + left * 4, copy, y * row, row);
                await Task.Run(() => PngWriter.Write(path, copy, width, height, row, cancellationToken));
                return path;
            }

            uint samples = _options.MaxSamples == 0 ? 256 : _options.MaxSamples;
            long generation, before;
            ulong revision;
            if (!Monitor.TryEnter(_sceneLock))
                throw new InvalidOperationException("Rhino is syncing. Try exporting again when it finishes.");
            try
            {
                if (!_hasScene || _remote is { NeedsSnapshot: true })
                    throw new InvalidOperationException("Waiting for a complete scene from Rhino.");
                ApplyPending(restart: false);
                size = size.Fit(_aspect ?? (_viewport.Height > 0 ? _viewport.Width / _viewport.Height : null));
                started = true;
                // The export renders the frame alone, so its picture has no margin to mark or crop.
                _startedAspect = null;
                SetOverscan(1);
                revision = Revision;
                generation = Interlocked.Read(ref _commitCount);
                before = Start(size.Width, size.Height, samples, exr ? RenderFlags.None : RenderFlags.Preview);
            }
            finally { Monitor.Exit(_sceneLock); }

            void CheckScene()
            {
                // A reconnect can reuse or rewind revision numbers.
                if (_remote is { NeedsSnapshot: true } || Interlocked.Read(ref _commitCount) != generation)
                    throw new OperationCanceledException("Scene changed in Rhino. Export cancelled.");
            }

            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromMinutes(30))
            {
                await Task.Delay(60, cancellationToken);
                CheckScene();
                if (_session.GetRenderError() is { } error) throw new InvalidOperationException(error);
                if (_session.FrameCounter == before) continue;
                var f = _session.LatestFrame;
                if (f.width != size.Width || f.height != size.Height || f.scene_revision != revision) continue;
                progress?.Report($"Exporting {f.samples}/{samples}");
                if (f.samples < samples) continue;

                // Keep the lock only for the final copy. Rhino stays live while rendering and encoding.
                byte[]? buffer = null;
                int stride = 0;
                IReadOnlyList<ExrChannel>? channels = null;
                if (!Monitor.TryEnter(_sceneLock)) continue;
                try
                {
                    CheckScene();
                    if (exr)
                    {
                        _session.CancelRender(); // freeze all passes at the same sample
                        channels = ExrCapture.Read(_session, f, cancellationToken);
                    }
                    else if (!_session.TryReadDisplay(ref buffer, out stride, out var info)
                        || info.scene_revision != revision || info.width != size.Width || info.height != size.Height
                        || info.samples < samples)
                        throw new InvalidOperationException("The export frame could not be read.");
                }
                finally { Monitor.Exit(_sceneLock); }
                progress?.Report(exr ? "Writing EXR passes…" : "Writing PNG…");
                if (channels != null)
                    await Task.Run(() => ExrWriter.Write(path, (int)size.Width, (int)size.Height, channels, cancellationToken));
                else
                    await Task.Run(() => PngWriter.Write(path, buffer, (int)size.Width, (int)size.Height, stride, cancellationToken));
                return path;
            }
            throw new TimeoutException("Export did not finish in 30 minutes.");
        }
        finally
        {
            _exporting = false;
            if (started) _restartPending = true;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _session.FrameAvailable -= OnFrameAvailable;
        _tick.Stop();
        _resizeDebounce.Stop();
        _session.Dispose();
        _shadedFront?.Dispose();
        _shadedBack?.Dispose();
        _front?.Dispose();
        _back?.Dispose();
    }
}
