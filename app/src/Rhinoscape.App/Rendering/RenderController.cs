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
/// Owns the UI side of one core session. All session calls happen on the UI
/// thread; the core's frame callback only bumps a counter. A ~30 fps tick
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
    private volatile bool _hasScene;
    private EnvironmentData? _environment;
    private double? _aspect;
    private CameraData? _pendingCamera;
    private EnvironmentData? _pendingEnvironment;
    private LookData? _pendingLook;
    private volatile bool _restartPending;
    private RenderParams _options = new(ViewMode.Photo, 256, 1.0);
    private Size _viewport;
    private bool _exporting;

    private WriteableBitmap? _front, _back;
    private byte[]? _buffer;
    private long _lastCounter = -1;

    public event Action<IImage, rs_frame_info>? FrameUpdated;

    /// <summary>Raised when a core call fails; the message is user-facing.</summary>
    public event Action<string>? Error;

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
            if (!_hasScene) { _hasScene = true; _restartPending = true; }
        };
        _orbit = orbit;
        if (remote)
        {
            _remote = new ProtocolSceneSink(_sink, _sceneLock)
            {
                EnvironmentProvider = () => _environment ?? Look.Presets.Default.Environment(Look.Presets.Default.DefaultHour),
            };
            _remote.FrustumAspectChanged += a => { _aspect = a; _restartPending = true; };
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

    public void SetEnvironment(EnvironmentData environment)
    {
        _environment = environment;
        _pendingEnvironment = environment;
    }

    public void SetCameraLocked(bool locked)
    {
        if (_remote is null) return; // demo: the view model already blocks navigation
        _remote.CameraLocked = locked;
        // Unlocking catches up with wherever Rhino's camera went meanwhile.
        if (!locked && _remote.LatestRemoteCamera is { } cam && cam != _remote.AppliedCamera) _pendingCamera = cam;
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
            if (!_exporting) ApplyPending();
            PumpFrame();
        }
        catch (CoreException ex)
        {
            Error?.Invoke(ex.Message);
        }
    }

    private void ApplyPending()
    {
        if ((_pendingCamera is not null || _pendingEnvironment is not null) && _hasScene) CommitPendingScene();
        if (_pendingLook is { } look)
        {
            _session.SetLook(look.ToNative()); // fires the frame callback (API 0.2), so the pump re-reads
            _pendingLook = null;
        }
        if (_restartPending && _hasScene && _viewport.Width >= 1 && _viewport.Height >= 1)
        {
            _restartPending = false;
            var (w, h) = RenderSize(_viewport.Width, _viewport.Height, _options.ResolutionScale, _aspect);
            Start(w, h, _options.MaxSamples);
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
            if (_pendingCamera is { } cam)
            {
                _sink.SetCamera(cam);
                _remote?.NoteAppliedCamera(cam);
                _pendingCamera = null;
            }
            if (_pendingEnvironment is { } env) { _sink.SetEnvironment(env); _pendingEnvironment = null; }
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

    private void Start(uint width, uint height, uint maxSamples)
    {
        var s = rs_render_settings.Create();
        s.width = width;
        s.height = height;
        s.mode = (RsMode)(int)_options.Mode;
        s.max_samples = maxSamples;
        s.preview_scale = 1f;
        s.ao_distance = 1f;
        try { _session.CancelRender(); } catch (CoreException) { /* not running yet */ }
        _session.StartRender(s);
    }

    private void PumpFrame()
    {
        long counter = _session.FrameCounter;
        if (counter == _lastCounter) return;
        if (!_session.TryReadDisplay(ref _buffer, out int stride, out var info)) return;
        _lastCounter = counter;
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

    public async Task<string> ExportPngAsync(string path, ExportSize size, IProgress<string>? progress = null)
    {
        if (_exporting) throw new InvalidOperationException("An export is already running.");
        if (size.IsCurrentFrame)
        {
            if (!_session.TryReadDisplay(ref _buffer, out int stride, out var info) || info.width == 0)
                throw new InvalidOperationException("No frame to export yet.");
            var copy = _buffer!.AsSpan(0, stride * (int)info.height).ToArray();
            await Task.Run(() => PngWriter.Write(path, copy, (int)info.width, (int)info.height, stride));
            return path;
        }

        _exporting = true;
        try
        {
            ApplyPending(); // export the scene as currently edited
            uint samples = _options.MaxSamples == 0 ? 256 : _options.MaxSamples;
            ulong revision = Revision;
            // Keep Rhino's framing: the export width wins, the height follows the viewport aspect.
            if (_aspect is > 0 and var aspect) size = size with { Height = (uint)Math.Max(16, Math.Round(size.Width / aspect)) };
            Start(size.Width, size.Height, samples);
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(30);
            while (true)
            {
                await Task.Delay(100);
                var f = _session.LatestFrame;
                // When connected, Rhino may commit meanwhile: any revision >= ours is fine.
                bool ours = f.width == size.Width && f.height == size.Height && f.scene_revision >= revision;
                if (ours) progress?.Report($"Exporting {f.samples}/{samples}");
                if (ours && (f.converged != 0 || f.samples >= samples)) break;
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Export did not finish in 30 minutes.");
            }
            byte[]? buffer = null;
            if (!_session.TryReadDisplay(ref buffer, out int stride, out var info))
                throw new InvalidOperationException("The export frame could not be read.");
            await Task.Run(() => PngWriter.Write(path, buffer, (int)info.width, (int)info.height, stride));
            return path;
        }
        finally
        {
            _exporting = false;
            _restartPending = true; // back to the viewport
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
