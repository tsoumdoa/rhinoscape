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
    private CameraData? _pendingCamera;
    private long _lastMotion, _motionFrame = -1;
    private bool _moving;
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

    private RenderController(CoreSession session, OrbitCamera? orbit, bool remote)
    {
        _session = session;
        _info = session.GetInfo();
        _sink = new CoreSceneSink(session);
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
            _remote = new ProtocolSceneSink(_sink, _sceneLock)
            {
                EnvironmentProvider = () => _environment ?? Look.Presets.Default.Environment(Look.Presets.Default.DefaultHour),
            };
            _remote.Committing += (_, _, snapshot) =>
            {
                // Reconnects may reuse a revision. Ignore the pre-snapshot bitmap even in that case.
                if (snapshot)
                {
                    Interlocked.Increment(ref _snapshot);
                    Interlocked.Exchange(ref _lastCounter, _session.FrameCounter);
                }
                if (!_remote.CameraLocked) ApplyAspect(_remote.FrustumAspect);
            };
        }
        _session.FrameAvailable += OnFrameAvailable;
        _tick = new DispatcherTimer(TickInterval, DispatcherPriority.Render, (_, _) => Tick());
        _resizeDebounce = new DispatcherTimer { Interval = ResizeQuiet };
        _resizeDebounce.Tick += (_, _) => { _resizeDebounce.Stop(); _restartPending = true; };
        _tick.Start();
    }

    /// <summary>A controller fed by the protocol: hand <see cref="Remote"/> to a SceneClient.</summary>
    public static RenderController CreateConnected(CoreSession session) => new(session, null, remote: true);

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

    public void SetCameraLocked(bool locked)
    {
        if (_remote is null) return; // demo: the view model already blocks navigation
        if (_remote.CameraLocked == locked) return;
        _remote.CameraLocked = locked;
        if (!locked) _lastMotion = 0;
        // Rejoining sync discards uncommitted local movement and catches up with Rhino.
        _pendingCamera = locked ? null : _remote.LatestRemoteCamera;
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
        double k = Math.PI / Math.Max(200, viewHeight);
        SetLocalCamera(kind switch
        {
            NavigateKind.Pan => ViewCamera.Pan(camera, dx, dy, viewHeight),
            NavigateKind.Zoom => ViewCamera.Zoom(camera, dy),
            NavigateKind.Orbit => ViewCamera.Turn(camera, dx * k, ViewCamera.Pitch(camera) - dy * k * 180 / Math.PI, true),
            _ => ViewCamera.Turn(camera, dx * k, ViewCamera.Pitch(camera) - dy * k * 180 / Math.PI)
        });
    }

    public CameraData? Camera => _pendingCamera ?? _remote?.AppliedCamera ?? _demoCamera;

    public void SetLocalCamera(CameraData camera)
    {
        if (_exporting || _remote is { CameraLocked: false } || camera == Camera) return;
        _pendingCamera = camera;
        _lastMotion = Environment.TickCount64;
        if (_moving && _motionFrame != _session.FrameCounter && Interlocked.Exchange(ref _framePosted, 1) == 0)
            Dispatcher.UIThread.Post(OnFrameReady, DispatcherPriority.Render);
    }

    // ---- tick ----

    private void OnFrameAvailable(rs_frame_info _)
    {
        if (_disposed) return;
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
            if (!_exporting && _moving && _pendingCamera != null)
                ApplyPending();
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
        // Keep a moving preview responsive without cancelling every frame before
        // the GPU can deliver it. A fresh export always flushes the latest pose.
        bool moving = restart && _lastMotion != 0 && Environment.TickCount64 - _lastMotion < 150;
        if (moving != _moving)
        {
            _moving = moving;
            _tick.Interval = moving ? TimeSpan.FromMilliseconds(16) : TickInterval;
            _restartPending = true;
        }
        if (_hasScene && (_pendingCamera != null || _pendingEnvironment != null || _pendingGhost != null) &&
            (!moving || _restartPending || _motionFrame != _session.FrameCounter || _renderError != null))
        {
            var before = _session.FrameCounter;
            CommitPendingScene(_restartPending || !restart);
            if (moving && _pendingCamera == null) _motionFrame = before;
        }
        if (_pendingLook is { } look)
        {
            _session.SetLook(look.ToNative()); // fires the frame callback (API 0.2), so the pump re-reads
            _pendingLook = null;
        }
        if (restart && _restartPending && _hasScene && _viewport.Width >= 1 && _viewport.Height >= 1
            && Monitor.TryEnter(_sceneLock))
        {
            try
            {
                if (_remote is { NeedsSnapshot: true }) return;
                _restartPending = false;
                var viewport = BenchmarkViewport ?? _viewport;
                var (w, h) = PreviewSize(viewport.Width, viewport.Height, _options.ResolutionScale,
                    _aspect, _moving, _info.Device);
                var extra = _moving ? RenderFlags.Preview | RenderFlags.Motion : RenderFlags.Preview;
                _motionFrame = Start(w, h, _moving ? 1u : _options.MaxSamples, extra);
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
                if (_remote == null) _sink.SetEnvironment(env.Light);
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
            if (restarting) _session.CancelRender();
            _sink.Commit(rev);
        }
        finally { Monitor.Exit(_sceneLock); }
    }

    /// <summary>
    /// Render size for a view: logical size x scale, or, when Rhino's viewport
    /// aspect is known, the largest rectangle of that aspect inside it (the view
    /// letterboxes it, so framing matches Rhino).
    /// </summary>
    public static (uint W, uint H) RenderSize(double viewWidth, double viewHeight, double scale, double? aspect)
    {
        double w = viewWidth, h = viewHeight;
        if (aspect is > 0 and var a)
        {
            if (w / h > a) w = h * a; else h = w / a;
        }
        return ((uint)Math.Max(16, Math.Round(w * scale)), (uint)Math.Max(16, Math.Round(h * scale)));
    }

    internal static (uint W, uint H) PreviewSize(double width, double height, double scale,
        double? aspect, bool moving, RsDeviceKind device)
    {
        if (!moving) return RenderSize(width, height, scale, aspect);
        var (w, h) = RenderSize(width, height, 1, aspect);
        // Bound both dimensions on large displays without enlarging a low-res preview.
        double longest = device == RsDeviceKind.Cpu ? 320 : 480;
        return RenderSize(width, height, Math.Min(scale, Math.Min(.5, longest / Math.Max(w, h))), aspect);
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
        _session.CancelRender();
        long before = _session.FrameCounter;
        _session.StartRender(s);
        _info = _session.GetInfo();
        return before;
    }

    private void PumpFrame()
    {
        long snapshot = Interlocked.Read(ref _snapshot);
        long counter = _session.FrameCounter;
        if (counter == Interlocked.Read(ref _lastCounter)) return;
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
                if (snapshot != _snapshot || (_remote != null && info.scene_revision != Revision)) return;
                Interlocked.Exchange(ref _lastCounter, counter);
            }
            finally { Monitor.Exit(_sceneLock); }
            (_front, _back) = (_back, _front);
            _displayedSnapshot = snapshot;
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
                if (_front is null || _displayedSnapshot != Interlocked.Read(ref _snapshot) || _remote is { NeedsSnapshot: true })
                    throw new InvalidOperationException("Waiting for a fresh preview.");
                var pixels = _front.PixelSize;
                int row = pixels.Width * 4;
                var copy = new byte[row * pixels.Height];
                using (var fb = _front.Lock())
                    for (int y = 0; y < pixels.Height; y++)
                        System.Runtime.InteropServices.Marshal.Copy(fb.Address + y * fb.RowBytes, copy, y * row, row);
                await Task.Run(() => PngWriter.Write(path, copy, pixels.Width, pixels.Height, row, cancellationToken));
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
                revision = Revision;
                generation = Interlocked.Read(ref _commitCount);
                size = size.Fit(_aspect ?? (_viewport.Height > 0 ? _viewport.Width / _viewport.Height : null));
                started = true;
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
        _front?.Dispose();
        _back?.Dispose();
    }
}
