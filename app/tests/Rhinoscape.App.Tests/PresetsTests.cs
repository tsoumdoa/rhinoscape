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
    public void The_default_is_a_sunny_morning_lit_from_the_side_of_the_default_view()
    {
        Assert.Same(Presets.MorningSun, Presets.Default);
        Assert.Same(Presets.Default, Presets.All[0]); // the view model selects the first item at start
        var env = Presets.Default.Environment(Presets.Default.DefaultHour);
        Assert.Equal(EnvironmentKind.SunSky, env.Kind);
        // A clear sky needs a full-strength sun; the sun to sky ratio is that of a clear day.
        Assert.InRange(env.SunStrength / env.Strength, 2.5f, 4f);
        Assert.InRange(Sun.ElevationDeg(Presets.Default.DefaultHour), 25, 45);
        // Rhino's default perspective looks from the south-south-east (azimuth about 150).
        // A sun right behind the camera hides every shadow, so it stands well to the east of it.
        Assert.InRange(150 - Sun.AzimuthDeg(Presets.Default.DefaultHour), 20, 60);
    }

    [Fact]
    public void The_sun_path_is_an_equinox_day_at_36_north()
    {
        Assert.Equal(0, Sun.ElevationDeg(6), 6);
        Assert.Equal(90, Sun.AzimuthDeg(6), 6);
        Assert.Equal(Sun.MaxElevationDeg, Sun.ElevationDeg(12), 6);
        Assert.Equal(180, Sun.AzimuthDeg(12), 6);
        Assert.Equal(270, Sun.AzimuthDeg(18), 6);
        Assert.True(Sun.ElevationDeg(19) < -10);
        Assert.True(Sun.Direction(21).Z >= Math.Sin(-10.001 * Math.PI / 180), "the sun stops 10 degrees below the horizon");
        Assert.Equal(1, Sun.Daylight(12), 6);
        Assert.Equal(0, Sun.Daylight(21), 6);
        // East in the morning, west in the afternoon, always from the south half of the sky.
        Assert.True(Sun.Direction(9).X > 0 && Sun.Direction(9).Y < 0);
        Assert.True(Sun.Direction(15).X < 0 && Sun.Direction(15).Y < 0);
    }

    [Fact]
    public void Presets_differ_in_light_and_the_photo_looks_add_contrast()
    {
        // Overcast and the white studio have no sun; the others are clear skies.
        Assert.Equal(0f, Presets.OvercastSoft.Environment(12).SunStrength);
        Assert.Equal(0f, Presets.GalleryWhite.Environment(12).SunStrength);
        foreach (var p in new[] { Presets.MorningSun, Presets.GoldenHour, Presets.DuskInterior })
            Assert.True(p.Environment(p.DefaultHour).SunStrength >= 1f, p.Name + " keeps a clear sky");
        // Golden hour: a low sun in the east, which lights the facades the default view shows.
        var golden = Presets.GoldenHour.Environment(Presets.GoldenHour.DefaultHour);
        Assert.InRange(Sun.ElevationDeg(Presets.GoldenHour.DefaultHour), 5, 15);
        Assert.True(golden.SunDirection.X > 0);
        // Dusk: the sun has set and the picture is held darker than the meter would make it.
        Assert.InRange(Sun.ElevationDeg(Presets.DuskInterior.DefaultHour), -6, -1);
        Assert.True(Presets.DuskInterior.Look.ExposureEv < 0);
        // AgX alone renders white as light grey: every photo look adds tone contrast.
        foreach (var p in Presets.All)
        {
            Assert.InRange(p.Look.Contrast, 1.2f, 1.6f);
            Assert.InRange(p.Look.Saturation, 1f, 1.25f);
        }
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
    [InlineData(ViewMode.Line)]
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
