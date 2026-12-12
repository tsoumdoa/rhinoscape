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
    private readonly OrbitCamera? _orbit;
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
    private byte[]? _buffer;
    private long _lastCounter = -1;

    public event Action<IImage, rs_frame_info>? FrameUpdated;

    /// <summary>Raised when a core call fails; the message is user-facing.</summary>
    public event Action<string>? Error;
    public event Action<string?>? RenderErrorChanged;

    public SessionInfo? SessionInfo { get; }
    public CoreSession Session => _session;
    public ISceneSink Sink => _sink;
    public ulong Revision => Volatile.Read(ref _revision);

    /// <summary>The protocol sink when connected to Rhino (null in demo mode).</summary>
    public ProtocolSceneSink? Remote => _remote;

    private RenderController(CoreSession session, OrbitCamera? orbit, bool remote)
    {
        _session = session;
        _sink = new CoreSceneSink(session);
        // Commits happen on the UI thread (demo, presets) or the pipe thread (protocol).
        _sink.Committed += rev =>
        {
            Volatile.Write(ref _revision, rev);
            Interlocked.Increment(ref _commitCount);
            if (!_hasScene) { _hasScene = true; _restartPending = true; }
        };
        _orbit = orbit;
        if (remote)
        {
            _remote = new ProtocolSceneSink(_sink, _sceneLock)
            {
                EnvironmentProvider = () => _environment ?? Look.Presets.Default.Environment(Look.Presets.Default.DefaultHour),
            };
            _remote.Committing += (_, _, snapshot) =>
            {
                // Reconnects may reuse a revision. Ignore the pre-snapshot bitmap even in that case.
                if (snapshot) Interlocked.Exchange(ref _lastCounter, _session.FrameCounter);
                if (!_remote.CameraLocked) ApplyAspect(_remote.FrustumAspect);
            };
        }
        SessionInfo = session.GetInfo();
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
        _remote.CameraLocked = locked;
        // Unlocking catches up with wherever Rhino's camera went meanwhile.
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
        if (_orbit is null || _exporting) return;
        switch (kind)
        {
            case NavigateKind.Orbit: _orbit.Orbit(dx, dy, viewHeight); break;
            case NavigateKind.Pan: _orbit.Pan(dx, dy, viewHeight); break;
            case NavigateKind.Zoom: _orbit.Zoom(dy); break;
        }
        _pendingCamera = _orbit.ToCameraData();
    }

    // ---- tick ----

    private void Tick()
    {
        try
        {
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
        if ((_pendingCamera is not null || _pendingEnvironment is not null || _pendingGhost != null) && _hasScene)
            CommitPendingScene();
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
                var (w, h) = RenderSize(viewport.Width, viewport.Height, _options.ResolutionScale, _aspect);
                Start(w, h, _options.MaxSamples);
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
    private void CommitPendingScene()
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
                if (_remote != null)
                {
                    cam = _remote.LatestRemoteCamera ?? cam;
                    ApplyAspect(_remote.FrustumAspect);
                }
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

    private long Start(uint width, uint height, uint maxSamples)
    {
        var s = rs_render_settings.Create();
        s.width = width;
        s.height = height;
        s.mode = (RsMode)(int)_options.Mode;
        s.max_samples = maxSamples;
        s.preview_scale = 1f;
        s.ao_distance = 1f;
        s.flags = _options.Flags;
        _session.CancelRender();
        long before = _session.FrameCounter;
        _session.StartRender(s);
        return before;
    }

    private void PumpFrame()
    {
        long counter = _session.FrameCounter;
        if (counter == Interlocked.Read(ref _lastCounter)) return;
        if (!_session.TryReadDisplay(ref _buffer, out int stride, out var info)) return;
        if (_remote != null && (info.scene_revision != Revision || _remote.NeedsSnapshot)) return;
        Interlocked.Exchange(ref _lastCounter, counter);
        if (info.width == 0 || info.height == 0) return;

        var size = new PixelSize((int)info.width, (int)info.height);
        if (_back is null || _back.PixelSize != size)
        {
            _back?.Dispose();
            _back = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Premul);
        }
        using (var fb = _back.Lock())
        {
            int rowBytes = size.Width * 4;
            unsafe
            {
                fixed (byte* src = _buffer)
                {
                    for (int y = 0; y < size.Height; y++)
                        Buffer.MemoryCopy(src + (long)y * stride, (byte*)fb.Address + (long)y * fb.RowBytes, fb.RowBytes, rowBytes);
                }
            }
        }
        (_front, _back) = (_back, _front);
        FrameUpdated?.Invoke(_front!, info);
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
                if (_front is null) throw new InvalidOperationException("No frame to export yet.");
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
                before = Start(size.Width, size.Height, samples);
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
        _tick.Stop();
        _resizeDebounce.Stop();
        _session.Dispose();
        _front?.Dispose();
        _back?.Dispose();
    }
}
