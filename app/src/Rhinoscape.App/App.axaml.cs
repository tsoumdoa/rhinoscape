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

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = CreateViewModel();
            desktop.MainWindow = new MainWindow { DataContext = vm };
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
            session = CoreSession.Create(new SessionOptions(o.Backend, o.Device));
            var preset = Presets.Default;
            bool connected = o.Pipe is not null;
            if (connected)
            {
                _renderer = RenderController.CreateConnected(session);
                session.SetLook(Presets.ComposeLook(preset, ViewMode.Photo, 0).ToNative());
            }
            else if (o.Demo)
            {
                _renderer = RenderController.CreateDemo(session, preset.Environment(preset.DefaultHour),
                    Presets.ComposeLook(preset, ViewMode.Photo, 0));
            }
            else
            {
                _renderer = RenderController.CreateConnected(session); // idle until a pipe exists
            }

            var vm = new MainViewModel(_renderer,
                connected ? SyncStatus.Connecting : o.Demo ? SyncStatus.Demo : SyncStatus.Disconnected,
                connected ? $"Connecting to {o.Pipe}…" : o.Demo ? null : "Not connected to Rhino. Run RhinoscapeOpen in Rhino, or start with --demo.");
            _renderer.Error += msg => vm.StatusMessage = msg;
            vm.Initialize();

            if (connected) StartClient(o.Pipe!, vm);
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
        var client = new SceneClient(pipe, _renderer!.Remote!, new SceneClientOptions
        {
            AppVersion = typeof(App).Assembly.GetName().Version?.ToString() ?? "0.0.1",
            Log = s => System.Diagnostics.Trace.WriteLine("protocol: " + s),
        });
        // Client events arrive on pipe threads; the view model lives on the UI thread.
        void Ui(Action a) => Dispatcher.UIThread.Post(a);
        client.StateChanged += s => Ui(() =>
        {
            switch (s)
            {
                case ClientState.Connecting or ClientState.Handshaking:
                    if (vm.SyncStatus != SyncStatus.Disconnected) vm.SetSync(SyncStatus.Connecting);
                    break;
                case ClientState.Disconnected or ClientState.Stopped:
                    vm.SetSync(SyncStatus.Disconnected);
                    break;
            }
        });
        client.Connected += w => Ui(() => vm.SetSync(SyncStatus.Connected, w.DocumentName));
        client.Disconnected += info => Ui(() => { vm.SetSync(SyncStatus.Disconnected); vm.StatusMessage = "Disconnected from Rhino; reconnecting…"; });
        client.SnapshotRequested += (reason, _) => Ui(() => vm.StatusMessage = "Resyncing: " + reason);
        client.ErrorReceived += e => Ui(() => vm.StatusMessage = $"Rhino: {e.Code} {e.Message}");
        client.Committed += (_, snapshot) => { if (snapshot) Ui(() => vm.StatusMessage = null); };
        _client = client;
        client.Start();
    }
}
