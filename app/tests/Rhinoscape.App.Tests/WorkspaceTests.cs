using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Rhinoscape.App.Look;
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
    public async Task Theme_and_panel_controls_work_at_minimum_size_without_changing_render_settings()
    {
        var session = HeadlessUnitTestSession.StartNew(typeof(WorkspaceTests));
        try { await session.Dispatch(CheckWorkspace, TestContext.Current.CancellationToken); }
        finally
        {
            // Dispatch can resume inline on the UI thread. Dispose joins that thread.
            await Task.Run(session.Dispose, CancellationToken.None);
        }
    }

    private static void CheckWorkspace()
    {
        var folder = Directory.CreateTempSubdirectory("rs-workspace-");
        var preference = new ThemePreference(Path.Combine(folder.FullName, "theme.txt"));
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        var vm = new MainViewModel(new MainViewModelTests.FakeHost(), SyncStatus.Connected);
        vm.SetSync(SyncStatus.Connected, new string('a', 240) + ".3dm");
        vm.SnapshotReceived();
        vm.Frame = new DrawingImage();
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
            var look = window.FindControl<Border>("LookPanel")!;
            var inspector = window.FindControl<Border>("Inspector")!;
            var original = vm.CurrentRenderOptions;
            Click(theme);
            Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);
            Assert.Equal(ThemeVariant.Dark, preference.Read());
            Assert.Equal(original, vm.CurrentRenderOptions);
            Assert.Equal(0, vm.ExposureEv);
            Click(theme);
            Assert.Equal(ThemeVariant.Light, preference.Read());

            Click(window.FindControl<Button>("AdvancedButton")!);
            Assert.True(inspector.IsVisible);
            Assert.False(look.IsVisible);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Layout();
            Assert.False(inspector.IsVisible);
            Assert.True(look.IsVisible);
            var collapse = window.FindControl<Button>("PanelToggle")!;
            Click(collapse);
            Assert.False(look.IsVisible);
            Click(collapse);
            Assert.True(look.IsVisible);

            var camera = window.FindControl<Button>("CameraLock")!;
            camera.Focus();
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Assert.True(vm.CameraLocked);
            var export = window.FindControl<Button>("ExportButton")!;
            Click(export);
            Assert.True(export.Flyout!.IsOpen);
            export.Flyout.Hide();
            Layout();

            var modes = window.FindControl<ListBox>("ModeStrip")!;
            Click((Control)modes.ContainerFromIndex(2)!);
            Assert.Equal(ViewMode.Line, vm.SelectedMode);
            window.FindControl<Slider>("ExposureSlider")!.Focus();
            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Assert.True(vm.ExposureEv > 0);

            window.Width = 1200;
            Layout();
            Click(window.FindControl<Button>("MaterialsButton")!);
            Assert.True(look.IsVisible);
            Assert.True(inspector.IsVisible);
            Click(window.FindControl<Button>("AdvancedButton")!);
            Assert.True(vm.IsAdvancedOpen);
            Assert.False(vm.IsMaterialsOpen);
        }
        finally
        {
            window.Close();
            folder.Delete(true);
        }
    }
}
