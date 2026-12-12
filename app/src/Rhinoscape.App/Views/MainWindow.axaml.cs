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
        UpdateThemeLabel();
        SizeChanged += (_, _) => ArrangePanels();

        Viewport.SizeChanged += (_, e) => _vm?.ViewportResized(e.NewSize.Width, e.NewSize.Height);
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
        ArrangePanels();
        if (Viewport.Bounds.Width > 0) _vm.ViewportResized(Viewport.Bounds.Width, Viewport.Bounds.Height);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SyncStatus)) UpdateSyncDot();
        if (e.PropertyName == nameof(MainViewModel.CanNavigate)) UpdateCursor();
        if (e.PropertyName is nameof(MainViewModel.IsAdvancedOpen) or nameof(MainViewModel.IsMaterialsOpen))
            ArrangePanels();
    }

    private bool _lookHidden;

    private void ArrangePanels()
    {
        var width = Bounds.Width > 0 ? Bounds.Width : Width;
        Classes.Set("compact", width < 900);
        Inspector.IsVisible = _vm is { IsAdvancedOpen: true } or { IsMaterialsOpen: true };
        LookPanel.IsVisible = !_lookHidden && !(width < 960 && Inspector.IsVisible);
        PanelToggle.IsChecked = !LookPanel.IsVisible;
        Avalonia.Automation.AutomationProperties.SetName(PanelToggle,
            LookPanel.IsVisible ? "Hide look panel" : "Show look panel");
    }

    private void TogglePanel(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _lookHidden = LookPanel.IsVisible;
        if (!_lookHidden && Bounds.Width < 960 && Inspector.IsVisible) DismissDrawer();
        ArrangePanels();
    }

    private void CloseDrawer(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => DismissDrawer();

    private void DismissDrawer()
    {
        if (_vm == null) return;
        if (_vm.IsMaterialsOpen) MaterialsButton.Focus();
        if (_vm.IsAdvancedOpen) AdvancedButton.Focus();
        _vm.IsMaterialsOpen = false;
        _vm.IsAdvancedOpen = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || !Inspector.IsVisible) return;
        DismissDrawer();
        e.Handled = true;
    }

    private void UpdateThemeLabel()
    {
        bool dark = Application.Current!.RequestedThemeVariant == ThemeVariant.Dark;
        ThemeLabel.Text = dark ? "Light" : "Dark";
        var hint = dark ? "Switch to light theme" : "Switch to dark theme";
        ToolTip.SetTip(ThemeSwitch, hint);
        Avalonia.Automation.AutomationProperties.SetName(ThemeSwitch, hint);
    }

    private void SwitchTheme(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var app = Application.Current!;
        var next = app.RequestedThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
        app.RequestedThemeVariant = next;
        UpdateThemeLabel();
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
