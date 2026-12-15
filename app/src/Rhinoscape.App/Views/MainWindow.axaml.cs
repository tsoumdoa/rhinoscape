using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.ViewModels;

namespace Rhinoscape.App.Views;

public partial class MainWindow : Window
{
    private Point? _lastPointer;
    private readonly HashSet<Key> _held = [];
    private readonly DispatcherTimer _movement = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private long _lastMove;
    private KeyModifiers _modifiers;
    private MainViewModel? _vm;

    private readonly ThemePreference _theme;

    public MainWindow() : this(ThemePreference.Local) { }

    internal MainWindow(ThemePreference theme)
    {
        _theme = theme;
        InitializeComponent();
        UpdateThemeHint();
        // UniformGrid has no horizontal selection navigation of its own.
        foreach (var strip in new[] { ModeStrip, DragTools })
        {
            strip.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (strip.ItemCount == 0 || e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right)) return;
                int next = Math.Clamp(strip.SelectedIndex + (e.Key == Key.Left ? -1 : 1), 0, strip.ItemCount - 1);
                strip.SelectedIndex = next;
                strip.ContainerFromIndex(next)?.Focus(NavigationMethod.Directional);
                e.Handled = true;
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        Workspace.SizeChanged += (_, _) => UpdateWorkspaceSize();
        _movement.Tick += (_, _) => MoveCamera();
        Viewport.LostFocus += (_, _) => StopMoving();
        Deactivated += (_, _) => StopMoving();
        Closed += (_, _) => StopMoving();
        DragTools.SelectionChanged += (_, _) =>
        {
            if (_vm?.BeginNavigation() == true) Viewport.Focus();
        };
        Viewport.PointerPressed += OnPointerPressed;
        Viewport.PointerMoved += OnPointerMoved;
        Viewport.PointerReleased += (_, _) => _lastPointer = null;
        Viewport.PointerCaptureLost += (_, _) => _lastPointer = null;
        Viewport.PointerWheelChanged += (_, e) =>
        {
            if (_vm == null || FramePoint(e.GetPosition(Viewport)) is not { } p) return;
            _vm.ZoomAt(e.Delta.Y, p.X, p.Y);
            e.Handled = true;
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = DataContext as MainViewModel;
        if (_vm is null) return;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.PickExportPath = PickExportPathAsync;
        NavigationTools.IsVisible = Toolbar.IsVisible && _vm.CanUseFrame;
        UpdateSyncDot();
        UpdateCursor();
        UpdateWorkspaceSize();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SyncStatus)) UpdateSyncDot();
        if (e.PropertyName == nameof(MainViewModel.CanNavigate))
        {
            UpdateCursor();
            if (_vm?.CanNavigate != true) StopMoving();
        }
        if (e.PropertyName == nameof(MainViewModel.FollowRhino) && _vm?.FollowRhino == false)
            Viewport.Focus();
        if (e.PropertyName == nameof(MainViewModel.CanUseFrame))
        {
            if (_vm?.CanUseFrame != true) SetFocusView(false);
            NavigationTools.IsVisible = Toolbar.IsVisible && _vm?.CanUseFrame == true;
        }
    }

    private void UpdateWorkspaceSize()
    {
        // Only a window resize changes the render target. Fit the same frame into
        // the remaining space when a drawer opens or the toolbar is hidden.
        var size = Workspace.Bounds;
        if (size.Width <= 0 || size.Height <= Toolbar.Height) return;
        Classes.Set("short", size.Height < 500);
        Classes.Set("shortStats", size.Width < 1190);
        Classes.Set("compact", size.Width < 1010);
        Classes.Set("narrow", size.Width < 860);
        _vm?.ViewportResized(size.Width, size.Height - Toolbar.Height);
    }

    private void DismissDrawer()
    {
        if (_vm == null) return;
        if (_vm.IsMaterialsOpen) MaterialsButton.Focus();
        if (_vm.IsAdvancedOpen) AdvancedButton.Focus();
        if (_vm.IsLookOpen) PanelToggle.Focus();
        _vm.ActivePanel = WorkspacePanel.None;
    }

    private void EnterFocusView(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SetFocusView(true);

    private void ChooseMode(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm != null && sender is Button { Tag: Look.ViewMode mode }) _vm.SelectedMode = mode;
        MoreModes.Flyout?.Hide();
    }

    // An unfinished colour is dropped when the field loses focus: it shows the colour in use.
    private void ColourFieldLostFocus(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _vm?.RefreshColourText();

    private void SetFocusView(bool focus)
    {
        if (focus != Toolbar.IsVisible) return;
        if (focus && _vm is not { CanUseFrame: true, IsExporting: false }) return;
        Toolbar.IsVisible = !focus;
        DrawerHost.IsVisible = !focus;
        NavigationTools.IsVisible = !focus && _vm?.CanUseFrame == true;
        if (focus) Viewport.Focus();
        else FocusButton.Focus();
    }

    private void StopMoving()
    {
        _movement.Stop();
        _held.Clear();
        _lastPointer = null;
    }

    private void MoveCamera()
    {
        if (_vm?.CanNavigate != true || !Viewport.IsFocused) { StopMoving(); return; }
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Min(.1, Stopwatch.GetElapsedTime(_lastMove, now).TotalSeconds);
        _lastMove = now;
        double speed = _modifiers.HasFlag(KeyModifiers.Control) ? .25 : _modifiers.HasFlag(KeyModifiers.Shift) ? 4 : 1;
        int Axis(Key positive, Key negative) => (_held.Contains(positive) ? 1 : 0) - (_held.Contains(negative) ? 1 : 0);
        int forward = Axis(Key.W, Key.S), right = Axis(Key.D, Key.A), up = Axis(Key.E, Key.Q);
        if (forward != 0 || right != 0 || up != 0) _vm.Move(forward, right, up, dt * speed);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        _modifiers = e.KeyModifiers;
        if (!_held.Contains(e.Key)) return;
        if (_movement.IsEnabled) MoveCamera();
        _held.Remove(e.Key);
        if (_held.Count == 0 || (_held.Count == 1 && _held.Contains(Key.Space))) _movement.Stop();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        _modifiers = e.KeyModifiers;
        if (Viewport.IsFocused && e.Key == Key.F && e.KeyModifiers == KeyModifiers.None)
        {
            _vm?.ZoomExtents();
            e.Handled = true;
            return;
        }
        if (Viewport.IsFocused && _vm != null && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) &&
            (_vm.CanNavigate || (e.Key == Key.Space && _vm.BeginNavigation())) &&
            e.Key is Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E or Key.Space)
        {
            if (_held.Add(e.Key))
            {
                if (e.Key == Key.Space) _vm.WalkMode = !_vm.WalkMode;
                else if (!_movement.IsEnabled)
                {
                    _lastMove = Stopwatch.GetTimestamp();
                    _movement.Start();
                }
            }
        }
        else if (e.Key == Key.F11) SetFocusView(Toolbar.IsVisible);
        else if (e.Key == Key.Escape && !Toolbar.IsVisible) SetFocusView(false);
        else if (e.Key == Key.Escape && Inspector.IsVisible) DismissDrawer();
        else return;
        e.Handled = true;
    }

    private void DismissNotice(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm is { HasNotice: true, IsExporting: false }) _vm.StatusMessage = null;
        StatusButton.Flyout?.Hide();
    }

    private void UpdateThemeHint()
    {
        bool dark = Application.Current!.RequestedThemeVariant == ThemeVariant.Dark;
        var hint = dark ? "Switch to light theme" : "Switch to dark theme";
        ToolTip.SetTip(ThemeSwitch, hint);
        Avalonia.Automation.AutomationProperties.SetName(ThemeSwitch, hint);
    }

    private void SwitchTheme(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var app = Application.Current!;
        var next = app.RequestedThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
        app.RequestedThemeVariant = next;
        UpdateThemeHint();
        UpdateSyncDot();
        if (!_theme.Save(next) && _vm != null)
            _vm.StatusMessage = "Theme changed for this session. Could not save the preference.";
    }

    private static readonly Cursor MoveCursor = new(StandardCursorType.SizeAll);
    private void UpdateCursor() => Viewport.Cursor = _vm?.CanNavigate == true ? MoveCursor : Cursor.Default;

    private void UpdateSyncDot()
    {
        SyncDot.Fill = _vm?.SyncStatus switch
        {
            SyncStatus.Connected => new SolidColorBrush(Color.Parse(ActualThemeVariant == ThemeVariant.Dark ? "#89C6A0" : "#357756")),
            SyncStatus.Demo => new SolidColorBrush(Color.Parse(ActualThemeVariant == ThemeVariant.Dark ? "#DCBD79" : "#977326")),
            SyncStatus.Connecting => new SolidColorBrush(Color.Parse("#8A8D93")),
            _ => new SolidColorBrush(Color.Parse("#B85C5C")),
        };
    }

    private void MatchRhinoView(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ProjectionButton.Flyout?.Hide();
        _vm?.MatchRhinoView();
        Viewport.Focus();
    }

    private void ChooseProjection(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ProjectionButton.Flyout?.Hide();
        if (sender is Button { Tag: string tag }) _vm?.SetProjection(Enum.Parse<Projection>(tag));
        Viewport.Focus();
    }

    private void ChooseView(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ProjectionButton.Flyout?.Hide();
        if (sender is Button { Content: string label })
            _vm?.Orient(label == "Isometric" ? new Vec3(1, -1, 1) :
                ViewCube.Faces.Single(face => face.Label == label).Normal);
        Viewport.Focus();
    }

    private void FitScene(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _vm?.ZoomExtents();
        Viewport.Focus();
    }

    // The camera's own frame inside the pane. The render around it is the same
    // view continued, so pointer positions outside the frame stay valid.
    private Rect FrameRect() => RenderController.FrameIn(Viewport.Bounds.Size, _vm?.Frame?.Size, _vm?.FrameAspect);

    private Point? FramePoint(Point pointer)
    {
        var frame = FrameRect();
        if (frame.Height <= 0) return null;
        var offset = pointer - frame.Center;
        return new Point(offset.X / frame.Height, -offset.Y / frame.Height);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm == null) return;
        Viewport.Focus();
        var pos = e.GetPosition(Viewport);
        if (e.ClickCount == 2 && e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed)
        {
            if (!_vm.CanChangeSync || FramePoint(pos) is not { } p || !_vm.FrameObject(p.X, p.Y))
                SetFocusView(false);
            e.Handled = true;
            return;
        }
        if (!_vm.CanChangeSync) return;
        _lastPointer = pos;
        e.Pointer.Capture(Viewport);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_lastPointer is not { } last || _vm is null) return;
        var p = e.GetPosition(Viewport);
        var props = e.GetCurrentPoint(Viewport).Properties;
        double dx = p.X - last.X, dy = p.Y - last.Y;
        if (dx == 0 && dy == 0 || !(props.IsLeftButtonPressed || props.IsMiddleButtonPressed || props.IsRightButtonPressed)) return;
        if (!_vm.BeginNavigation()) return;
        _lastPointer = p;
        var tool = props.IsRightButtonPressed || props.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            ? NavigateKind.Pan : e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? NavigateKind.Orbit :
            DragTools.SelectedIndex switch { 1 => NavigateKind.Pan, 2 => NavigateKind.Look, _ => NavigateKind.Orbit };
        _vm.Navigate(tool, dx, dy, FrameRect().Height);
    }

    private async Task<string?> PickExportPathAsync()
    {
        string ext = _vm?.ExportExr == true ? "exr" : "png";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export image",
            SuggestedFileName = $"rhinoscape-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}",
            DefaultExtension = ext,
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(ext == "exr" ? "OpenEXR with passes" : "PNG image") { Patterns = [$"*.{ext}"] }],
        });
        return file?.TryGetLocalPath();
    }

    private void OpenNotices(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "ThirdPartyNotices", "index.txt");
            if (!File.Exists(path)) throw new FileNotFoundException("Third-party notices are missing from this build.");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { if (_vm != null) _vm.StatusMessage = ex.Message; }
    }
}
