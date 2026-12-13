using Rhinoscape.App.Interop;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Look;

public enum ViewMode { Photo = 0, Clay = 1, Line = 2, Paper = 3, Muted = 4 }

/// <summary>
/// Look stage parameters (mirrors rs_look_desc). Changing these never restarts rendering.
/// Haze: 0..1 depth-based aerial haze (share of the haze colour at the horizon);
/// HazeDistance 0 = scaled to the frame's depth range, else world units (metres);
/// HazeColor is a tint whose brightness follows the visible sky, black = the sky's own colour.
/// Glare: 0..1 soft glow around highlights. See docs/look.md.
/// </summary>
public sealed record LookData(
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

    /// <summary>The same look without the photographic effects (diagram modes).</summary>
    public LookData WithoutEffects() => this with { Grain = 0f, Vignette = 0f, Haze = 0f, Glare = 0f };
}

/// <summary>
/// A preset sets light and look together (design doc, "Look pipeline and
/// presets"); the user then only adjusts time of day and exposure.
/// Overcast uses the physical sky without direct sunlight so
/// untextured faces have shading even in a model without a ground plane.
/// White balance: the K value of the light being neutralised, so values above
/// 6500 warm the image (Lightroom convention) — to be confirmed with the core.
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
        Look = new LookData(0f, WhiteBalanceK: 6500f, Contrast: 0.9f, Saturation: 0.95f, Vignette: 0.08f,
            Haze: 0.12f),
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
        Look = new LookData(0f, WhiteBalanceK: 6900f, Contrast: 1.0f, Saturation: 1.0f, Vignette: 0.1f,
            Haze: 0.1f, Glare: 0.15f),
        Swatch = ("#9CC3EA", "#E9D9B8"),
    };

    public static readonly Preset GoldenHour = new()
    {
        Id = "golden-hour",
        Name = "Golden hour",
        DefaultHour = 17.6,
        Kind = EnvironmentKind.SunSky,
        Environment = h => new EnvironmentData(EnvironmentKind.SunSky, new Rgb(0.9f, 0.7f, 0.5f),
            Strength: 0.9f, Sun.Direction(h), SunStrength: 2.5f, SunAngleDeg: 1.2f),
        Look = new LookData(0.2f, WhiteBalanceK: 7800f, Contrast: 1.1f, Saturation: 1.1f, Grain: 0.05f, Vignette: 0.2f,
            Haze: 0.35f, HazeColor: new Rgb(1f, 0.78f, 0.55f), Glare: 0.45f),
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
        Look = new LookData(0.5f, WhiteBalanceK: 6500f, Contrast: 0.85f, Saturation: 0.9f),
        Swatch = ("#FAFAFA", "#D8D8D8"),
    };

    public static readonly Preset DuskInterior = new()
    {
        Id = "dusk-interior",
        Name = "Dusk interior",
        DefaultHour = 19.3,
        Kind = EnvironmentKind.SunSky,
        Environment = h => new EnvironmentData(EnvironmentKind.SunSky, new Rgb(0.35f, 0.45f, 0.8f),
            Strength: 0.6f, Sun.Direction(h), SunStrength: 0.4f, SunAngleDeg: 2f),
        Look = new LookData(0.7f, WhiteBalanceK: 7200f, Contrast: 1.05f, Saturation: 1.05f, Vignette: 0.15f,
            Glare: 0.35f),
        Swatch = ("#3D4E86", "#E0A35E"),
    };

    public static IReadOnlyList<Preset> All { get; } = [OvercastSoft, MorningSun, GoldenHour, GalleryWhite, DuskInterior];

    public static Preset Default => OvercastSoft;

    /// <summary>
    /// The look for a preset, mode and user exposure offset. Grain, vignette,
    /// haze and glare are off in the diagram modes (Clay, Line, Paper) and in
    /// Muted, which use flat light.
    /// </summary>
    public static LookData ComposeLook(Preset preset, ViewMode mode, double userExposureEv)
    {
        // Line uses unlit layer colours. Framing more white paper should never
        // make the layer swatches darker or add a time-of-day colour cast.
        if (mode == ViewMode.Line)
            return new LookData((float)userExposureEv, AutoExposure: false, View: RsViewTransform.Standard);
        if (mode == ViewMode.Muted)
            return new LookData((float)userExposureEv + 0.35f, Contrast: 0.9f);
        var look = preset.Look with { ExposureEv = preset.Look.ExposureEv + (float)userExposureEv };
        if (mode is ViewMode.Clay or ViewMode.Paper)
            look = look.WithoutEffects();
        return look;
    }
}

/// <summary>A simple sun path (equinox, mid latitude): rises due east at 6, sets due west at 18.</summary>
public static class Sun
{
    public const double MaxElevationDeg = 50;

    /// <summary>Sun elevation in degrees (negative below the horizon).</summary>
    public static double ElevationDeg(double hour) => MaxElevationDeg * Math.Sin(Math.PI * (hour - 6) / 12);

    /// <summary>Compass azimuth in degrees: 90 east at 6:00, 180 south at noon, 270 west at 18:00.</summary>
    public static double AzimuthDeg(double hour) => 90 + 15 * (hour - 6);

    /// <summary>Unit vector towards the sun; +Y north, +X east, +Z up.</summary>
    public static Vec3 Direction(double hour)
    {
        double el = Math.Max(ElevationDeg(hour), -10) * Math.PI / 180;
        double az = AzimuthDeg(hour) * Math.PI / 180;
        return new Vec3(Math.Sin(az) * Math.Cos(el), Math.Cos(az) * Math.Cos(el), Math.Sin(el)).Normalized();
    }

    /// <summary>0 at night, 1 at noon; smooth through dawn and dusk.</summary>
    public static double Daylight(double hour) => Math.Clamp((ElevationDeg(hour) + 6) / (MaxElevationDeg + 6), 0, 1);
}
