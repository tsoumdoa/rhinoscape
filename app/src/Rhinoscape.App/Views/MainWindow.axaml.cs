using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.ViewModels;

namespace Rhinoscape.App.Views;

public partial class MainWindow : Window
{
    private Point? _lastPointer;
    private MainViewModel? _vm;

    private readonly ThemePreference _theme;

    public MainWindow() : this(ThemePreference.Local) { }

    internal MainWindow(ThemePreference theme)
    {
        _theme = theme;
        InitializeComponent();
        UpdateThemeHint();
        Workspace.SizeChanged += (_, _) => UpdateWorkspaceSize();
        Viewport.DoubleTapped += (_, _) => SetFocusView(false);
        Viewport.PointerPressed += OnPointerPressed;
        Viewport.PointerMoved += OnPointerMoved;
        Viewport.PointerReleased += (_, _) => _lastPointer = null;
        Viewport.PointerCaptureLost += (_, _) => _lastPointer = null;
        Viewport.PointerWheelChanged += (_, e) =>
        {
            if (_vm?.CanNavigate != true) return;
            _vm.Navigate(NavigateKind.Zoom, 0, e.Delta.Y, Viewport.Bounds.Height);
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
        UpdateSyncDot();
        UpdateCursor();
        UpdateWorkspaceSize();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SyncStatus)) UpdateSyncDot();
        if (e.PropertyName == nameof(MainViewModel.CanNavigate)) UpdateCursor();
        if (e.PropertyName == nameof(MainViewModel.CanUseFrame) && _vm?.CanUseFrame != true)
            SetFocusView(false);
    }

    private void UpdateWorkspaceSize()
    {
        // Only a window resize changes the render target. Fit the same frame into
        // the remaining space when a drawer opens or the toolbar is hidden.
        var size = Workspace.Bounds;
        if (size.Width <= 0 || size.Height <= Toolbar.Height) return;
        Classes.Set("shortStats", size.Width < 1190);
        Classes.Set("compact", size.Width < 1010);
        Classes.Set("narrow", size.Width < 860);
        _vm?.ViewportResized(size.Width, size.Height - Toolbar.Height);
    }

    private void CloseDrawer(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => DismissDrawer();

    private void DismissDrawer()
    {
        if (_vm == null) return;
        if (_vm.IsMaterialsOpen) MaterialsButton.Focus();
        if (_vm.IsAdvancedOpen) AdvancedButton.Focus();
        if (_vm.IsLookOpen) PanelToggle.Focus();
        _vm.ActivePanel = WorkspacePanel.None;
    }

    private void EnterFocusView(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SetFocusView(true);

    private void SetFocusView(bool focus)
    {
        if (focus != Toolbar.IsVisible) return;
        if (focus && _vm is not { CanUseFrame: true, IsExporting: false }) return;
        Toolbar.IsVisible = !focus;
        DrawerHost.IsVisible = !focus;
        if (focus) Viewport.Focus();
        else FocusButton.Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.F11) SetFocusView(Toolbar.IsVisible);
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

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm?.CanNavigate != true) return;
        _lastPointer = e.GetPosition(Viewport);
        e.Pointer.Capture(Viewport);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_lastPointer is not { } last || _vm is null) return;
        var p = e.GetPosition(Viewport);
        var props = e.GetCurrentPoint(Viewport).Properties;
        double dx = p.X - last.X, dy = p.Y - last.Y;
        _lastPointer = p;
        if (props.IsLeftButtonPressed && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            _vm.Navigate(NavigateKind.Orbit, dx, dy, Viewport.Bounds.Height);
        else if (props.IsRightButtonPressed || props.IsMiddleButtonPressed || props.IsLeftButtonPressed)
            _vm.Navigate(NavigateKind.Pan, dx, dy, Viewport.Bounds.Height);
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
