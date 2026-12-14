using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.ViewModels;

public enum WorkspacePanel { None, Look, Materials, Advanced }
public enum SyncStatus { Demo, Connecting, Connected, Disconnected }

public sealed class PresetItem(Preset preset)
{
    public Preset Preset { get; } = preset;
    public string Name => Preset.Name;

    /// <summary>
    /// Sky-to-ground gradient standing in for a thumbnail. Created lazily because
    /// brushes are thread-affine and only the UI thread should touch them.
    /// </summary>
    public IBrush Swatch => _swatch ??= new LinearGradientBrush
    {
        StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
        EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse(Preset.Swatch.Top), 0),
            new GradientStop(Color.Parse(Preset.Swatch.Bottom), 1),
        },
    };

    private IBrush? _swatch;
}

public partial class MainViewModel : ObservableObject
{
    private readonly IRenderHost? _host;
    private bool _suppressPush;

    /// <param name="sceneLighting">The saved lighting of a loaded scene file, offered as a lighting source.</param>
    public MainViewModel(IRenderHost? host, SyncStatus syncStatus, string? startupMessage = null, LightingSource? sceneLighting = null)
    {
        _host = host;
        _syncStatus = syncStatus;
        _followRhino = syncStatus != SyncStatus.Demo;
        _statusMessage = startupMessage;
        PresetItems = Presets.All.Select(p => new PresetItem(p)).ToList();
        _selectedPresetItem = PresetItems[0];
        _timeOfDay = Presets.Default.DefaultHour;

        var info = host?.SessionInfo;
        LightingSources = LightingSource.Available(syncStatus is SyncStatus.Connecting or SyncStatus.Connected,
            info?.Backend == RsBackendKind.Cycles).Concat(sceneLighting is null ? [] : [sceneLighting]).ToArray();
        _deviceInfo = info;

        if (host is not null) host.FrameUpdated += OnFrameUpdated;
    }

    // ---- render mode and look ----

    public IReadOnlyList<PresetItem> PresetItems { get; }

    [ObservableProperty] private ViewMode _selectedMode = ViewMode.Photo;
    /// <summary>Sky, sun or panorama lighting applies (Photo). Toon and Sketch use the time of day for their key light.</summary>
    public bool UsesLighting => SelectedMode.UsesLighting();
    public IReadOnlyList<LightingSource> LightingSources { get; }
    [ObservableProperty] private LightingSource _lighting = LightingSource.Local;
    [ObservableProperty] private double _rotation;
    public string RotationText => $"{Rotation:0}°";
    public bool ShowLightingPicker => UsesLighting && LightingSources.Count > 1;
    public bool ShowPresets => UsesLighting && Lighting == LightingSource.Local;
    public bool ShowSun => UsesLighting && Lighting == LightingSource.Rhino;
    public bool ShowRotation => UsesLighting && Lighting.Asset != null;
    public bool IsLine => SelectedMode == ViewMode.Line;
    public bool IsMuted => SelectedMode == ViewMode.Muted;
    [ObservableProperty] private bool _shadows = true;
    [ObservableProperty] private bool _documentLights = true;
    [ObservableProperty] private bool _windowPortals = true;
    [ObservableProperty] private bool _documentGround;
    public sealed record GhostChoice(string? Path)
    {
        public override string ToString() => Path ?? "No override";
    }
    [ObservableProperty] private GhostChoice[] _ghostChoices = [new(null)];
    [ObservableProperty] private GhostChoice? _ghostLayer = new(null);
    public event Action<string?>? GhostChanged;
    private bool _refreshingLayers;
    public void RefreshLayers(string[] paths)
    {
        var previous = GhostLayer?.Path;
        _refreshingLayers = true;
        try
        {
            GhostChoices = [new(null), .. paths.Select(p => new GhostChoice(p))];
            GhostLayer = GhostChoices.FirstOrDefault(c => c.Path == previous) ?? GhostChoices[0];
        }
        finally { _refreshingLayers = false; }
        if (previous != GhostLayer?.Path) GhostChanged?.Invoke(GhostLayer?.Path);
    }
    partial void OnGhostLayerChanged(GhostChoice? value)
    {
        if (!_refreshingLayers) GhostChanged?.Invoke(value?.Path);
    }
    public bool CanUseDocumentLighting => LightingSources.Contains(LightingSource.Rhino) &&
        _host?.SessionInfo?.Backend == RsBackendKind.Cycles;
    [ObservableProperty] private PresetItem _selectedPresetItem;
    [ObservableProperty] private double _timeOfDay;
    [ObservableProperty] private double _exposureEv;

    public Preset SelectedPreset => SelectedPresetItem.Preset;
    public double MinHour => Presets.MinHour;
    public double MaxHour => Presets.MaxHour;

    public string TimeOfDayText
    {
        get
        {
            var t = TimeSpan.FromHours(TimeOfDay);
            return $"{(int)t.TotalHours:00}:{t.Minutes:00}";
        }
    }

    public string ExposureText => ExposureEv.ToString("+0.0;−0.0;0.0", CultureInfo.InvariantCulture) + " EV";

    // ---- bottom bar ----

    [ObservableProperty] private SyncStatus _syncStatus;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanNavigate), nameof(CameraNote))] private bool _cameraLocked;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNotice))] private string? _statusMessage;
    public bool HasNotice => Frame != null && !string.IsNullOrWhiteSpace(StatusMessage);
    [ObservableProperty] private string _sampleText = "";
    [ObservableProperty] private string _sampleCount = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUseFrame), nameof(HasNotice), nameof(CanNavigate), nameof(CanChangeSync), nameof(CanLockCamera))] private IImage? _frame;
    private const string WaitingForPreview = "Rendering the first preview…";
    private bool _hasSnapshot;
    private long _syncGeneration;
    public bool IsDemo => SyncStatus == SyncStatus.Demo;
    public bool IsLive => SyncStatus == SyncStatus.Connected && _hasSnapshot;
    public bool CanUseFrame => HasCore && Frame != null && (IsDemo || IsLive);
    public bool CanNavigate => !CameraLocked && !IsExporting && (IsDemo || (CanUseFrame && !FollowRhino));
    public bool CanLockCamera => CanUseFrame && !IsExporting;
    public bool CanChangeSync => CanLockCamera && !CameraLocked;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanNavigate), nameof(SyncLabel), nameof(CameraNote))]
    private bool _followRhino;
    public string SyncLabel => FollowRhino ? "Sync" : "Free";
    /// <summary>Why the camera controls are off, shown beside their heading.</summary>
    public string? CameraNote => CameraLocked ? "Locked" : FollowRhino && !IsDemo ? "Synced to Rhino" : null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MotionLabel))] private bool _walkMode;
    partial void OnWalkModeChanged(bool value)
    {
        const double eyeHeight = 1.65; // metres above the first surface below the camera
        if (value && CanNavigate && _host?.Camera is { } camera &&
            _host.GroundHeight(camera.Eye) is double floor)
            SetView(ViewCamera.Move(camera, 0, 0, floor + eyeHeight - camera.Eye.Z, true));
    }

    public string MotionLabel => WalkMode ? "Walk" : "Fly";
    [ObservableProperty] private double _moveSpeed = 2;
    [ObservableProperty] private double _lineWeight = 1;
    public string LineWeightText => $"{LineWeight:0.##}×";
    partial void OnLineWeightChanged(double value)
    {
        OnPropertyChanged(nameof(LineWeightText));
        PushStyle();
    }
    public CameraData? Camera => _host?.Camera;
    private double? _frameAspect;
    /// <summary>Rhino's viewport shape, marked inside the pane when it differs.</summary>
    public double? FrameAspect => _frameAspect;
    public bool IsPerspective => Camera is { Projection: not Projection.Parallel };
    public bool IsTwoPoint => Camera?.Projection == Projection.TwoPoint;
    public string ProjectionLabel => Camera?.Projection switch
    {
        Projection.Parallel => "Parallel",
        Projection.TwoPoint => "Two-point",
        _ => "Perspective",
    };
    public double VerticalShift
    {
        get => Camera?.LensShiftY ?? 0;
        set
        {
            if (CanNavigate && Camera is { Projection: Projection.TwoPoint } c && double.IsFinite(value))
                SetView(c with { LensShiftY = value });
        }
    }

    // Explicit camera actions detach from Rhino, leaving geometry live. A
    // click on empty space, a lock or an export must never switch off Sync.
    public bool BeginNavigation()
    {
        if (!CanNavigate && !CanChangeSync) return false;
        if (FollowRhino) FollowRhino = false;
        return CanNavigate;
    }

    private void SetView(CameraData camera)
    {
        // Rhino's display clipping planes only apply at the original pose.
        _host?.SetLocalCamera(camera with { NearClip = 0, FarClip = 0 });
        NotifyCamera();
    }

    public void MatchRhinoView()
    {
        if (!IsLive || !CanNavigate) return;
        if (_host?.MatchRhinoView() == true) NotifyCamera();
        else StatusMessage = "Waiting for a Rhino camera.";
    }

    public void SetProjection(Projection projection)
    {
        if (Camera is { } c && c.Projection != projection && BeginNavigation())
            SetView(ViewCamera.ChangeProjection(c, projection));
    }

    public void Orient(Vec3 outward)
    {
        if (Camera is { } c && outward.Length > 0 && BeginNavigation())
            SetView(ViewCamera.Orient(c, outward));
    }

    public bool FrameObject(double x, double y) => FrameBounds(_host?.Pick(x, y));
    public bool ZoomExtents() => FrameBounds(_host?.Extents);
    private bool FrameBounds(Bounds3? bounds)
    {
        if (bounds == null || _host?.Camera is not { } c || !BeginNavigation()) return false;
        SetView(ViewCamera.Fit(c, bounds.Value, _host.Aspect));
        return true;
    }

    public void ZoomAt(double notches, double x, double y)
    {
        if (Camera is { } c && notches != 0 && BeginNavigation())
            SetView(ViewCamera.Zoom(c, notches, x, y));
    }

    public double FieldOfView
    {
        get => _host?.Camera?.FovYDeg ?? 40;
        set
        {
            if (!CanNavigate || _host?.Camera is not { Projection: not Projection.Parallel } c || !double.IsFinite(value)) return;
            SetView(c with { FovYDeg = Math.Clamp(value, 5, 150) });
        }
    }
    public double Pitch
    {
        get => _host?.Camera is { } c ? ViewCamera.Pitch(c) : 0;
        set
        {
            if (!CanNavigate || _host?.Camera is not { } c || !double.IsFinite(value)) return;
            if (!IsTwoPoint) SetView(ViewCamera.Turn(c, 0, value));
        }
    }
    private CameraData? _lastCamera;
    private void NotifyCamera()
    {
        _lastCamera = Camera;
        OnPropertyChanged(nameof(Camera));
        OnPropertyChanged(nameof(ProjectionLabel));
        OnPropertyChanged(nameof(IsTwoPoint));
        OnPropertyChanged(nameof(VerticalShift));
        OnPropertyChanged(nameof(FieldOfView));
        OnPropertyChanged(nameof(Pitch));
        OnPropertyChanged(nameof(IsPerspective));
    }
    public void Move(double forward, double right, double up, double seconds)
    {
        if (!CanNavigate || _host?.Camera is not { } c) return;
        double step = MoveSpeed * seconds / Math.Max(1, Math.Sqrt(forward * forward + right * right + up * up));
        SetView(ViewCamera.Move(c, forward * step, right * step, up * step, WalkMode));
    }
    public bool ShowRhinoLights => CanUseDocumentLighting && UsesLighting;
    public bool ShowPhotoOptions => CanUseDocumentLighting && SelectedMode == ViewMode.Photo;
    public bool ShowGhost => CanUseDocumentLighting && SelectedMode.UsesGhost();

    public void WaitForSnapshot(string message)
    {
        _hasSnapshot = false;
        IsMaterialsOpen = false;
        _syncGeneration++;
        ExportCommand.Cancel();
        Frame = null;
        SampleCount = SampleText = "";
        StatusMessage = message;
        NotifySession();
    }

    public void SnapshotReceived()
    {
        _hasSnapshot = true;
        StatusMessage = WaitingForPreview;
        NotifySession();
        RefreshAutoAoDistance();
    }

    private void NotifySession()
    {
        OnPropertyChanged(nameof(CanNavigate));
        OnPropertyChanged(nameof(CanChangeSync));
        OnPropertyChanged(nameof(CanLockCamera));
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(CanUseFrame));
        OnPropertyChanged(nameof(SyncText));
    }

    [ObservableProperty] private string? _documentName;

    public string SyncText => SyncStatus == SyncStatus.Connected && !_hasSnapshot ? "Syncing…"
        : SyncStatus == SyncStatus.Connected && !string.IsNullOrEmpty(DocumentName)
        ? $"Connected · {DocumentName}"
        : SyncStatus.ToString();

    /// <summary>Connection state from the protocol client (call on the UI thread).</summary>
    public void SetSync(SyncStatus status, string? documentName = null)
    {
        if (documentName is not null) DocumentName = documentName;
        SyncStatus = status;
        if (status == SyncStatus.Disconnected)
        {
            WaitForSnapshot("Waiting for Rhino…");
        }
        else NotifySession();
    }

    private static readonly IReadOnlyList<ExportSize> FreshSizes = ExportSize.Standard.Skip(1).ToArray();
    public IReadOnlyList<ExportSize> ExportSizes => ExportExr ? FreshSizes : ExportSize.Standard;
    [ObservableProperty] private bool _exportExr;
    public string ExportLabel => ExportExr ? "Save EXR…" : "Save PNG…";
    partial void OnExportExrChanged(bool value)
    {
        var size = SelectedExportSize;
        OnPropertyChanged(nameof(ExportSizes));
        OnPropertyChanged(nameof(ExportLabel));
        SelectedExportSize = value && size.IsCurrentFrame ? FreshSizes[0] : size;
    }
    [ObservableProperty] private ExportSize _selectedExportSize = ExportSize.Standard[0];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanNavigate), nameof(CanChangeSync), nameof(CanLockCamera))] private bool _isExporting;

    /// <summary>Set by the view. A null path means the picker was cancelled.</summary>
    public Func<Task<string?>>? PickExportPath { get; set; }

    // Only one inspector can occupy the edge of the canvas.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLookOpen), nameof(IsMaterialsOpen), nameof(IsAdvancedOpen), nameof(IsPanelOpen))]
    private WorkspacePanel _activePanel;
    public bool IsPanelOpen => ActivePanel != WorkspacePanel.None;
    public bool IsLookOpen
    {
        get => ActivePanel == WorkspacePanel.Look;
        set => SetPanel(WorkspacePanel.Look, value);
    }
    public bool IsMaterialsOpen
    {
        get => ActivePanel == WorkspacePanel.Materials;
        set => SetPanel(WorkspacePanel.Materials, value);
    }
    public bool IsAdvancedOpen
    {
        get => ActivePanel == WorkspacePanel.Advanced;
        set => SetPanel(WorkspacePanel.Advanced, value);
    }

    private void SetPanel(WorkspacePanel panel, bool open)
    {
        if (open) ActivePanel = panel;
        else if (ActivePanel == panel) ActivePanel = WorkspacePanel.None;
    }

    [ObservableProperty] private decimal? _maxSamples = 256; // decimal? to match NumericUpDown.Value
    [ObservableProperty] private double _resolutionScale = 1.0;
    private SessionInfo? _deviceInfo;
    public string RenderDevice => _deviceInfo is { } info ? $"{info.DeviceName} ({info.Device}, {info.Backend})" : "No core loaded";
    public string DenoiseDevice => _deviceInfo?.Denoiser.ToString() ?? "–";
    public string? FallbackReason => _deviceInfo?.FallbackReason;
    public string ResolutionScaleText => $"{ResolutionScale:0.00}×";

    public bool HasCore => _host is not null;

    /// <summary>Pushes the full initial state (default preset, Photo mode) to the renderer.</summary>
    public void Initialize()
    {
        PushEnvironment();
        PushLook();
        PushRenderOptions();
    }

    // ---- change handlers ----

    partial void OnSelectedPresetItemChanged(PresetItem value)
    {
        // A preset sets light and look together and resets the two user knobs.
        _suppressPush = true;
        try
        {
            TimeOfDay = value.Preset.DefaultHour;
            ExposureEv = 0;
        }
        finally { _suppressPush = false; }
        OnPropertyChanged(nameof(SelectedPreset));
        PushEnvironment();
        PushLook();
    }

    partial void OnTimeOfDayChanged(double value)
    {
        OnPropertyChanged(nameof(TimeOfDayText));
        if (!_suppressPush) PushEnvironment();
    }

    partial void OnExposureEvChanged(double value)
    {
        OnPropertyChanged(nameof(ExposureText));
        if (!_suppressPush) PushLook();
    }

    partial void OnSelectedModeChanged(ViewMode value)
    {
        OnPropertyChanged(nameof(UsesLighting));
        NotifyLighting();
        OnPropertyChanged(nameof(IsLine));
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(ShowRhinoLights));
        OnPropertyChanged(nameof(ShowPhotoOptions));
        OnPropertyChanged(nameof(ShowGhost));
        NotifyStyle();
        if (_suppressPush) return;
        // Toon and Sketch take their sun from the time of day, whatever Photo's lighting is.
        PushEnvironmentIfChanged();
        PushRenderOptions();
        PushLook();
    }

    private void NotifyLighting()
    {
        OnPropertyChanged(nameof(ShowLightingPicker));
        OnPropertyChanged(nameof(ShowPresets));
        OnPropertyChanged(nameof(ShowSun));
        OnPropertyChanged(nameof(ShowRotation));
        OnPropertyChanged(nameof(ShowTime));
    }

    partial void OnLightingChanged(LightingSource value)
    {
        NotifyLighting();
        if (_suppressPush) return;
        PushEnvironment();
        PushLook();
    }

    partial void OnRotationChanged(double value)
    {
        OnPropertyChanged(nameof(RotationText));
        if (Lighting.Asset != null) PushEnvironment();
    }

    partial void OnMaxSamplesChanged(decimal? value) => PushRenderOptions();

    partial void OnResolutionScaleChanged(double value)
    {
        OnPropertyChanged(nameof(ResolutionScaleText));
        PushRenderOptions();
    }

    partial void OnSyncStatusChanged(SyncStatus value)
    {
        OnPropertyChanged(nameof(IsDemo));
        OnPropertyChanged(nameof(CanNavigate));
        OnPropertyChanged(nameof(CameraNote));
    }

    partial void OnCameraLockedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChangeSync));
        _host?.SetCameraLocked(value || !FollowRhino);
    }

    partial void OnFollowRhinoChanged(bool value)
    {
        if (value) WalkMode = false;
        _host?.SetCameraLocked(CameraLocked || !value);
        NotifyCamera();
    }

    partial void OnShadowsChanged(bool value) => PushRenderOptions();
    partial void OnDocumentLightsChanged(bool value) => PushRenderOptions();
    partial void OnWindowPortalsChanged(bool value) => PushRenderOptions();
    partial void OnDocumentGroundChanged(bool value) => PushRenderOptions();
    /// <summary>The render settings for the current mode, style and scene switches (see <see cref="RenderStyle.ToRenderParams"/>).</summary>
    public RenderParams CurrentRenderOptions => CurrentStyle.ToRenderParams(SelectedMode,
        (uint)Math.Clamp(Math.Round(MaxSamples ?? 0), 0, 1_000_000), Math.Clamp(ResolutionScale, 0.1, 4),
        (Shadows ? 0 : RenderFlags.NoShadows) | (DocumentLights ? 0 : RenderFlags.NoLamps) |
        (WindowPortals ? 0 : RenderFlags.NoPortals) | (DocumentGround ? RenderFlags.Ground : 0), _host?.Extents);

    /// <summary>
    /// The sky and sun for the current mode. Photo uses the chosen lighting. Toon and Sketch
    /// light the model from the preset sun at the time of day (or from the camera, which needs
    /// no sky). Other modes keep the chosen lighting, which they do not draw.
    /// </summary>
    private (EnvironmentData Light, bool FollowSun) ModeEnvironment => SelectedMode.UsesKeyLight()
        ? (LightingSource.Local.Resolve(SelectedPreset, TimeOfDay, 0), false)
        : (Lighting.Resolve(SelectedPreset, TimeOfDay, Rotation), Lighting == LightingSource.Rhino);
    private (EnvironmentData Light, bool FollowSun)? _pushedEnvironment;
    private RenderParams? _pushedOptions;

    private void PushEnvironment()
    {
        var env = ModeEnvironment;
        _pushedEnvironment = env;
        _host?.SetEnvironment(env.Light, env.FollowSun);
    }
    private void PushEnvironmentIfChanged()
    {
        if (!_suppressPush && ModeEnvironment != _pushedEnvironment) PushEnvironment();
    }
    private void PushLook() => _host?.SetLook(CurrentStyle.ComposeLook(
        Lighting == LightingSource.Local ? SelectedPreset : Presets.Default, SelectedMode, ExposureEv));
    private void PushRenderOptions()
    {
        var options = CurrentRenderOptions;
        _pushedOptions = options;
        _host?.SetRenderOptions(options);
    }

    // ---- commands ----

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ExportAsync(CancellationToken cancellationToken)
    {
        if (_host is null || IsExporting || !CanUseFrame) return;
        long generation = _syncGeneration;
        try
        {
            var path = PickExportPath is null ? null : await PickExportPath();
            if (string.IsNullOrEmpty(path) || generation != _syncGeneration || !CanUseFrame) return;
            string extension = ExportExr ? ".exr" : ".png";
            if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Choose a filename ending in {extension}.");
            IsExporting = true;
            StatusMessage = ExportExr ? "Preparing EXR…" : "Preparing PNG…";
            var progress = new Progress<string>(s => { if (IsExporting && generation == _syncGeneration) StatusMessage = s; });
            await _host.ExportAsync(path, SelectedExportSize, ExportExr, progress, cancellationToken);
            if (generation == _syncGeneration) StatusMessage = $"Saved {Path.GetFileName(path)}";
        }
        catch (OperationCanceledException ex)
        {
            if (generation == _syncGeneration) StatusMessage = cancellationToken.IsCancellationRequested ? "Export cancelled" : ex.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = "Export failed: " + ex.Message;
        }
        finally { IsExporting = false; }
    }

    // ---- viewport input (from the view) ----

    public void Navigate(NavigateKind kind, double dx, double dy, double viewHeight)
    {
        if (!CanNavigate || _host is null) return;
        _host.Navigate(kind, dx, dy, viewHeight);
        if (kind is NavigateKind.Look or NavigateKind.Orbit) NotifyCamera();
    }

    public void ViewportResized(double width, double height) => _host?.SetViewportSize(width, height);

    private void OnFrameUpdated(IImage image, rs_frame_info info)
    {
        if (!IsDemo && !_hasSnapshot) return;
        if (_deviceInfo != _host?.SessionInfo)
        {
            _deviceInfo = _host?.SessionInfo;
            OnPropertyChanged(nameof(RenderDevice));
            OnPropertyChanged(nameof(DenoiseDevice));
            OnPropertyChanged(nameof(FallbackReason));
        }
        if (StatusMessage == WaitingForPreview) StatusMessage = null;
        if (Frame == null || Camera != _lastCamera) NotifyCamera();
        if (_frameAspect != _host?.FrameAspect)
        {
            _frameAspect = _host?.FrameAspect;
            OnPropertyChanged(nameof(FrameAspect));
        }
        Frame = image;
        if (info.samples == 0)
        {
            SampleCount = "Shaded";
            SampleText = $"Shaded · {info.width}×{info.height}";
            return;
        }
        uint max = CurrentRenderOptions.MaxSamples;
        string samples = max > 0 ? $"{info.samples} / {max}" : $"{info.samples}";
        SampleCount = $"{info.samples} spp";
        SampleText = $"{samples} spp" + (info.denoised != 0 ? " · denoised" : "") + $" · {info.width}×{info.height}";
    }
}
