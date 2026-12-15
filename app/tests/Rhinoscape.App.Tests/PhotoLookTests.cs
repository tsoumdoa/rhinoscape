using Rhinoscape.App.Look;
using Rhinoscape.App.ViewModels;
using Rhinoscape.Protocol;
using FakeHost = Rhinoscape.App.Tests.MainViewModelTests.FakeHost;

namespace Rhinoscape.App.Tests;

/// <summary>Photo looks that depend on more than the preset: the lighting source and a clay surface.</summary>
public class PhotoLookTests
{
    [Fact]
    public void Lighting_that_is_not_a_preset_gets_a_neutral_look()
    {
        var host = new FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Connected);
        vm.Initialize();
        vm.SelectedPresetItem = vm.PresetItems.Single(p => p.Preset == Presets.DuskInterior);
        Assert.Equal(Presets.DuskInterior.Look.WhiteBalanceK, host.Looks[^1].WhiteBalanceK);

        // A Rhino sun is not the preset's sky: no preset exposure offset, no white balance shift.
        vm.Lighting = LightingSource.Rhino;
        Assert.Equal(0f, host.Looks[^1].ExposureEv);
        Assert.Equal(6500f, host.Looks[^1].WhiteBalanceK);
        Assert.Equal(Presets.Default.Look.Contrast, host.Looks[^1].Contrast);
        vm.ExposureEv = 0.5;
        Assert.Equal(0.5f, host.Looks[^1].ExposureEv);

        vm.ExposureEv = 0;
        vm.Lighting = LightingSource.Local;
        Assert.Equal(Presets.DuskInterior.Look, host.Looks[^1] with { LineWeight = Presets.DuskInterior.Look.LineWeight });
    }

    [Fact]
    public void The_neutral_look_is_not_offered_as_a_preset()
    {
        Assert.DoesNotContain(Presets.Neutral, Presets.All);
        Assert.Same(Presets.GoldenHour, Presets.LookPreset(LightingSource.Local, Presets.GoldenHour));
        Assert.Same(Presets.Neutral, Presets.LookPreset(LightingSource.Rhino, Presets.GoldenHour));
        Assert.Same(Presets.Neutral, Presets.LookPreset(LightingSource.Scene, Presets.GoldenHour));
    }

    [Fact]
    public void A_light_clay_model_is_exposed_as_white_in_photo()
    {
        var preset = Presets.MorningSun;
        float material = RenderStyle.Default.ComposeLook(preset, ViewMode.Photo, 0).ExposureEv;
        var clay = RenderStyle.Default with { Surface = SurfaceKind.Clay };
        Assert.Equal(material + 0.8f, clay.ComposeLook(preset, ViewMode.Photo, 0).ExposureEv, 3);
        Assert.Equal(material + 0.8f + 0.5f, clay.ComposeLook(preset, ViewMode.Photo, 0.5).ExposureEv, 3);

        // A mid or dark clay already meters correctly.
        Assert.True(Srgb8.TryParse("#C47E62", out var terracotta));
        Assert.InRange(RenderStyle.ClayExposureBias(terracotta), 0f, 0.1f);
        Assert.Equal(0f, RenderStyle.ClayExposureBias(new Srgb8(60, 60, 60)));
        Assert.Equal(0.8f, RenderStyle.ClayExposureBias(new Srgb8(255, 255, 255)));

        // Only Photo meters: AO and Toon show the clay colour as it is.
        Assert.Equal(0f, clay.ComposeLook(preset, ViewMode.Ao, 0).ExposureEv);
        Assert.Equal(0f, clay.ComposeLook(preset, ViewMode.Toon, 0).ExposureEv);
    }
}
