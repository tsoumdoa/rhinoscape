using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.ViewModels;
using Rhinoscape.App.Views;
using Rhinoscape.Protocol;

namespace Rhinoscape.App;

public partial class App : Application
{
    /// <summary>Set by Program before Avalonia starts.</summary>
    public static AppOptions Options { get; set; } = new();

    private RenderController? _renderer;
    private SceneClient? _client;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        RequestedThemeVariant = ThemePreference.Local.Read();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = CreateViewModel();
            desktop.MainWindow = new MainWindow { DataContext = vm };
            if (Options.Pipe != null && Environment.GetEnvironmentVariable("RS_M0_DIR") != null &&
                Environment.GetEnvironmentVariable("RS_SMOKE_RENDER_DIR") != null)
            {
                var window = desktop.MainWindow;
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.Opened += (_, _) =>
                {
                    _renderer?.SetViewportSize(1280, 720);
                    window.Hide();
                };
            }
            desktop.Exit += (_, _) => Shutdown();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void Shutdown()
    {
        if (_client is not null)
        {
            // Goodbye to the plugin, bounded so a stuck pipe cannot hang exit.
            try { _client.StopAsync("app closing").Wait(TimeSpan.FromSeconds(2)); } catch { /* exiting */ }
            _client.Dispose();
            _client = null;
        }
        _renderer?.Dispose();
        _renderer = null;
    }

    private MainViewModel CreateViewModel()
    {
        var o = Options;
        if (!CoreLibrary.TryLoad())
            return new MainViewModel(null, SyncStatus.Disconnected,
                "Render core not found. Build core/ or pass --core <dir>.");

        CoreSession? session = null;
        try
        {
            var device = o.Device;
            if (o.Pipe != null && Environment.GetEnvironmentVariable("RS_M0_DIR") != null &&
                Environment.GetEnvironmentVariable("RS_M0_DEVICE") is "cpu")
                device = RsDeviceKind.Cpu;
            session = CoreSession.Create(new SessionOptions(o.Backend, device));
            var preset = Presets.Default;
            bool connected = o.Pipe is not null;
            if (connected)
            {
                _renderer = RenderController.CreateConnected(session);
                session.SetLook(Presets.ComposeLook(preset, o.Mode, 0).ToNative());
            }
            else if (o.Demo)
            {
                _renderer = RenderController.CreateDemo(session, preset.Environment(preset.DefaultHour),
                    Presets.ComposeLook(preset, o.Mode, 0));
            }
            else
            {
                _renderer = RenderController.CreateConnected(session); // idle until a pipe exists
            }

            var vm = new MainViewModel(_renderer,
                connected ? SyncStatus.Connecting : o.Demo ? SyncStatus.Demo : SyncStatus.Disconnected,
                connected ? "Connecting to Rhino…" : o.Demo ? null : "Not connected to Rhino. Run RhinoscapeOpen in Rhino, or start with --demo.");
            _renderer.Error += msg => vm.StatusMessage = msg;
            string? lastRenderError = null;
            _renderer.RenderErrorChanged += error =>
            {
                if (error != null) vm.StatusMessage = lastRenderError = "Render stopped: " + error;
                else if (vm.StatusMessage == lastRenderError) vm.StatusMessage = null;
            };
            vm.SelectedMode = o.Mode;
            if (vm.LightingSources.Contains(o.Lighting)) vm.Lighting = o.Lighting;
            else vm.StatusMessage = "Requested lighting is unavailable. Using preset lighting.";
            vm.Rotation = o.Rotation;
            vm.Shadows = !o.Flags.HasFlag(RenderFlags.NoShadows);
            vm.TransparentBackground = o.Flags.HasFlag(RenderFlags.Transparent);
            var diagram = Environment.GetEnvironmentVariable("RS_SMOKE_DIAGRAM");
            if (Environment.GetEnvironmentVariable("RS_M0_DIR") != null &&
                Environment.GetEnvironmentVariable("RS_M0_CASE") is "stress" or "locked")
                vm.MaxSamples = 8;
            if (Environment.GetEnvironmentVariable("RS_M0_DIR") != null &&
                Environment.GetEnvironmentVariable("RS_SMOKE_SUN") == "1")
                vm.Lighting = LightingSource.Rhino;
            if (Environment.GetEnvironmentVariable("RS_M0_DIR") != null && diagram is "Clay" or "Line" or "Paper" or "Muted" or "Photo")
            {
                vm.SelectedMode = Enum.Parse<ViewMode>(diagram);
                vm.Lighting = LightingSource.Local;
                vm.MaxSamples = diagram == "Photo" ? 64 : 16;
                if (diagram == "Photo")
                    vm.SelectedPresetItem = vm.PresetItems.Single(item =>
                        item.Preset.Id == Environment.GetEnvironmentVariable("RS_SMOKE_PRESET"));
            }
            vm.Initialize();
            // F8: the curated material library (read from the Materials folder next to the app).
            if (connected)
            {
                vm.MaterialLibrary = new MaterialLibraryViewModel(Library.LoadedLibrary.Load());
                StartClient(o.Pipe!, vm);
            }
            return vm;
        }
        catch (CoreException ex)
        {
            if (_renderer is not null) _renderer.Dispose(); else session?.Dispose();
            _renderer = null;
            return new MainViewModel(null, SyncStatus.Disconnected, "Render core failed to start: " + ex.Message);
        }
    }

    private void StartClient(string pipe, MainViewModel vm)
    {
        ISceneSink sink = _renderer!.Remote!;
        if (Environment.GetEnvironmentVariable("RS_SMOKE_RENDER_DIR") is { Length: > 0 } dir)
            sink = Smoke.LiveFrameProbe.Attach(_renderer, vm, dir);
        var layerDirectory = new Library.LayerDirectorySink(sink); // F8: session layer ids for material targets
        sink = layerDirectory;
        var client = new SceneClient(pipe, sink, new SceneClientOptions
        {
            AppVersion = typeof(App).Assembly.GetName().Version?.ToString() ?? "0.0.1",
            Log = s => System.Diagnostics.Trace.WriteLine("protocol: " + s),
        });
        // Client events arrive on pipe threads; the view model lives on the UI thread.
        void Ui(Action a) => Dispatcher.UIThread.Post(a);
        _renderer.Remote!.LayerPathsChanged += paths => Ui(() => vm.RefreshLayers(paths));
        vm.GhostChanged += _renderer.SetGhost;
        client.StateChanged += s => Ui(() =>
        {
            switch (s)
            {
                case ClientState.Connecting or ClientState.Handshaking:
                    if (vm.SyncStatus != SyncStatus.Disconnected) vm.SetSync(SyncStatus.Connecting);
                    break;
                case ClientState.Disconnected or ClientState.Stopped:
                    if (vm.SyncStatus != SyncStatus.Disconnected) vm.SetSync(SyncStatus.Disconnected);
                    break;
            }
        });
        client.Connected += w => Ui(() => vm.SetSync(SyncStatus.Connected, w.DocumentName));
        client.Disconnected += info => Ui(() =>
        {
            vm.SetSync(SyncStatus.Disconnected);
            if (info.Clean)
            {
                // An intentional Close or document shutdown ends this window. A broken
                // connection still retries and gets a fresh snapshot.
                (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
                return;
            }
            vm.StatusMessage = "Connection lost. Reconnecting to Rhino…";
        });
        client.SnapshotRequested += (_, _) => Ui(() => vm.WaitForSnapshot("Updating the scene from Rhino…"));
        client.ErrorReceived += e => Ui(() =>
        {
            if (e.Code == ErrorCode.VersionMismatch)
            {
                vm.SetSync(SyncStatus.Disconnected);
                vm.StatusMessage = "Update the Rhino plugin and app together, then reopen Rhinoscape.";
                _ = client.StopAsync("version mismatch");
            }
            else vm.StatusMessage = $"Rhino: {e.Message}";
        });
        client.Committed += (_, snapshot) => { if (snapshot) Ui(vm.SnapshotReceived); };
        Sync.NamedViewLink.Attach(client, vm, Ui); // F10: settings per Rhino named view
        if (vm.MaterialLibrary is { } library) Sync.MaterialLibrarySession.Attach(client, library, layerDirectory, Ui); // F8
        _client = client;
        client.Start();
    }
}
