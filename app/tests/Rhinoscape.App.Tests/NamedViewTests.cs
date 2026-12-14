using Avalonia.Media;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.Sync;
using Rhinoscape.App.ViewModels;
using Rhinoscape.Protocol;

namespace Rhinoscape.App.Tests;

/// <summary>Design doc F10 on the app side: capture/apply of settings and the session-bound link.</summary>
public class NamedViewTests
{
    private sealed class CountingHost : IRenderHost
    {
        public int Pushes;
        public event Action<IImage, rs_frame_info>? FrameUpdated { add { } remove { } }
        public SessionInfo? SessionInfo => new(RsBackendKind.Reference, RsDeviceKind.Cpu, "Test CPU", RsDenoiserDevice.Off);
        public void SetEnvironment(EnvironmentData environment, bool followRhinoSun = false) => Pushes++;
        public void SetLook(LookData look) => Pushes++;
        public void SetRenderOptions(RenderParams options) => Pushes++;
        public void SetViewportSize(double width, double height) { }
        public CameraData? Camera { get; private set; } = new OrbitCamera().ToCameraData();
        public void SetLocalCamera(CameraData camera) => Camera = camera;
        public void Navigate(NavigateKind kind, double dx, double dy, double viewHeight) { }
        public void SetCameraLocked(bool locked) { }
        public Task<string> ExportAsync(string path, ExportSize size, bool exr, IProgress<string>? progress = null,
                                        CancellationToken cancellationToken = default) => Task.FromResult(path);
    }

    private static MainViewModel Vm(SyncStatus status = SyncStatus.Connected)
    {
        var vm = new MainViewModel(new CountingHost(), status);
        vm.Initialize();
        return vm;
    }

    private static ViewSettings Saved() => new()
    {
        Mode = "Muted", PresetId = "golden-hour", Lighting = "rhino", RotationDeg = 0, TimeOfDay = 18.25, ExposureEv = -0.7,
        Shadows = false, TransparentBackground = true, MaxSamples = 1024, ResolutionScale = 0.5,
    };

    private static NamedViewList List(string? active, params (string Name, bool Saved)[] views)
    {
        var l = new NamedViewList { ActiveView = active };
        foreach (var (n, s) in views) l.Views.Add(new NamedViewEntry { Name = n, HasSettings = s });
        return l;
    }

    [Fact]
    public void Capture_and_apply_round_trip_every_setting()
    {
        var vm = Vm();
        var skipped = vm.ApplyViewSettings(Saved());
        Assert.Empty(skipped);
        Assert.Equal(ViewMode.Muted, vm.SelectedMode);
        Assert.Equal(LightingSource.Rhino, vm.Lighting);
        Assert.Equal(Presets.GoldenHour, vm.SelectedPreset);
        Assert.Equal(18.25, vm.TimeOfDay); // set after the preset, which resets time and exposure
        Assert.Equal(-0.7, vm.ExposureEv, 6);
        Assert.False(vm.Shadows);
        Assert.Equal(BackgroundKind.Transparent, vm.Background);
        Assert.Equal(1024m, vm.MaxSamples);
        Assert.Equal(0.5, vm.ResolutionScale);
        Assert.Equal(Saved(), vm.CaptureViewSettings());
    }

    [Fact]
    public void Retired_clay_mode_becomes_photo_with_a_clay_surface()
    {
        var vm = Vm();
        var legacy = Saved();
        legacy.Mode = "Clay";
        Assert.Empty(vm.ApplyViewSettings(legacy));
        Assert.Equal(ViewMode.Photo, vm.SelectedMode);
        Assert.Equal(SurfaceKind.Clay, vm.Surface);
        Assert.Equal(Presets.GoldenHour, vm.SelectedPreset);
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--mode", "clay"]));
    }

    [Theory]
    [InlineData("Paper")]
    public void Retired_mode_is_skipped_without_losing_other_named_view_settings(string retired)
    {
        var vm = Vm();
        var legacy = Saved();
        legacy.Mode = retired;
        Assert.Single(vm.ApplyViewSettings(legacy));
        Assert.Equal(ViewMode.Photo, vm.SelectedMode);
        Assert.Equal(Presets.GoldenHour, vm.SelectedPreset);
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--mode", retired]));
    }

    [Fact]
    public void Unavailable_ids_are_skipped_and_values_clamped()
    {
        var vm = Vm(SyncStatus.Demo); // no Rhino sun, no panoramas on the reference backend
        var s = Saved();
        s.Mode = "Hologram"; s.PresetId = "nope"; s.Lighting = "sunset";
        s.TimeOfDay = 99; s.ExposureEv = 12; s.RotationDeg = -90; s.ResolutionScale = 9; s.MaxSamples = 10_000_000;
        var skipped = vm.ApplyViewSettings(s);
        Assert.Equal(3, skipped.Count);
        Assert.Equal(ViewMode.Photo, vm.SelectedMode);
        Assert.Equal(LightingSource.Local, vm.Lighting);
        Assert.Equal(vm.MaxHour, vm.TimeOfDay);
        Assert.Equal(3, vm.ExposureEv);
        Assert.Equal(270, vm.Rotation);
        Assert.Equal(2, vm.ResolutionScale);
        Assert.Equal(65536m, vm.MaxSamples);
        Assert.Contains("except", MainViewModel.DescribeApplied("A", skipped));
    }

    private sealed class Wire
    {
        public readonly List<(Guid, Message)> Sent = new();
        public bool Up = true;
        public bool Send(Guid s, Message m) { if (!Up) return false; Sent.Add((s, m)); return true; }
    }

    [Fact]
    public void Commands_follow_the_session_and_selection()
    {
        var vm = Vm();
        var wire = new Wire();
        var link = new NamedViewLink(vm, wire.Send);
        Assert.False(vm.SaveNamedViewCommand.CanExecute(null));
        var s1 = Guid.NewGuid();
        link.OnMessage(s1, List("B", ("A", true), ("B", false)));
        Assert.Equal("B", vm.SelectedNamedView!.Name); // follows Rhino's current view
        Assert.True(vm.SaveNamedViewCommand.CanExecute(null));
        Assert.False(vm.RecallNamedViewCommand.CanExecute(null)); // B has nothing saved

        vm.SaveNamedViewCommand.Execute(null);
        var (session, msg) = Assert.Single(wire.Sent);
        Assert.Equal(s1, session);
        var save = Assert.IsType<ViewSettingsSave>(msg);
        Assert.Equal("B", save.ViewName);
        Assert.Equal(vm.CaptureViewSettings(), save.Settings);

        link.OnMessage(s1, new ViewSettingsResult { RequestId = save.RequestId, Status = ViewSettingsStatus.Saved, ViewName = "B" });
        Assert.Contains("Saved settings to 'B'", vm.StatusMessage);
        Assert.Equal(0, link.PendingRequests);

        // The user picked A in the app; a later list keeps that choice while Rhino stays on B.
        vm.SelectedNamedView = vm.NamedViewItems[0];
        link.OnMessage(s1, List("B", ("A", true), ("B", true)));
        Assert.Equal("A", vm.SelectedNamedView!.Name);

        link.OnDisconnected();
        Assert.Empty(vm.NamedViewItems);
        Assert.False(vm.SaveNamedViewCommand.CanExecute(null));
    }

    [Fact]
    public void Replies_are_accepted_only_for_this_sessions_own_requests()
    {
        var vm = Vm();
        var wire = new Wire();
        var link = new NamedViewLink(vm, wire.Send);
        var s1 = Guid.NewGuid();
        link.OnMessage(s1, List(null, ("A", true)));
        Assert.True(link.Recall("A"));
        var req = Assert.IsType<ViewSettingsRequest>(wire.Sent.Single().Item2);

        // An apply answering an unknown request id is ignored.
        link.OnMessage(s1, new ViewSettingsApply { RequestId = req.RequestId + 100, Reason = ViewSettingsReason.Requested, ViewName = "A", Settings = Saved() });
        Assert.Equal(ViewMode.Photo, vm.SelectedMode);

        // New session before the answer: the old request is dropped, its late answer ignored.
        var s2 = Guid.NewGuid();
        link.OnSession(s2);
        Assert.Equal(0, link.PendingRequests);
        link.OnMessage(s2, new ViewSettingsApply { RequestId = req.RequestId, Reason = ViewSettingsReason.Requested, ViewName = "A", Settings = Saved() });
        Assert.Equal(ViewMode.Photo, vm.SelectedMode);

        // A proper answer applies, and applying sends nothing back (no echo).
        wire.Sent.Clear();
        Assert.True(link.Recall("A"));
        var req2 = Assert.IsType<ViewSettingsRequest>(wire.Sent.Single().Item2);
        Assert.Equal(s2, wire.Sent.Single().Item1);
        wire.Sent.Clear();
        link.OnMessage(s2, new ViewSettingsApply { RequestId = req2.RequestId, Reason = ViewSettingsReason.Requested, ViewName = "A", Settings = Saved() });
        Assert.Equal(ViewMode.Muted, vm.SelectedMode);
        Assert.Empty(wire.Sent);

        // When the pipe refuses, nothing stays pending.
        wire.Up = false;
        Assert.False(link.Save("A", Saved()));
        Assert.Equal(0, link.PendingRequests);
    }

    [Fact]
    public void Unsolicited_applies_respect_the_toggle_and_reconnects()
    {
        var vm = Vm();
        var link = new NamedViewLink(vm, new Wire().Send);
        var s1 = Guid.NewGuid();
        link.OnMessage(s1, List(null, ("A", true), ("B", true)));

        link.OnMessage(s1, new ViewSettingsApply { Reason = ViewSettingsReason.ViewRestored, ViewName = "B", Settings = Saved() });
        Assert.Equal(ViewMode.Muted, vm.SelectedMode);
        Assert.Equal("B", vm.SelectedNamedView!.Name);

        vm.RecallOnViewRestore = false;
        var other = Saved(); other.Mode = "Line";
        link.OnMessage(s1, new ViewSettingsApply { Reason = ViewSettingsReason.ViewRestored, ViewName = "A", Settings = other });
        Assert.Equal(ViewMode.Muted, vm.SelectedMode);
        vm.RecallOnViewRestore = true;

        // After a reconnect the user's current settings win over SessionStart.
        vm.ExposureEv = -1.25;
        link.OnMessage(Guid.NewGuid(), new ViewSettingsApply { Reason = ViewSettingsReason.SessionStart, ViewName = "A", Settings = other });
        Assert.Equal(ViewMode.Muted, vm.SelectedMode);
        Assert.Equal(-1.25, vm.ExposureEv);
    }

    [Fact]
    public void Session_start_applies_on_the_first_session()
    {
        var vm = Vm();
        var link = new NamedViewLink(vm, new Wire().Send);
        link.OnMessage(Guid.NewGuid(), new ViewSettingsApply { Reason = ViewSettingsReason.SessionStart, ViewName = "A", Settings = Saved() });
        Assert.Equal(ViewMode.Muted, vm.SelectedMode);
    }
}
