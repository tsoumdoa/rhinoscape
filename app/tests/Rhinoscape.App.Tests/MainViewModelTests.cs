using Avalonia.Media;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.ViewModels;

namespace Rhinoscape.App.Tests;

public class MainViewModelTests
{
    internal sealed class FakeHost : IRenderHost
    {
        public List<EnvironmentData> Environments { get; } = [];
        public List<LookData> Looks { get; } = [];
        public List<RenderParams> Options { get; } = [];
        public List<NavigateKind> Navigations { get; } = [];

        public event Action<IImage, rs_frame_info>? FrameUpdated;
        public void PublishFrame() => FrameUpdated?.Invoke(new DrawingImage(), default);
        public SessionInfo? SessionInfo { get; set; } = new(RsBackendKind.Reference, RsDeviceKind.Cpu, "Test CPU", RsDenoiserDevice.Off);
        public bool FollowSun { get; private set; }
        public void SetEnvironment(EnvironmentData environment, bool followRhinoSun = false)
        {
            Environments.Add(environment);
            FollowSun = followRhinoSun;
        }
        public void SetLook(LookData look) => Looks.Add(look);
        public void SetRenderOptions(RenderParams options) => Options.Add(options);
        public List<(double Width, double Height)> ViewportSizes { get; } = [];
        public void SetViewportSize(double width, double height) => ViewportSizes.Add((width, height));
        public CameraData? Camera { get; private set; } = new OrbitCamera().ToCameraData();
        public double? Floor { get; set; }
        public double? GroundHeight(Vec3 eye) => Floor;
        public void SetLocalCamera(CameraData camera) => Camera = camera;
        public void Navigate(NavigateKind kind, double dx, double dy, double viewHeight) => Navigations.Add(kind);
        public List<bool> CameraLocks { get; } = [];
        public void SetCameraLocked(bool locked) => CameraLocks.Add(locked);
        public Task<string> ExportAsync(string path, ExportSize size, bool exr, IProgress<string>? progress = null,
                                           CancellationToken cancellationToken = default) => Task.FromResult(path);

        public void Reset() { Environments.Clear(); Looks.Clear(); Options.Clear(); Navigations.Clear(); }
    }

    [Fact]
    public void Recovery_updates_device_and_denoiser_on_the_first_new_frame()
    {
        var host = new FakeHost { SessionInfo = new(RsBackendKind.Cycles, RsDeviceKind.Hip, "Radeon", RsDenoiserDevice.Gpu) };
        var vm = new MainViewModel(host, SyncStatus.Demo);
        Assert.Contains("Radeon", vm.RenderDevice);
        Assert.Null(vm.FallbackReason);
        host.SessionInfo = new(RsBackendKind.Cycles, RsDeviceKind.Cpu, "Ryzen", RsDenoiserDevice.Cpu, "Recovered on CPU.");
        host.PublishFrame();
        Assert.Contains("Ryzen", vm.RenderDevice);
        Assert.Equal("Cpu", vm.DenoiseDevice);
        Assert.Equal("Recovered on CPU.", vm.FallbackReason);
    }

    private static (MainViewModel Vm, FakeHost Host) Create()
    {
        var host = new FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Demo);
        vm.Initialize();
        return (vm, host);
    }

    [Fact]
    public void Walk_sets_eye_level_once_and_preserves_view_direction()
    {
        var (vm, host) = Create();
        var initial = host.Camera!;
        vm.WalkMode = true;
        Assert.Equal(initial, host.Camera);
        vm.WalkMode = false;
        host.Floor = -2;
        vm.WalkMode = true;
        var walk = host.Camera!;
        Assert.Equal(-.35, walk.Eye.Z, 8);
        Assert.Equal(initial.Eye.X, walk.Eye.X);
        Assert.Equal(initial.Eye.Y, walk.Eye.Y);
        Assert.Equal(0, (ViewCamera.Forward(initial) - ViewCamera.Forward(walk)).Length, 8);
        vm.WalkMode = false;
        Assert.Equal(walk, host.Camera);
    }

    [Fact]
    public void Lighting_sources_preserve_local_time_exposure_and_rotation()
    {
        var host = new FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Connected);
        vm.Initialize();
        Assert.Contains(LightingSource.Rhino, vm.LightingSources);
        Assert.DoesNotContain(LightingSource.Rhino, Create().Vm.LightingSources);
        Assert.DoesNotContain(vm.LightingSources, s => s.Asset != null); // reference only
        vm.SelectedPresetItem = vm.PresetItems.Single(p => p.Preset == Presets.GoldenHour);
        vm.TimeOfDay = 17;
        vm.ExposureEv = 1.25;
        vm.Lighting = LightingSource.Rhino;
        Assert.True(host.FollowSun);
        Assert.True(vm.ShowSun);
        Assert.False(vm.ShowPresets);
        vm.Lighting = LightingSource.Panoramas[0];
        vm.Rotation = 125;
        Assert.False(host.FollowSun);
        Assert.True(vm.ShowRotation);
        Assert.Equal(125f, host.Environments[^1].HdriRotationDeg);
        vm.SelectedMode = ViewMode.Muted;
        Assert.False(vm.ShowRotation);
        vm.SelectedMode = ViewMode.Photo;
        Assert.True(vm.ShowRotation);
        vm.Lighting = LightingSource.Local;
        Assert.True(vm.ShowPresets);
        Assert.Equal(17, vm.TimeOfDay);
        Assert.Equal(1.25, vm.ExposureEv);
        Assert.Equal(Presets.GoldenHour.Environment(17), host.Environments[^1]);
    }

    [Fact]
    public void Bundled_environments_are_available_to_cycles_and_cli()
    {
        Assert.Equal(6, LightingSource.Panoramas.Count);
        foreach (var item in LightingSource.Panoramas)
        {
            var parsed = AppOptions.Parse(["--rotation", "90", "--lighting", item.Id]);
            Assert.Equal(item, parsed.Lighting);
            Assert.Equal(90, parsed.Rotation);
            Assert.True(File.Exists(item.PathOnDisk));
        }
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--lighting", "rhino"]));
        Assert.Equal(LightingSource.Local, AppOptions.Parse(["--pipe", "test"]).Lighting);
        Assert.Equal(LightingSource.Rhino, AppOptions.Parse(["--pipe", "test", "--lighting", "rhino"]).Lighting);
        Assert.Equal(LightingSource.Local, AppOptions.Parse(["--pipe", "test", "--lighting", "preset"]).Lighting);
        Assert.Equal(LightingSource.Local, AppOptions.Parse(["--pipe", "test", "--mode", "Line"]).Lighting);
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--lighting", "sunset", "--rotation", "NaN"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--lighting", "studio", "--backend", "reference"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--lighting", "cloudy", "--mode", "line"]));
    }

    [Fact]
    public void Line_keeps_layer_colours_independent_of_lighting_and_restores_the_preset()
    {
        var (vm, host) = Create();
        vm.SelectedPresetItem = vm.PresetItems.Single(p => p.Preset == Presets.GoldenHour);
        vm.SelectedMode = ViewMode.Line;
        Assert.False(vm.UsesLighting);
        Assert.Equal(new LookData(0, AutoExposure: false, View: RsViewTransform.Standard), host.Looks[^1]);
        vm.SelectedMode = ViewMode.Photo;
        Assert.True(vm.UsesLighting);
        Assert.Equal(Presets.GoldenHour.Look, host.Looks[^1]);
    }

    [Fact]
    public async Task Export_reports_a_mismatched_extension_or_picker_failure()
    {
        var (vm, _) = Create();
        vm.Frame = new DrawingImage();
        vm.ExportExr = true;
        vm.PickExportPath = () => Task.FromResult<string?>("image.png");
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Contains(".exr", vm.StatusMessage);
        vm.PickExportPath = () => throw new IOException("Picker unavailable");
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Contains("Picker unavailable", vm.StatusMessage);
        Assert.False(vm.IsExporting);
    }

    [Fact]
    public void Output_flags_are_independent_and_exr_always_requests_a_fresh_render()
    {
        var (vm, host) = Create();
        vm.Background = BackgroundKind.Transparent;
        Assert.Equal(RenderFlags.Transparent, host.Options[^1].Flags);
        vm.Shadows = false;
        Assert.Equal(RenderFlags.Transparent | RenderFlags.NoShadows, host.Options[^1].Flags);
        vm.ExportExr = true;
        Assert.DoesNotContain(vm.ExportSizes, x => x.IsCurrentFrame);
        Assert.False(vm.SelectedExportSize.IsCurrentFrame);
        vm.SelectedMode = ViewMode.Muted;
        Assert.False(vm.UsesLighting);
        // Muted takes its sunless sky from the core; the preset's environment stays as it was pushed.
        Assert.Equal(Presets.Default.Environment(Presets.Default.DefaultHour).SunStrength, host.Environments[^1].SunStrength);
    }

    [Fact]
    public void First_run_is_Photo_with_Morning_sun_and_pushes_everything_once()
    {
        var (vm, host) = Create();
        Assert.Equal(ViewMode.Photo, vm.SelectedMode);
        Assert.Same(Presets.MorningSun, vm.SelectedPreset);
        Assert.Equal(Presets.MorningSun.DefaultHour, vm.TimeOfDay);
        Assert.Equal(0, vm.ExposureEv);
        Assert.Single(host.Environments);
        Assert.Single(host.Looks);
        Assert.Single(host.Options);
        Assert.Equal(EnvironmentKind.SunSky, host.Environments[0].Kind);
        Assert.True(host.Environments[0].SunStrength > 0, "the first picture is sunlit");
        Assert.Equal(ViewMode.Photo, host.Options[0].Mode);
        Assert.False(vm.IsAdvancedOpen);
        Assert.Equal("Test CPU (Cpu, Reference)", vm.RenderDevice);
        Assert.Equal("Off", vm.DenoiseDevice);
    }

    [Fact]
    public void Selecting_a_preset_sets_environment_and_look_together_and_resets_time_and_exposure()
    {
        var (vm, host) = Create();
        vm.ExposureEv = 1.5;
        vm.TimeOfDay = 8;
        host.Reset();

        vm.SelectedPresetItem = vm.PresetItems.Single(p => p.Preset == Presets.GoldenHour);

        Assert.Equal(Presets.GoldenHour.DefaultHour, vm.TimeOfDay);
        Assert.Equal(0, vm.ExposureEv);
        var env = Assert.Single(host.Environments);
        var look = Assert.Single(host.Looks);
        Assert.Empty(host.Options); // a preset never restarts with new render options
        Assert.Equal(EnvironmentKind.SunSky, env.Kind);
        Assert.True(env.SunDirection.Z < 0.35, "golden hour sun is low");
        Assert.True(env.SunDirection.Z > 0, "golden hour sun is above the horizon");
        Assert.True(look.WhiteBalanceK > 6500, "golden hour is warm");
        Assert.Equal(Presets.GoldenHour.Look.ExposureEv, look.ExposureEv);
    }

    [Fact]
    public void Exposure_changes_only_the_look()
    {
        var (vm, host) = Create();
        host.Reset();
        vm.ExposureEv = -1;
        Assert.Empty(host.Environments);
        Assert.Empty(host.Options);
        Assert.Equal(-1f + Presets.Default.Look.ExposureEv, Assert.Single(host.Looks).ExposureEv);
        Assert.Equal("−1.0 EV", vm.ExposureText);
    }

    [Fact]
    public void Time_of_day_changes_only_the_environment_and_moves_the_sun()
    {
        var (vm, host) = Create();
        vm.SelectedPresetItem = vm.PresetItems.Single(p => p.Preset == Presets.MorningSun);
        host.Reset();

        vm.TimeOfDay = 12;
        vm.TimeOfDay = 17;

        Assert.Empty(host.Looks);
        Assert.Equal(2, host.Environments.Count);
        var noon = host.Environments[0].SunDirection;
        var late = host.Environments[1].SunDirection;
        Assert.True(noon.Z > late.Z, "sun is higher at noon");
        Assert.True(noon.Y < 0, "noon sun is to the south (-Y)");
        Assert.True(late.X < 0, "afternoon sun is in the west (-X)");
        Assert.Equal("17:00", vm.TimeOfDayText);
    }

    [Fact]
    public void Diagram_modes_restart_with_the_mode_and_drop_grain_and_vignette()
    {
        var (vm, host) = Create();
        vm.SelectedPresetItem = vm.PresetItems.Single(p => p.Preset == Presets.GoldenHour);
        host.Reset();

        vm.SelectedMode = ViewMode.Line;

        Assert.Equal(ViewMode.Line, Assert.Single(host.Options).Mode);
        var look = Assert.Single(host.Looks);
        Assert.Equal(0f, look.Grain);
        Assert.Equal(0f, look.Vignette);
        Assert.Empty(host.Environments);

        host.Reset();
        vm.SelectedMode = ViewMode.Photo;
        Assert.True(Assert.Single(host.Looks).Vignette > 0);
    }

    [Fact]
    public async Task Export_waits_for_a_fresh_preview_and_abandons_a_picker_from_a_previous_session()
    {
        var host = new FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Connecting);
        vm.SetSync(SyncStatus.Connected, "house");
        Assert.False(vm.IsLive);
        vm.SnapshotReceived();
        Assert.True(vm.IsLive);
        Assert.False(vm.CanUseFrame);
        vm.Frame = new DrawingImage();
        Assert.True(vm.CanUseFrame);
        vm.PickExportPath = () =>
        {
            vm.SetSync(SyncStatus.Disconnected);
            Assert.False(vm.CanUseFrame);
            Assert.Null(vm.Frame);
            vm.SetSync(SyncStatus.Connected, "house");
            vm.SnapshotReceived();
            vm.Frame = new DrawingImage();
            return Task.FromResult<string?>("old.png");
        };
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.DoesNotContain("Saved", vm.StatusMessage ?? "");
        Assert.False(vm.CanNavigate);
    }

    [Fact]
    public void Drawers_are_exclusive_and_only_demo_allows_navigation()
    {
        var (vm, _) = Create();
        vm.IsAdvancedOpen = true;
        vm.IsMaterialsOpen = true;
        Assert.False(vm.IsAdvancedOpen);
        vm.IsAdvancedOpen = true;
        Assert.False(vm.IsMaterialsOpen);
        Assert.True(vm.CanNavigate);
        Assert.Null(vm.CameraNote);
        vm.CameraLocked = true;
        Assert.False(vm.CanNavigate);
        Assert.Equal("Locked", vm.CameraNote);
    }

    [Fact]
    public void Resync_disables_model_actions_until_the_new_snapshot_and_preview()
    {
        var vm = new MainViewModel(new FakeHost(), SyncStatus.Connected);
        vm.SnapshotReceived();
        vm.Frame = new DrawingImage();
        vm.IsMaterialsOpen = true;
        vm.WaitForSnapshot("Updating");
        Assert.False(vm.IsMaterialsOpen);
        Assert.False(vm.IsLive);
        Assert.False(vm.CanUseFrame);
        vm.SnapshotReceived();
        Assert.False(vm.CanUseFrame);
        vm.Frame = new DrawingImage();
        Assert.True(vm.CanUseFrame);
    }

    [Fact]
    public void Advanced_settings_restart_rendering()
    {
        var (vm, host) = Create();
        host.Reset();
        vm.MaxSamples = 1024;
        vm.ResolutionScale = 0.5;
        Assert.Equal(2, host.Options.Count);
        Assert.Equal(new RenderParams(ViewMode.Photo, 1024, 0.5), host.Options[^1]);
    }

    [Fact]
    public void Camera_lock_blocks_navigation()
    {
        var (vm, host) = Create();
        vm.Navigate(NavigateKind.Orbit, 5, 0, 500);
        vm.CameraLocked = true;
        vm.Navigate(NavigateKind.Orbit, 5, 0, 500);
        Assert.Single(host.Navigations);
    }

    [Fact]
    public void Every_preset_builds_a_valid_environment_across_the_day()
    {
        foreach (var preset in Presets.All)
        for (double h = Presets.MinHour; h <= Presets.MaxHour; h += 0.5)
        {
            var env = preset.Environment(h);
            Assert.Equal(preset.Kind, env.Kind);
            Assert.InRange(env.SunDirection.Length, 0.999, 1.001);
            Assert.True(env.Strength > 0);
        }
        Assert.Equal(5, Presets.All.Count);
        Assert.Equal(["Morning sun", "Overcast soft", "Golden hour", "Gallery white", "Dusk interior"], Presets.All.Select(p => p.Name));
    }

    [Fact]
    public void No_core_view_model_is_inert()
    {
        var vm = new MainViewModel(null, SyncStatus.Disconnected, "no core");
        vm.Initialize();
        vm.SelectedMode = ViewMode.Line;
        vm.Navigate(NavigateKind.Zoom, 0, 1, 100);
        Assert.False(vm.HasCore);
        Assert.Equal("Disconnected", vm.SyncText);
    }
}
