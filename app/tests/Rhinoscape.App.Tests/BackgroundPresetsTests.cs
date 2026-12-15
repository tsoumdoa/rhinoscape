using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.ViewModels;
using Rhinoscape.Protocol;
using FakeHost = Rhinoscape.App.Tests.MainViewModelTests.FakeHost;

namespace Rhinoscape.App.Tests;

/// <summary>Background presets per mode, remembered per mode, and the AO overlay switch.</summary>
public class BackgroundPresetsTests
{
    private static (MainViewModel Vm, FakeHost Host) Create()
    {
        var host = new FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Demo);
        vm.Initialize();
        host.Reset();
        return (vm, host);
    }

    private static BackgroundOption Option(MainViewModel vm, string name) => vm.BackgroundOptions.Single(o => o.Name == name);

    // ---- the presets ----

    [Fact]
    public void Every_mode_offers_its_own_background_first_then_named_presets_and_the_custom_kinds()
    {
        foreach (var mode in ViewModes.All)
        {
            var presets = BackgroundPresets.For(mode);
            Assert.True(presets.Count is >= 3 and <= 6, $"{mode}: {presets.Count} presets");
            Assert.Equal(Background.Scene, presets[0].Background);
            Assert.All(presets.Skip(1), p => Assert.True(p.Background.IsBackdrop, $"{mode} {p.Name}"));
            Assert.Equal(presets.Count, presets.Select(p => p.Name).Distinct().Count());
            Assert.Equal(presets.Count, presets.Select(p => p.Background).Distinct().Count());
            Assert.All(presets, p => Assert.Matches("^[A-Z][a-z]*( [a-z]+)*$", p.Name)); // short, sentence case
        }
        Assert.Equal(["Drawing paper", "Cream", "Kraft", "Grey pastel", "Black"], BackgroundPresets.For(ViewMode.Sketch).Select(p => p.Name));
        Assert.Equal(["Classic blue", "Dark navy", "Black", "White sheet"], BackgroundPresets.For(ViewMode.Blueprint).Select(p => p.Name));
        Assert.Equal("Sky", BackgroundPresets.For(ViewMode.Photo)[0].Name);
        Assert.Equal(["Studio white", "Soft grey", "Black", "Pale studio", "Mist"], BackgroundPresets.For(ViewMode.Resin).Select(p => p.Name));
        // Only Resin draws its own background as a sheet behind the model.
        foreach (var mode in ViewModes.All)
            Assert.Equal(mode == ViewMode.Resin, BackgroundPresets.OwnBackdrop(mode) is not null);
        // X-ray glows: every ground it offers is dark.
        foreach (var p in BackgroundPresets.For(ViewMode.XRay).Skip(1))
            Assert.True(Luma(p.Background.Top) < 0.2 && Luma(p.Background.Bottom) < 0.2, p.Name);
        Assert.Equal("kraft", BackgroundPresets.Find(ViewMode.Sketch, "Kraft")!.Id);
        Assert.Same(BackgroundPresets.Find(ViewMode.Sketch, "grey-pastel"), BackgroundPresets.Find(ViewMode.Sketch, "GREY PASTEL"));
        Assert.Null(BackgroundPresets.Find(ViewMode.Photo, "kraft"));
    }

    private static double Luma(Srgb8 c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255;

    [Fact]
    public void The_menu_lists_the_presets_of_the_current_mode_then_custom_colour_gradient_and_transparent()
    {
        var (vm, _) = Create();
        vm.SelectedMode = ViewMode.Sketch;
        Assert.Equal(["Drawing paper", "Cream", "Kraft", "Grey pastel", "Black", "Custom colour", "Custom gradient", "Transparent"],
            vm.BackgroundOptions.Select(o => o.Name));
        Assert.Equal("Drawing paper", vm.SelectedBackgroundOption!.Name);
        Assert.All(vm.BackgroundOptions, o => Assert.False(string.IsNullOrWhiteSpace(o.ToolTip)));
        vm.SelectedMode = ViewMode.Photo;
        Assert.Equal("Sky", vm.SelectedBackgroundOption!.Name);
        Assert.False(vm.ShowCustomColour || vm.ShowCustomGradient || vm.ShowBackgroundHint);
    }

    [Fact]
    public void A_preset_sets_the_backdrop_once_without_restarting_and_shows_no_colour_fields()
    {
        var (vm, host) = Create();
        vm.SelectedMode = ViewMode.Sketch;
        vm.Background = BackgroundKind.Colour; // a transparent render is a new render: start from one
        host.Reset();
        vm.SelectedBackgroundOption = Option(vm, "Kraft");
        Assert.Empty(host.Options);
        Assert.Single(host.Looks);
        Assert.Equal(RsBackdrop.Solid, host.Looks[^1].Backdrop);
        Assert.Equal(Srgb8.Parse("#B89068").ToLinear(), host.Looks[^1].BackdropColor);
        Assert.Equal("Kraft", vm.SelectedBackgroundOption!.Name);
        Assert.False(vm.ShowCustomColour);
        Assert.Contains("sheet", vm.BackgroundHint);
        Assert.Equal(Background.Solid(Srgb8.Parse("#B89068")), vm.CurrentStyle.Background);
    }

    [Fact]
    public void Resin_starts_on_its_white_sheet_and_its_presets_change_only_the_look()
    {
        var (vm, host) = Create();
        vm.SelectedMode = ViewMode.Resin;
        Assert.Equal("Studio white", vm.SelectedBackgroundOption!.Name);
        Assert.True(host.Options[^1].Flags.HasFlag(RenderFlags.Transparent));
        Assert.Equal(RsBackdrop.Solid, host.Looks[^1].Backdrop);
        Assert.Equal(BackgroundPresets.ResinSheet.ToLinear(), host.Looks[^1].BackdropColor);
        host.Reset();
        // The render is already over a transparent film: a preset is a look change only.
        vm.SelectedBackgroundOption = Option(vm, "Black");
        Assert.Empty(host.Options);
        Assert.Equal(Srgb8.Parse("#0B0C0E").ToLinear(), host.Looks[^1].BackdropColor);
        vm.SelectedBackgroundOption = Option(vm, "Pale studio");
        Assert.Empty(host.Options);
        Assert.Equal(RsBackdrop.Gradient, host.Looks[^1].Backdrop);
        vm.SelectedBackgroundOption = Option(vm, "Studio white");
        Assert.Empty(host.Options);
        Assert.Equal(Background.Scene, vm.CurrentStyle.Background);
        Assert.Equal(BackgroundPresets.ResinSheet.ToLinear(), host.Looks[^1].BackdropColor);
    }

    [Fact]
    public void Custom_colour_starts_from_the_preset_and_shows_the_hex_field_until_a_preset_is_chosen()
    {
        var (vm, _) = Create();
        vm.SelectedMode = ViewMode.Blueprint;
        vm.SelectedBackgroundOption = Option(vm, "Dark navy");
        vm.SelectedBackgroundOption = Option(vm, "Custom colour");
        Assert.Equal("Custom colour", vm.SelectedBackgroundOption!.Name);
        Assert.True(vm.ShowCustomColour);
        Assert.Equal(Srgb8.Parse("#0F2240"), vm.SolidColor); // starts from the preset's colour
        vm.SolidColorText = "#204060";
        Assert.Equal("Custom colour", vm.SelectedBackgroundOption!.Name);
        vm.SelectedBackgroundOption = Option(vm, "Custom gradient");
        Assert.True(vm.ShowCustomGradient);
        Assert.Equal((Srgb8.Parse("#204060"), Srgb8.Parse("#204060")), (vm.GradientTop, vm.GradientBottom));
        vm.SelectedBackgroundOption = Option(vm, "White sheet");
        Assert.False(vm.ShowCustomColour || vm.ShowCustomGradient);
        vm.SelectedBackgroundOption = Option(vm, "Transparent");
        Assert.Equal(BackgroundKind.Transparent, vm.Background);
        Assert.Equal("Only the drawing, without a sheet.", vm.BackgroundHint);
    }

    [Fact]
    public void Each_mode_remembers_its_own_background()
    {
        var (vm, host) = Create();
        vm.SelectedMode = ViewMode.Sketch;
        vm.SelectedBackgroundOption = Option(vm, "Kraft");
        vm.SelectedMode = ViewMode.Photo;
        Assert.Equal(Background.Scene, vm.CurrentStyle.Background); // no kraft behind a photograph
        Assert.Equal("Sky", vm.SelectedBackgroundOption!.Name);
        vm.SelectedBackgroundOption = Option(vm, "Dark slate");
        vm.SelectedMode = ViewMode.Blueprint;
        Assert.Equal("Classic blue", vm.SelectedBackgroundOption!.Name);
        vm.SelectedBackgroundOption = Option(vm, "Custom colour");
        vm.SolidColorText = "#123456";
        host.Reset();
        vm.SelectedMode = ViewMode.Sketch;
        Assert.Equal("Kraft", vm.SelectedBackgroundOption!.Name);
        // The mode change pushes the render settings and the look once each, with Sketch's sheet.
        Assert.Single(host.Options);
        Assert.Single(host.Looks);
        Assert.Equal(Srgb8.Parse("#B89068").ToLinear(), host.Looks[^1].BackdropColor);
        Assert.True(host.Options[^1].Flags.HasFlag(RenderFlags.Transparent));
        vm.SelectedMode = ViewMode.Photo;
        Assert.Equal(Background.Gradient(Srgb8.Parse("#3C434B"), Srgb8.Parse("#1F2327")), vm.CurrentStyle.Background);
        vm.SelectedMode = ViewMode.Blueprint;
        Assert.Equal("Custom colour", vm.SelectedBackgroundOption!.Name);
        Assert.Equal(Background.Solid(Srgb8.Parse("#123456")), vm.CurrentStyle.Background);
        vm.SelectedMode = ViewMode.Toon; // never visited: its own background
        Assert.Equal("Pale sky", vm.SelectedBackgroundOption!.Name);
    }

    [Fact]
    public void A_named_view_sets_the_background_of_its_own_mode_only()
    {
        var (vm, _) = Create();
        vm.SelectedMode = ViewMode.Photo;
        vm.ApplyViewSettings(new ViewSettings { Mode = "Sketch", Style = "bg=1d1d1f", PresetId = vm.SelectedPreset.Id, Lighting = vm.Lighting.Id });
        Assert.Equal(ViewMode.Sketch, vm.SelectedMode);
        Assert.Equal("Black", vm.SelectedBackgroundOption!.Name);
        Assert.Equal("Sketch", vm.CaptureViewSettings().Mode);
        Assert.Contains("bg=1d1d1f", vm.CaptureViewSettings().Style);
        vm.SelectedMode = ViewMode.Photo;
        Assert.Equal(Background.Scene, vm.CurrentStyle.Background);
        // A saved colour that is no preset shows as a custom colour.
        vm.ApplyViewSettings(new ViewSettings { Mode = "Sketch", Style = "bg=aabbcc", PresetId = vm.SelectedPreset.Id, Lighting = vm.Lighting.Id });
        Assert.Equal("Custom colour", vm.SelectedBackgroundOption!.Name);
        Assert.True(vm.ShowCustomColour);
    }

    [Fact]
    public void Background_presets_on_the_command_line_follow_the_mode()
    {
        Assert.Equal(Background.Solid(Srgb8.Parse("#B89068")),
            AppOptions.Parse(["--background", "kraft", "--mode", "sketch"]).Style.Background);
        Assert.Equal(Background.Solid(Srgb8.Parse("#F6F7F4")),
            AppOptions.Parse(["--mode", "blueprint", "--background", "White-sheet"]).Style.Background);
        Assert.Equal(Background.Scene, AppOptions.Parse(["--mode", "photo", "--background", "sky"]).Style.Background);
        var e = Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--mode", "photo", "--background", "kraft"]));
        Assert.Contains("dark-slate", e.Message);
        Assert.Equal(Background.Solid(Srgb8.Parse("#D8C3A0")), AppOptions.Parse(["--mode", "sketch", "--background", "D8C3A0"]).Style.Background);
    }

    // ---- AO overlay ----

    [Fact]
    public void Ao_overlay_is_off_by_default_and_offered_in_photo_muted_and_toon()
    {
        Assert.False(RenderStyle.Default.AoOverlay);
        foreach (var mode in ViewModes.All)
        {
            var flags = RenderStyle.Default.ToRenderParams(mode, 64, 1, 0).Flags;
            Assert.False(flags.HasFlag(RenderFlags.AoOverlay));
            var on = new RenderStyle { AoOverlay = true, AoDistance = 2, AoStrength = 1.5 }.ToRenderParams(mode, 64, 1, 0);
            bool offered = mode is ViewMode.Photo or ViewMode.Muted or ViewMode.Toon;
            Assert.Equal(offered, mode.OffersAoOverlay());
            Assert.Equal(offered, on.Flags.HasFlag(RenderFlags.AoOverlay));
            Assert.Equal(offered || mode == ViewMode.Ao ? 2f : 1f, on.AoDistance);
            Assert.Equal(offered || mode == ViewMode.Ao ? 1.5f : 1f, on.AoStrength);
        }
        Assert.Equal((uint)256, (uint)RenderFlags.AoOverlay);
    }

    [Fact]
    public void The_switch_shows_where_offered_and_brings_the_distance_and_strength_controls()
    {
        var (vm, host) = Create();
        vm.SelectedMode = ViewMode.Photo;
        Assert.True(vm.ShowAoOverlaySwitch);
        Assert.False(vm.AoOverlay);
        Assert.False(vm.ShowAoControls);
        host.Reset();
        vm.AoOverlay = true;
        Assert.True(vm.ShowAoControls);
        Assert.Single(host.Options); // the backend must trace AO rays now, also in previews
        Assert.True(host.Options[^1].Flags.HasFlag(RenderFlags.AoOverlay));
        vm.AoDistanceSlider = 0.5; // as the slider does: moving it leaves the automatic distance
        Assert.Equal(0.5f, host.Options[^1].AoDistance);
        vm.SelectedMode = ViewMode.Line;
        Assert.False(vm.ShowAoOverlaySwitch || vm.ShowAoControls);
        Assert.False(host.Options[^1].Flags.HasFlag(RenderFlags.AoOverlay));
        vm.SelectedMode = ViewMode.Ao;
        Assert.True(vm.ShowAoControls);
        Assert.False(vm.ShowAoOverlaySwitch);
        vm.SelectedMode = ViewMode.Toon;
        Assert.True(vm.ShowAoOverlaySwitch && vm.ShowAoControls);
    }

    [Fact]
    public void Ao_overlay_round_trips_through_named_views_and_the_command_line()
    {
        var style = new RenderStyle { AoOverlay = true, AoDistance = 0.6 };
        Assert.Equal("ao=0.6&aoo=1", style.ToStyleString());
        Assert.Equal(style, RenderStyle.FromStyleString(style.ToStyleString()));
        Assert.False(RenderStyle.FromStyleString("bg=f3efe7").AoOverlay); // older views: off
        Assert.True(AppOptions.Parse(["--mode", "toon", "--ao-overlay"]).Style.AoOverlay);

        var (vm, _) = Create();
        vm.SelectedMode = ViewMode.Muted;
        vm.AoOverlay = true;
        vm.AoStrength = 2;
        var saved = vm.CaptureViewSettings();
        var (other, _) = Create();
        Assert.Empty(other.ApplyViewSettings(saved));
        Assert.True(other.AoOverlay);
        Assert.Equal(2, other.AoStrength);
        Assert.Equal(ViewMode.Muted, other.SelectedMode);
    }
}
