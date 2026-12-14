using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.VisualTree;
using Rhinoscape.App.Library;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Rhinoscape.App.Look;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.ViewModels;
using Rhinoscape.App.Views;

namespace Rhinoscape.App.Tests;

// Avalonia owns a process-wide UI dispatcher. Keep it isolated from view-model tests.
[CollectionDefinition("Avalonia workspace", DisableParallelization = true)]
public class WorkspaceCollection;

[Collection("Avalonia workspace")]
public class WorkspaceTests
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
        {
            UseHeadlessDrawing = false
        }).WithInterFont();

    [Fact]
    public void Missing_or_invalid_preferences_choose_light_and_unwritable_preferences_do_not_throw()
    {
        var folder = Directory.CreateTempSubdirectory("rs-theme-");
        try
        {
            var file = Path.Combine(folder.FullName, "theme.txt");
            var theme = new ThemePreference(file);
            Assert.Equal(ThemeVariant.Light, theme.Read());
            File.WriteAllText(file, "unknown");
            Assert.Equal(ThemeVariant.Light, theme.Read());
            Assert.False(new ThemePreference(folder.FullName).Save(ThemeVariant.Dark));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Workspace_controls_fit_and_leave_the_render_target_stable()
    {
        var session = HeadlessUnitTestSession.StartNew(typeof(WorkspaceTests));
        try
        {
            await session.Dispatch(CheckWorkspace, TestContext.Current.CancellationToken);
            if (CoreLibrary.TryLoad())
            {
                await session.Dispatch<bool>(CheckNavigation, TestContext.Current.CancellationToken);
                await session.Dispatch<bool>(CheckFill, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            // Dispatch can resume inline on the UI thread. Dispose joins that thread.
            await Task.Run(session.Dispose, CancellationToken.None);
        }
    }

    // A pane narrower than Rhino's viewport still fills with the render. The part
    // inside the frame must be the picture Rhino frames, which is what export saves.
    private static async Task<bool> CheckFill()
    {
        using var host = RenderController.CreateConnected(CoreSession.Create(new(RsBackendKind.Reference, RsDeviceKind.Cpu)));
        host.SetRenderOptions(new RenderParams(ViewMode.Line, 4, 1));
        var view = new Rhinoscape.Protocol.CameraMessage
        {
            Eye = new(14, -16, 9), Target = new(0, 2, 2), Up = new(0, 0, 1),
            FovYDeg = 32, LensShiftX = .08, LensShiftY = .15, FrustumAspect = 2,
        };
        var remote = host.Remote!;
        remote.Clear();
        remote.SetCamera(view);
        remote.Commit(1);
        DemoScene.Build(host.Sink, new OrbitCamera().ToCameraData(), Presets.Default.Environment(12));
        remote.SetCamera(view);
        remote.Commit(2);
        rs_frame_info shown = default;
        host.FrameUpdated += (_, info) => shown = info;
        host.SetViewportSize(360, 300);
        var until = Environment.TickCount64 + 8000;
        while (shown.samples < 4 && Environment.TickCount64 < until) await Task.Delay(15);
        Assert.Equal((360u, 300u, 4u), (shown.width, shown.height, shown.samples));
        Assert.Equal(2, host.FrameAspect);
        Assert.Equal(2 / 1.2, ((CoreSceneSink)host.Sink).Overscan, 12);
        // A look change re-applies to the finished picture and still reaches the view.
        int published = 0;
        host.FrameUpdated += (_, _) => published++;
        host.SetLook(Presets.ComposeLook(Presets.Default, ViewMode.Line, 0) with { LineWeight = 2 });
        until = Environment.TickCount64 + 8000;
        while (published == 0 && Environment.TickCount64 < until) await Task.Delay(15);
        Assert.True(published > 0);
        Assert.Equal(2, host.FrameAspect);

        var folder = Directory.CreateTempSubdirectory("rs-fill-");
        try
        {
            static byte[] Pixels(string path)
            {
                using var image = new Avalonia.Media.Imaging.Bitmap(path);
                Assert.Equal(new PixelSize(360, 180), image.PixelSize);
                var pixels = new byte[360 * 180 * 4];
                unsafe
                {
                    fixed (byte* p = pixels) image.CopyPixels(new PixelRect(image.PixelSize), (nint)p, pixels.Length, 360 * 4);
                }
                return pixels;
            }
            string preview = Path.Combine(folder.FullName, "preview.png"), exact = Path.Combine(folder.FullName, "exact.png");
            await host.ExportPngAsync(preview, ExportSize.Standard[0]);
            // Rhino reshapes its viewport. The picture on screen was rendered for the
            // old shape, so saving it before the next render must not re-crop it.
            view.FrustumAspect = 1.5;
            remote.SetCamera(view);
            remote.Commit(3);
            string stale = Path.Combine(folder.FullName, "stale.png");
            await host.ExportPngAsync(stale, ExportSize.Standard[0]);
            Assert.Equal(Pixels(preview), Pixels(stale));
            view.FrustumAspect = 2;
            remote.SetCamera(view);
            remote.Commit(4);
            await host.ExportPngAsync(exact, new ExportSize("exact", 360, 16));
            Assert.Equal(1, ((CoreSceneSink)host.Sink).Overscan);
            byte[] a = Pixels(preview), b = Pixels(exact);
            Assert.Contains(a, value => value < 128);
            double Difference(int offset)
            {
                long sum = 0;
                for (int i = 0; i + offset < a.Length; ++i) sum += Math.Abs(a[i] - b[i + offset]);
                return (double)sum / (a.Length - offset);
            }
            // Six rows out of place is already several times worse than the same frame.
            Assert.True(Difference(0) * 2 < Difference(6 * 360 * 4), $"{Difference(0)} vs {Difference(6 * 360 * 4)}");
        }
        finally { folder.Delete(true); }
        return true;
    }

    private static async Task<bool> CheckNavigation()
    {
        var preset = Presets.Default;
        using var host = RenderController.CreateDemo(CoreSession.Create(new(RsBackendKind.Reference, RsDeviceKind.Cpu)),
            preset.Environment(12), Presets.ComposeLook(preset, ViewMode.Photo, 0));
        var vm = new MainViewModel(host, SyncStatus.Demo) { MaxSamples = 1, ResolutionScale = .5 };
        vm.Initialize();
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 600 };
        async Task Until(Func<bool> condition)
        {
            var until = Environment.TickCount64 + 8000;
            while (!condition() && Environment.TickCount64 < until) await Task.Delay(15);
            Assert.True(condition(), vm.SampleText);
        }
        void ClickAt(Point p)
        {
            window.MouseMove(p);
            window.MouseDown(p, MouseButton.Left);
            window.MouseUp(p, MouseButton.Left);
            window.UpdateLayout();
        }
        try
        {
            window.Show();
            await Until(() => vm.CanUseFrame);
            window.UpdateLayout();
            var cube = window.FindControl<ViewCube>("Cube")!;
            Assert.True(cube.IsEffectivelyVisible);
            Assert.NotNull(cube.Camera);
            Assert.Equal(72, cube.Bounds.Width);
            var normal = cube.Hit(new Point(36, 36))!.Value;
            ClickAt(cube.TranslatePoint(new Point(36, 36), window)!.Value);
            Assert.Equal(Projection.Parallel, host.Camera!.Projection);
            Assert.True((ViewCamera.Forward(host.Camera) + normal.Normalized()).Length < 1e-8);
            await Until(() => vm.SampleCount == "Shaded");
            Assert.Equal(960, vm.Frame!.Size.Width);
            // A new pose must supersede the in-flight preview and keep it out of exports.
            vm.Orient(new(1, -1, 1));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.ExportPngAsync("unavailable.png", ExportSize.Standard[0]));
            await Until(() => vm.SampleCount == "1 spp");
            Assert.Equal(480, vm.Frame!.Size.Width);
            vm.Orient(Vec3.UnitZ);
            await Until(() => vm.SampleCount == "Shaded");
            var view = window.FindControl<Border>("Viewport")!;
            var centre = view.TranslatePoint(new Point(480, 288.5), window)!.Value;
            var before = host.Camera!;
            // Aim at the top of the tall blue building in the demo.
            var objectPoint = new Vec3(.5, 4.5, 4.5);
            var offset = (objectPoint - before.Target) * (577 / before.OrthoHeight);
            var hit = new Point(centre.X + offset.X, centre.Y - offset.Y);
            ClickAt(hit);
            ClickAt(hit);
            Assert.True((objectPoint - host.Camera!.Target).Length < 1e-7);
            Assert.True(host.Camera.OrthoHeight < before.OrthoHeight);
            window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.F, RawInputModifiers.None);
            Assert.InRange(host.Camera.OrthoHeight, 14, 20);
            window.Width = 720;
            window.Height = 420;
            vm.IsAdvancedOpen = true;
            window.UpdateLayout();
            Assert.True(window.FindControl<Button>("FitButton")!.IsEffectivelyVisible);
            // A wheel over the open panel scrolls the panel, never the camera. The
            // panel is only as tall as its content, and the render below it still zooms.
            var old = host.Camera;
            var panel = window.FindControl<Border>("Inspector")!;
            var onPanel = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height / 2), window)!.Value;
            window.MouseWheel(onPanel, new Vector(0, 1));
            Assert.Equal(old, host.Camera);
            var below = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height + 30), window)!.Value;
            Assert.True(below.Y < window.Height - 10);
            window.MouseWheel(below, new Vector(0, 1));
            Assert.NotEqual(old, host.Camera);
            host.SetLocalCamera(old!);
            var projection = window.FindControl<Button>("ProjectionButton")!;
            ClickAt(projection.TranslatePoint(new Point(12, 12), window)!.Value);
            Assert.True(projection.Flyout!.IsOpen);
            var choices = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(projection.Flyout).Content);
            var twoPoint = choices.Children.OfType<Button>().Single(b => Equals(b.Tag, "TwoPoint"));
            Assert.True(twoPoint.Focus(NavigationMethod.Tab));
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal(Projection.TwoPoint, host.Camera.Projection);
            Assert.Equal("Two-point", vm.ProjectionLabel);
        }
        finally { window.Close(); }
        return true;
    }

    private static void CheckWorkspace()
    {
        var folder = Directory.CreateTempSubdirectory("rs-workspace-");
        var preference = new ThemePreference(Path.Combine(folder.FullName, "theme.txt"));
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        var host = new MainViewModelTests.FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Connected);
        vm.SetSync(SyncStatus.Connected, new string('a', 240) + ".3dm");
        vm.SnapshotReceived();
        vm.Frame = new DrawingImage();
        vm.SampleCount = "256 spp";
        vm.SampleText = "256 / 256 spp · denoised · 1920×1080";
        var window = new MainWindow(preference) { DataContext = vm, Width = 720, Height = 420 };
        try
        {
            window.Show();
            void Layout()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            void Click(Control target)
            {
                Layout();
                Assert.True(target.IsEffectivelyVisible);
                var centre = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
                Assert.True(new Rect(window.ClientSize).Contains(centre));
                window.MouseMove(centre);
                window.MouseDown(centre, MouseButton.Left);
                window.MouseUp(centre, MouseButton.Left);
                Layout();
            }
            var theme = window.FindControl<Button>("ThemeSwitch")!;
            var look = window.FindControl<ScrollViewer>("LookPanel")!;
            var view = window.FindControl<Border>("Viewport")!;
            var bar = window.FindControl<Border>("Toolbar")!;
            var focus = window.FindControl<Button>("FocusButton")!;
            var status = window.FindControl<Button>("StatusButton")!;
            void KeyStroke(PhysicalKey key)
            {
                window.KeyPressQwerty(key, RawInputModifiers.None);
                window.KeyReleaseQwerty(key, RawInputModifiers.None);
                Layout();
            }
            Layout();
            Assert.Equal(new Size(720, 397), view.Bounds.Size);
            Assert.Equal((720d, 397d), host.ViewportSizes.Last());
            host.ViewportSizes.Clear();
            var inspector = window.FindControl<Border>("Inspector")!;
            var original = vm.CurrentRenderOptions;
            Click(theme);
            Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);
            Assert.Equal(ThemeVariant.Dark, preference.Read());
            Assert.Equal(original, vm.CurrentRenderOptions);
            Assert.Equal(0, vm.ExposureEv);
            Click(theme);
            Assert.Equal(ThemeVariant.Light, preference.Read());

            vm.StatusMessage = "Saved " + new string('x', 180) + ".png";
            Click(status);
            Assert.True(status.Flyout!.IsOpen);
            status.Flyout.Hide();
            Assert.Equal(new Size(720, 397), view.Bounds.Size);
            vm.StatusMessage = null;
            Click(window.FindControl<Button>("AdvancedButton")!);
            // Panels float over the picture. Opening one never changes its size.
            Assert.True(inspector.IsVisible);
            Assert.Equal(720, view.Bounds.Width);
            KeyStroke(PhysicalKey.Escape);
            Assert.False(inspector.IsVisible);
            var toggle = window.FindControl<Button>("PanelToggle")!;
            Click(toggle);
            Assert.True(look.IsEffectivelyVisible);
            Assert.Equal(720, view.Bounds.Width);
            Click(focus);
            Assert.False(bar.IsVisible);
            Assert.False(look.IsEffectivelyVisible);
            Assert.Equal(window.ClientSize, view.Bounds.Size);
            KeyStroke(PhysicalKey.Escape);
            Assert.True(look.IsEffectivelyVisible);
            KeyStroke(PhysicalKey.F11);
            Assert.False(bar.IsVisible);
            KeyStroke(PhysicalKey.F11);
            Assert.True(bar.IsVisible);
            Assert.True(look.IsEffectivelyVisible);
            Assert.Empty(host.ViewportSizes);

            window.SetRenderScaling(2);
            Layout();
            Assert.Equal(2, window.RenderScaling);
            var follow = window.FindControl<Button>("FollowRhinoButton")!;
            Assert.Equal("Follow Rhino camera", AutomationProperties.GetName(follow));
            var modes = window.FindControl<ListBox>("ModeStrip")!;
            ((Control)modes.ContainerFromIndex(0)!).Focus();
            KeyStroke(PhysicalKey.ArrowRight);
            Assert.Equal(ViewMode.Line, vm.SelectedMode);
            var more = window.FindControl<Button>("MoreModes")!;
            KeyStroke(PhysicalKey.Tab);
            Assert.True(more.IsFocused);
            // More lists every mode with a description. Choosing one closes the menu and
            // names the mode on the button, while the strip shows no selection.
            KeyStroke(PhysicalKey.Enter);
            Assert.True(more.Flyout!.IsOpen);
            var menu = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(more.Flyout).Content);
            var choices = menu.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(ViewModes.All.Count, choices.Count);
            Assert.Contains(choices, b => b.Classes.Contains("current") && Equals(b.Tag, ViewMode.Line));
            var sketch = choices.Single(b => Equals(b.Tag, ViewMode.Sketch));
            Assert.True(sketch.Focus(NavigationMethod.Tab));
            KeyStroke(PhysicalKey.Enter);
            Assert.Equal(ViewMode.Sketch, vm.SelectedMode);
            Assert.False(more.Flyout.IsOpen);
            Assert.Equal("Sketch", vm.MoreLabel);
            Assert.Contains("current", more.Classes);
            Assert.Equal(-1, modes.SelectedIndex);
            Click((Control)modes.ContainerFromIndex(1)!);
            Assert.Equal(ViewMode.Line, vm.SelectedMode);
            Assert.Equal("More", vm.MoreLabel);
            more.Focus();
            KeyStroke(PhysicalKey.Tab);
            Assert.True(status.IsFocused);
            follow.Focus();
            KeyStroke(PhysicalKey.Space);
            Assert.True(vm.CanNavigate);
            Assert.True(view.IsFocused);
            KeyStroke(PhysicalKey.Space);
            Assert.True(vm.WalkMode);
            var originalEye = host.Camera!.Eye;
            KeyStroke(PhysicalKey.W);
            Assert.NotEqual(originalEye, host.Camera.Eye);
            follow.Focus();
            KeyStroke(PhysicalKey.Space);
            Assert.False(vm.CanNavigate);
            Assert.False(vm.WalkMode);
            view.Focus();
            KeyStroke(PhysicalKey.Space);
            Assert.True(vm.CanNavigate);
            Assert.True(vm.WalkMode);
            follow.Focus();
            KeyStroke(PhysicalKey.Space);
            KeyStroke(PhysicalKey.Tab);
            var camera = window.FindControl<Button>("CameraLock")!;
            Assert.True(camera.IsFocused);
            camera.Focus();
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Assert.True(vm.CameraLocked);
            var export = window.FindControl<Button>("ExportButton")!;
            KeyStroke(PhysicalKey.Tab);
            Assert.True(theme.IsFocused);
            KeyStroke(PhysicalKey.Tab);
            Assert.True(focus.IsFocused);
            KeyStroke(PhysicalKey.Tab);
            Assert.True(export.IsFocused);
            KeyStroke(PhysicalKey.Enter);
            Assert.True(export.Flyout!.IsOpen);
            vm.PickExportPath = () => Task.FromResult<string?>("keyboard.png");
            var content = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(export.Flyout).Content);
            var save = content.Children.OfType<Button>().Single(b => b.Command == vm.ExportCommand);
            Assert.True(save.Focus(NavigationMethod.Tab));
            KeyStroke(PhysicalKey.Enter);
            Assert.Equal("Saved keyboard.png", vm.StatusMessage);
            export.Flyout.Hide();
            Layout();

            vm.MaterialLibrary = new MaterialLibraryViewModel(LoadedLibrary.Load());
            var path = "Architecture::Ground floor::" + new string('w', 80) + "::Glass";
            vm.MaterialLibrary.SetLayers([new LayerTarget(1, path)]);
            vm.MaterialLibrary.SelectedLayer = vm.MaterialLibrary.Layers[0];
            vm.IsMaterialsOpen = true;
            Layout();
            var fullPath = window.GetVisualDescendants().OfType<MaterialLibraryView>().Single()
                .FindControl<TextBlock>("SelectedLayerPath")!;
            Assert.Equal(path, fullPath.Text);
            Assert.True(fullPath.Bounds.Height > 30);
            vm.IsLookOpen = true;
            window.SetRenderScaling(1);
            Layout();
            Click((Control)modes.ContainerFromIndex(1)!);
            Assert.Equal(ViewMode.Line, vm.SelectedMode);
            var exposure = window.FindControl<Slider>("ExposureSlider")!;
            // A thin rail still has a full-height pointer target over the label.
            var start = exposure.TranslatePoint(new Point(exposure.Bounds.Width / 2, 7), window)!.Value;
            var end = start + new Vector(36, 0);
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            Layout();
            Assert.True(vm.ExposureEv > 0);
            vm.ExposureEv = 0;
            exposure.Focus();
            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Assert.True(vm.ExposureEv > 0);

            window.Width = 1200;
            Layout();
            Assert.Equal((1200d, 397d), host.ViewportSizes.Last());
            host.ViewportSizes.Clear();
            Click(window.FindControl<Button>("MaterialsButton")!);
            Assert.False(look.IsVisible);
            Assert.True(inspector.IsVisible);
            Click(window.FindControl<Button>("AdvancedButton")!);
            Assert.True(vm.IsAdvancedOpen);
            Assert.False(vm.IsMaterialsOpen);
            Assert.Equal(1200, view.Bounds.Width);
            Click(toggle);
            Assert.True(vm.IsLookOpen);
            Assert.False(vm.IsAdvancedOpen);
            Click(toggle);
            Assert.Equal(1200, view.Bounds.Width);
            Assert.Empty(host.ViewportSizes);

            Click(focus);
            Click(view);
            Click(view);
            Assert.True(bar.IsVisible);

            vm.IsExporting = true;
            Layout();
            KeyStroke(PhysicalKey.F11);
            Assert.True(bar.IsVisible);
            Assert.False(focus.IsVisible);
            vm.IsExporting = false;
            Click(focus);
            vm.SetSync(SyncStatus.Disconnected);
            Layout();
            Assert.True(bar.IsVisible);
            Assert.False(focus.IsEnabled);
        }
        finally
        {
            window.Close();
            folder.Delete(true);
        }
    }
}
