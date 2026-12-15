using Rhinoscape.App.Interop;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Look;

/// <summary>
/// Look stage parameters (mirrors rs_look_desc). Changing these never restarts rendering.
/// Haze: 0..1 depth-based aerial haze (share of the haze colour at the horizon);
/// HazeDistance 0 = scaled to the frame's depth range, else world units (metres);
/// HazeColor is a tint whose brightness follows the visible sky, black = the sky's own colour.
/// Glare: 0..1 soft glow around highlights. See docs/look.md.
/// </summary>
public sealed partial record LookData(
    float ExposureEv,
    float WhiteBalanceK = 6500f,
    float Contrast = 1f,
    float Saturation = 1f,
    float Grain = 0f,
    float Vignette = 0f,
    bool AutoExposure = true,
    RsViewTransform View = RsViewTransform.AgX,
    float Haze = 0f,
    float HazeDistance = 0f,
    Rgb HazeColor = default,
    float Glare = 0f,
    float LineWeight = 1f)
{
    public unsafe rs_look_desc ToNative()
    {
        var d = rs_look_desc.Create();
        d.view = View;
        d.auto_exposure = AutoExposure ? 1 : 0;
        d.exposure_ev = ExposureEv;
        d.white_balance_k = WhiteBalanceK;
        d.contrast = Contrast;
        d.saturation = Saturation;
        d.grain = Grain;
        d.vignette = Vignette;
        d.haze = Haze;
        d.haze_distance = HazeDistance;
        d.haze_color[0] = HazeColor.R;
        d.haze_color[1] = HazeColor.G;
        d.haze_color[2] = HazeColor.B;
        d.glare = Glare;
        d.line_weight = LineWeight;
        return d;
    }
}

/// <summary>
/// A preset sets light and look together (design doc, "Look pipeline and
/// presets"); the user then only adjusts time of day and exposure.
/// A sun-and-sky environment without a sun is an overcast sky in the core,
/// so untextured faces have shading even in a model without a ground plane.
/// White balance: the K value of the light being neutralised, so values above
/// 6500 warm the image (Lightroom convention). Values and reasons: docs/look.md
/// and docs/lighting.md.
/// </summary>
public sealed class Preset
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required double DefaultHour { get; init; }
    public required EnvironmentKind Kind { get; init; }
    public required Func<double, EnvironmentData> Environment { get; init; }
    public required LookData Look { get; init; }

    /// <summary>Two sRGB hex colours for the swatch thumbnail (sky to ground).</summary>
    public required (string Top, string Bottom) Swatch { get; init; }

    public override string ToString() => Name;
}

public static class Presets
{
    public const double MinHour = 5, MaxHour = 21;

    public static readonly Preset OvercastSoft = new()
    {
        Id = "overcast-soft",
        Name = "Overcast soft",
        DefaultHour = 12,
        Kind = EnvironmentKind.SunSky,
        Environment = h => new EnvironmentData(EnvironmentKind.SunSky, new Rgb(0.82f, 0.85f, 0.9f),
            Strength: 0.35f + 0.75f * (float)Sun.Daylight(h), Sun.Direction(h), SunStrength: 0f),
        Look = new LookData(0f, WhiteBalanceK: 6500f, Contrast: 1.3f, Saturation: 1.1f, Vignette: 0.1f,
            Haze: 0.05f),
        Swatch = ("#C9CED6", "#8E949C"),
    };

    public static readonly Preset MorningSun = new()
    {
        Id = "morning-sun",
        Name = "Morning sun",
        DefaultHour = 9,
        Kind = EnvironmentKind.SunSky,
        Environment = h => new EnvironmentData(EnvironmentKind.SunSky, new Rgb(0.6f, 0.75f, 1f),
            Strength: 1f, Sun.Direction(h), SunStrength: 3f, SunAngleDeg: 0.6f),
        Look = new LookData(-0.3f, WhiteBalanceK: 7000f, Contrast: 1.45f, Saturation: 1.15f, Vignette: 0.12f,
            Haze: 0.04f, Glare: 0.1f),
        Swatch = ("#9CC3EA", "#E9D9B8"),
    };

    public static readonly Preset GoldenHour = new()
    {
        Id = "golden-hour",
        Name = "Golden hour",
        DefaultHour = 6.9,
        Kind = EnvironmentKind.SunSky,
        Environment = h => new EnvironmentData(EnvironmentKind.SunSky, new Rgb(0.9f, 0.7f, 0.5f),
            Strength: 0.9f, Sun.Direction(h), SunStrength: 2.5f, SunAngleDeg: 1.2f),
        Look = new LookData(-0.2f, WhiteBalanceK: 7000f, Contrast: 1.45f, Saturation: 1.2f, Grain: 0.04f, Vignette: 0.2f,
            Haze: 0.22f, HazeColor: new Rgb(1f, 0.78f, 0.55f), Glare: 0.25f),
        Swatch = ("#F2B36B", "#7A4E3A"),
    };

    public static readonly Preset GalleryWhite = new()
    {
        Id = "gallery-white",
        Name = "Gallery white",
        DefaultHour = 12,
        Kind = EnvironmentKind.Uniform,
        Environment = h => new EnvironmentData(EnvironmentKind.Uniform, new Rgb(1f, 1f, 1f),
            Strength: 0.9f + 0.5f * (float)Sun.Daylight(h), Sun.Direction(h), SunStrength: 0f),
        Look = new LookData(0.8f, WhiteBalanceK: 6500f, Contrast: 1.45f, Saturation: 1.0f),
        Swatch = ("#FAFAFA", "#D8D8D8"),
    };

    public static readonly Preset DuskInterior = new()
    {
        Id = "dusk-interior",
        Name = "Dusk interior",
        DefaultHour = 18.25,
        Kind = EnvironmentKind.SunSky,
        Environment = h => new EnvironmentData(EnvironmentKind.SunSky, new Rgb(0.35f, 0.45f, 0.8f),
            Strength: 1f, Sun.Direction(h), SunStrength: 1f, SunAngleDeg: 2f),
        Look = new LookData(-0.8f, WhiteBalanceK: 7500f, Contrast: 1.3f, Saturation: 1.0f, Vignette: 0.2f,
            Glare: 0.2f),
        Swatch = ("#3D4E86", "#E0A35E"),
    };

    public static IReadOnlyList<Preset> All { get; } = [MorningSun, OvercastSoft, GoldenHour, GalleryWhite, DuskInterior];

    public static Preset Default => MorningSun;

    /// <summary>
    /// The look under lighting that does not come from a preset (a Rhino sun, a panorama, a scene
    /// file's own lighting): the default preset's tone without its exposure offset and white
    /// balance, which were chosen for that preset's sky and would tint or darken any other light.
    /// Not in <see cref="All"/>; only its look is used.
    /// </summary>
    public static readonly Preset Neutral = new()
    {
        Id = "neutral",
        Name = "Neutral",
        DefaultHour = MorningSun.DefaultHour,
        Kind = MorningSun.Kind,
        Environment = MorningSun.Environment,
        Look = MorningSun.Look with { ExposureEv = 0f, WhiteBalanceK = 6500f },
        Swatch = MorningSun.Swatch,
    };

    /// <summary>The preset whose look applies: the chosen one under preset lighting, else <see cref="Neutral"/>.</summary>
    public static Preset LookPreset(LightingSource lighting, Preset selected) =>
        lighting == LightingSource.Local ? selected : Neutral;

    /// <summary>
    /// The look for a preset, mode and user exposure offset. Grain, vignette,
    /// haze and glare are off in Line and Muted.
    /// </summary>
    public static LookData ComposeLook(Preset preset, ViewMode mode, double userExposureEv)
    {
        // AO, Toon, Sketch, Blueprint and X-ray are display-ready pictures, like Line:
        // plain sRGB with no metering or photographic effects. Exposure is a brightness offset.
        if (mode.IsStylised())
            return new LookData((float)userExposureEv, AutoExposure: false, View: RsViewTransform.Standard);
        // Line uses unlit layer colours. Framing more white paper should never
        // make the layer swatches darker or add a time-of-day colour cast.
        if (mode == ViewMode.Line)
            return new LookData((float)userExposureEv, AutoExposure: false, View: RsViewTransform.Standard);
        if (mode == ViewMode.Muted)
            return new LookData((float)userExposureEv + 0.35f, Contrast: 1.0f);
        var look = preset.Look with { ExposureEv = preset.Look.ExposureEv + (float)userExposureEv };
        // Resin is a model on a studio sheet: no aerial haze or vignette, and a little more
        // colour, which is what the resin is about.
        if (mode == ViewMode.Resin) look = look with { Haze = 0f, Vignette = 0f, Saturation = look.Saturation * ResinSaturation };
        return look;
    }

    /// <summary>Resin's saturation over the lighting preset's own.</summary>
    public const float ResinSaturation = 1.15f;
}

/// <summary>
/// The sun path of the presets: the solar position at 36° N on the equinox, by local solar time.
/// The sun rises due east at 6:00, stands 54° high in the south at noon and sets due west at 18:00.
/// North is +Y, as in Rhino's world axes. A document's own sun (Rhino sun) does not use this.
/// </summary>
public static class Sun
{
    public const double LatitudeDeg = 36;
    public const double MaxElevationDeg = 90 - LatitudeDeg;

    private static double HourAngle(double hour) => Math.PI * (hour - 12) / 12;
    private static readonly double SinLat = Math.Sin(LatitudeDeg * Math.PI / 180), CosLat = Math.Cos(LatitudeDeg * Math.PI / 180);

    /// <summary>Sun elevation in degrees (negative below the horizon).</summary>
    public static double ElevationDeg(double hour) => Math.Asin(CosLat * Math.Cos(HourAngle(hour))) * 180 / Math.PI;

    /// <summary>Compass azimuth in degrees: 90 east at 6:00, 180 south at noon, 270 west at 18:00.</summary>
    public static double AzimuthDeg(double hour)
    {
        double h = HourAngle(hour);
        double az = Math.Atan2(-Math.Sin(h), -SinLat * Math.Cos(h)) * 180 / Math.PI;
        return az < 0 ? az + 360 : az;
    }

    /// <summary>Unit vector towards the sun; +Y north, +X east, +Z up. Never more than 10° below the horizon.</summary>
    public static Vec3 Direction(double hour)
    {
        double el = Math.Max(ElevationDeg(hour), -10) * Math.PI / 180;
        double az = AzimuthDeg(hour) * Math.PI / 180;
        return new Vec3(Math.Sin(az) * Math.Cos(el), Math.Cos(az) * Math.Cos(el), Math.Sin(el)).Normalized();
    }

    /// <summary>0 at night, 1 at noon; smooth through dawn and dusk.</summary>
    public static double Daylight(double hour) => Math.Clamp((ElevationDeg(hour) + 6) / (MaxElevationDeg + 6), 0, 1);
}
