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
                await session.Dispatch<bool>(CheckNavigation, TestContext.Current.CancellationToken);
        }
        finally
        {
            // Dispatch can resume inline on the UI thread. Dispose joins that thread.
            await Task.Run(session.Dispose, CancellationToken.None);
        }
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
            Assert.Equal(104, cube.Bounds.Width);
            var normal = cube.Hit(new Point(52, 52))!.Value;
            ClickAt(cube.TranslatePoint(new Point(52, 52), window)!.Value);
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
            var centre = view.TranslatePoint(new Point(480, 283), window)!.Value;
            var before = host.Camera!;
            // Aim at the top of the tall blue building in the demo.
            var objectPoint = new Vec3(.5, 4.5, 4.5);
            var offset = (objectPoint - before.Target) * (566 / before.OrthoHeight);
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
            var old = host.Camera;
            window.MouseWheel(new Point(40, 60), new Vector(0, 1));
            Assert.Equal(old, host.Camera);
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
            Assert.Equal(new Size(720, 386), view.Bounds.Size);
            Assert.Equal((720d, 386d), host.ViewportSizes.Last());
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
            Assert.Equal(new Size(720, 386), view.Bounds.Size);
            vm.StatusMessage = null;
            Click(window.FindControl<Button>("AdvancedButton")!);
            Assert.True(inspector.IsVisible);
            Assert.Equal(456, view.Bounds.Width);
            KeyStroke(PhysicalKey.Escape);
            Assert.False(inspector.IsVisible);
            var toggle = window.FindControl<Button>("PanelToggle")!;
            Click(toggle);
            Assert.True(look.IsEffectivelyVisible);
            Assert.Equal(524, view.Bounds.Width);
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
            window.FindControl<Slider>("ExposureSlider")!.Focus();
            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Assert.True(vm.ExposureEv > 0);

            window.Width = 1200;
            Layout();
            Assert.Equal((1200d, 386d), host.ViewportSizes.Last());
            host.ViewportSizes.Clear();
            Click(window.FindControl<Button>("MaterialsButton")!);
            Assert.False(look.IsVisible);
            Assert.True(inspector.IsVisible);
            Click(window.FindControl<Button>("AdvancedButton")!);
            Assert.True(vm.IsAdvancedOpen);
            Assert.False(vm.IsMaterialsOpen);
            Assert.Equal(936, view.Bounds.Width);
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
