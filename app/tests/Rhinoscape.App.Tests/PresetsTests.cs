using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Tests;

public class PresetsTests
{
    [Fact]
    public void Golden_hour_has_warm_haze_and_glare_on()
    {
        var look = Presets.GoldenHour.Look;
        Assert.True(look.Haze > 0.2f, "golden hour is hazy");
        Assert.True(look.Glare > 0.2f, "golden hour glows");
        Assert.True(look.HazeColor.R > look.HazeColor.B, "golden hour haze is warm");
        Assert.True(look.WhiteBalanceK > 6500);
    }

    [Fact]
    public void Every_preset_stays_in_the_core_ranges()
    {
        foreach (var p in Presets.All)
        {
            var l = p.Look;
            Assert.InRange(l.Haze, 0f, 1f);
            Assert.InRange(l.Glare, 0f, 1f);
            Assert.True(l.HazeDistance >= 0);
            Assert.True(l.HazeColor.R >= 0 && l.HazeColor.G >= 0 && l.HazeColor.B >= 0);
            Assert.InRange(l.WhiteBalanceK, 1000f, 40000f);
            Assert.True(l.Contrast > 0);
        }
        // Interiors get no aerial haze; the studio look stays clean.
        Assert.Equal(0f, Presets.GalleryWhite.Look.Haze);
        Assert.Equal(0f, Presets.GalleryWhite.Look.Glare);
        Assert.Equal(0f, Presets.DuskInterior.Look.Haze);
    }

    [Theory]
    [InlineData(ViewMode.Clay)]
    [InlineData(ViewMode.Line)]
    [InlineData(ViewMode.Paper)]
    [InlineData(ViewMode.Muted)]
    public void Diagram_modes_have_no_photographic_effects(ViewMode mode)
    {
        foreach (var p in Presets.All)
        {
            var l = Presets.ComposeLook(p, mode, 0.5);
            Assert.Equal(0f, l.Haze);
            Assert.Equal(0f, l.Glare);
            Assert.Equal(0f, l.Grain);
            Assert.Equal(0f, l.Vignette);
        }
    }

    [Fact]
    public void Photo_keeps_the_preset_look_and_adds_the_user_exposure()
    {
        var l = Presets.ComposeLook(Presets.GoldenHour, ViewMode.Photo, -1);
        Assert.Equal(Presets.GoldenHour.Look with { ExposureEv = Presets.GoldenHour.Look.ExposureEv - 1 }, l);
    }

    [Fact]
    public unsafe void ToNative_copies_haze_and_glare()
    {
        var d = new LookData(1f, Haze: 0.3f, HazeDistance: 250f, HazeColor: new Rgb(1f, 0.5f, 0.25f), Glare: 0.4f).ToNative();
        Assert.Equal((uint)sizeof(rs_look_desc), d.struct_size);
        Assert.Equal(0.3f, d.haze);
        Assert.Equal(250f, d.haze_distance);
        Assert.Equal(1f, d.haze_color[0]);
        Assert.Equal(0.5f, d.haze_color[1]);
        Assert.Equal(0.25f, d.haze_color[2]);
        Assert.Equal(0.4f, d.glare);
        Assert.Equal(1f, d.exposure_ev);
    }
}
