using System.Globalization;
using System.Text;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Look;

/// <summary>What colours the surfaces in Photo, AO and Toon. Values match rs_surface.</summary>
public enum SurfaceKind { Material = 0, Clay = 1, Layer = 2 }

/// <summary>The key light of Toon and Sketch. Values match rs_toon_light.</summary>
public enum KeyLight { Sun = 0, Camera = 1 }

/// <summary>What is seen behind the model. Only Scene keeps the render's own background.</summary>
public enum BackgroundKind { Scene, Colour, Gradient, Transparent }

/// <summary>An sRGB-encoded 8-bit colour, as typed by the user (#RRGGBB).</summary>
public readonly record struct Srgb8(byte R, byte G, byte B)
{
    public Rgb ToLinear() => Rgb.FromSrgb8(R, G, B);

    /// <summary>#RRGGBB, upper case.</summary>
    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";

    /// <summary>RRGGBB, lower case: the stored form.</summary>
    public string Hex => $"{R:x2}{G:x2}{B:x2}";

    /// <summary>Accepts RRGGBB or RGB with or without a leading #, surrounding spaces allowed.</summary>
    public static bool TryParse(string? text, out Srgb8 colour)
    {
        colour = default;
        var s = text?.Trim() ?? "";
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 3) s = string.Concat(s.Select(c => new string(c, 2)));
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint v))
            return false;
        colour = new Srgb8((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    public static Srgb8 Parse(string text) =>
        TryParse(text, out var c) ? c : throw new FormatException($"'{text}' is not a colour. Use #RRGGBB.");
}

/// <summary>The backdrop behind the model. For Colour only <see cref="Top"/> is used.</summary>
public readonly record struct Background(BackgroundKind Kind, Srgb8 Top = default, Srgb8 Bottom = default)
{
    public static Background Scene => new(BackgroundKind.Scene);
    public static Background Transparent => new(BackgroundKind.Transparent);
    public static Background Solid(Srgb8 colour) => new(BackgroundKind.Colour, colour, colour);
    public static Background Gradient(Srgb8 top, Srgb8 bottom) => new(BackgroundKind.Gradient, top, bottom);

    /// <summary>A display-only colour or gradient is composited behind the model.</summary>
    public bool IsBackdrop => Kind is BackgroundKind.Colour or BackgroundKind.Gradient;

    /// <summary>scene, transparent, rrggbb or rrggbb,rrggbb.</summary>
    public string Id => Kind switch
    {
        BackgroundKind.Colour => Top.Hex,
        BackgroundKind.Gradient => Top.Hex + "," + Bottom.Hex,
        BackgroundKind.Transparent => "transparent",
        _ => "scene",
    };

    public static bool TryParse(string? text, out Background background)
    {
        background = Scene;
        var s = text?.Trim() ?? "";
        if (s.Equals("scene", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Equals("transparent", StringComparison.OrdinalIgnoreCase)) { background = Transparent; return true; }
        var parts = s.Split(',');
        if (parts.Length == 1 && Srgb8.TryParse(parts[0], out var solid)) { background = Solid(solid); return true; }
        if (parts.Length == 2 && Srgb8.TryParse(parts[0], out var top) && Srgb8.TryParse(parts[1], out var bottom))
        {
            background = Gradient(top, bottom);
            return true;
        }
        return false;
    }

    public override string ToString() => Id;
}

/// <summary>A named colour choice in the panel.</summary>
public sealed record Swatch(string Name, Srgb8 Top, Srgb8 Bottom)
{
    public Swatch(string name, string colour) : this(name, Srgb8.Parse(colour), Srgb8.Parse(colour)) { }
    public Swatch(string name, string top, string bottom) : this(name, Srgb8.Parse(top), Srgb8.Parse(bottom)) { }
    public override string ToString() => Name;
}

public static class Swatches
{
    /// <summary>Model colours for clay surfaces, light to dark. The first is the default.</summary>
    public static IReadOnlyList<Swatch> Clay { get; } =
    [
        new("Warm white", "#EFEBE4"),
        new("Grey", "#B9BBBD"),
        new("Sand", "#D8C6A5"),
        new("Terracotta", "#C47E62"),
        new("Sage", "#A3B39A"),
        new("Slate", "#7F8C99"),
    ];

    /// <summary>Plain backdrops. The first is the default.</summary>
    public static IReadOnlyList<Swatch> Solid { get; } =
    [
        new("White", "#FFFFFF"),
        new("Paper", "#F3EFE7"),
        new("Light grey", "#E3E6E8"),
        new("Mid grey", "#9EA4A9"),
        new("Charcoal", "#2E3134"),
        new("Black", "#000000"),
        new("Sky", "#D6E4EF"),
    ];

    /// <summary>Vertical gradients, top to bottom. The first is the default.</summary>
    public static IReadOnlyList<Swatch> Gradients { get; } =
    [
        new("Studio", "#FFFFFF", "#D5DADE"),
        new("Pale sky", "#C7DAEA", "#F4F6F7"),
        new("Warm paper", "#F7F3EB", "#DCD2C2"),
        new("Graphite", "#4A4F55", "#1C1E21"),
        new("Dusk", "#30385A", "#C9997A"),
    ];
}

/// <summary>
/// The per-mode settings of the Look panel, independent of lighting and camera. The UI, the
/// command line and named views all hold one of these, and every render goes through
/// <see cref="ToRenderParams"/> and <see cref="ComposeLook"/>, so a headless render shows
/// what the user would see. Settings persist across modes and apply where the mode uses them.
/// </summary>
public sealed record RenderStyle
{
    public const double MinAoDistance = 0.05, MaxAoDistance = 20, MinAoStrength = 0.25, MaxAoStrength = 4;
    public const int MinToonBands = 2, MaxToonBands = 5;
    public const double MinLineWeight = 0.25, MaxLineWeight = 4;

    public SurfaceKind Surface { get; init; } = SurfaceKind.Material;
    public Srgb8 ClayColor { get; init; } = Swatches.Clay[0].Top;
    /// <summary>AO: how far occlusion reaches, in metres.</summary>
    public double AoDistance { get; init; } = 1;
    /// <summary>AO: exponent on the occlusion, higher is darker.</summary>
    public double AoStrength { get; init; } = 1;
    public int ToonBands { get; init; } = 3;
    public KeyLight KeyLight { get; init; } = KeyLight.Sun;
    /// <summary>Ink outlines over Photo, Muted and AO. Line, Toon, Sketch and Blueprint always draw them.</summary>
    public bool InkOutlines { get; init; }
    public double LineWeight { get; init; } = 1;
    /// <summary>Photo: round hard edges in shading so they catch the light.</summary>
    public bool SoftEdges { get; init; }
    public Background Background { get; init; } = Background.Scene;
    /// <summary>Photo, Muted and Toon: soft contact shading over the picture (AO distance and strength apply).</summary>
    public bool AoOverlay { get; init; }

    public static RenderStyle Default { get; } = new();

    public bool DrawsOutlines(ViewMode mode) => mode.DrawsOutlines() || (mode.OffersInk() && InkOutlines);

    /// <summary>
    /// The render settings for a mode. Values a mode does not use are left at their defaults, so
    /// changing them never restarts the render. <paramref name="flags"/> carries the scene
    /// switches (shadows, lamps, portals, ground); transparency and soft edges come from the style.
    /// </summary>
    public RenderParams ToRenderParams(ViewMode mode, uint maxSamples, double resolutionScale, RenderFlags flags)
    {
        flags &= ~(RenderFlags.Transparent | RenderFlags.SoftEdges | RenderFlags.Preview | RenderFlags.Motion | RenderFlags.AoOverlay);
        bool aoOverlay = AoOverlay && mode.OffersAoOverlay();
        if (aoOverlay) flags |= RenderFlags.AoOverlay;
        if (Background.Kind != BackgroundKind.Scene) flags |= RenderFlags.Transparent;
        if (mode == ViewMode.Photo && SoftEdges) flags |= RenderFlags.SoftEdges;
        if (!mode.UsesShadows()) flags &= ~RenderFlags.NoShadows;
        if (mode != ViewMode.Photo) flags &= ~RenderFlags.Ground; // offered with Photo's lighting only
        bool surface = mode.UsesSurface();
        return new RenderParams(mode, maxSamples, resolutionScale, flags)
        {
            Surface = surface ? Surface : SurfaceKind.Material,
            ClayColor = surface && Surface == SurfaceKind.Clay ? ClayColor.ToLinear() : default,
            AoDistance = mode == ViewMode.Ao || aoOverlay ? (float)Math.Clamp(AoDistance, MinAoDistance, MaxAoDistance) : 1f,
            AoStrength = mode == ViewMode.Ao || aoOverlay ? (float)Math.Clamp(AoStrength, MinAoStrength, MaxAoStrength) : 1f,
            ToonBands = mode == ViewMode.Toon ? (uint)Math.Clamp(ToonBands, MinToonBands, MaxToonBands) : 3u,
            KeyLight = mode.UsesKeyLight() ? KeyLight : KeyLight.Sun,
        };
    }

    /// <summary>
    /// The look for a mode: <see cref="Presets.ComposeLook"/> plus outlines, line weight and the
    /// backdrop. None of these restart the render.
    /// </summary>
    public LookData ComposeLook(Preset preset, ViewMode mode, double userExposureEv)
    {
        var look = Presets.ComposeLook(preset, mode, userExposureEv);
        bool lines = DrawsOutlines(mode);
        var b = Background;
        return look with
        {
            LineWeight = lines ? (float)Math.Clamp(LineWeight, MinLineWeight, MaxLineWeight) : 1f,
            // 0 keeps the mode's own outlines; 1 adds ink where the mode has none.
            Outline = mode.OffersInk() && InkOutlines ? 1f : 0f,
            Backdrop = b.Kind switch
            {
                BackgroundKind.Colour => RsBackdrop.Solid,
                BackgroundKind.Gradient => RsBackdrop.Gradient,
                _ => RsBackdrop.None,
            },
            BackdropColor = b.IsBackdrop ? b.Top.ToLinear() : default,
            BackdropColor2 = b.Kind == BackgroundKind.Gradient ? b.Bottom.ToLinear() : default,
        };
    }

    // ---- stored form (named views) ----
    // A compact key=value list joined with '&', defaults omitted. It travels after the mode in
    // the named-view settings (see ViewSettings.Style), so keep it short and readable.

    /// <summary>The non-default settings as key=value pairs joined with '&amp;'. Empty for the defaults.</summary>
    public string ToStyleString()
    {
        var d = Default;
        var b = new StringBuilder();
        void Add(string key, string value) => b.Append(b.Length > 0 ? "&" : "").Append(key).Append('=').Append(value);
        static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        if (Surface != d.Surface) Add("surface", Surface.ToString().ToLowerInvariant());
        if (ClayColor != d.ClayColor) Add("clay", ClayColor.Hex);
        if (AoDistance != d.AoDistance) Add("ao", N(AoDistance));
        if (AoStrength != d.AoStrength) Add("aos", N(AoStrength));
        if (ToonBands != d.ToonBands) Add("bands", ToonBands.ToString(CultureInfo.InvariantCulture));
        if (KeyLight != d.KeyLight) Add("key", KeyLight.ToString().ToLowerInvariant());
        if (InkOutlines) Add("ink", "1");
        if (LineWeight != d.LineWeight) Add("weight", N(LineWeight));
        if (SoftEdges) Add("soft", "1");
        if (Background != d.Background) Add("bg", Background.Id);
        if (AoOverlay) Add("aoo", "1");
        return b.ToString();
    }

    /// <summary>
    /// Reads <see cref="ToStyleString"/>. Missing keys take their defaults, unknown keys are
    /// ignored (a newer app may add some), and out-of-range numbers are clamped. Unreadable
    /// values keep the default and are named in <paramref name="skipped"/>.
    /// </summary>
    public static RenderStyle FromStyleString(string? text, List<string>? skipped = null)
    {
        var s = Default;
        if (string.IsNullOrWhiteSpace(text)) return s;
        foreach (var part in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string key = eq < 0 ? part : part[..eq], value = eq < 0 ? "" : part[(eq + 1)..];
            bool ok = true;
            switch (key)
            {
                case "surface": ok = TryEnum(value, out SurfaceKind surface); if (ok) s = s with { Surface = surface }; break;
                case "clay": ok = Srgb8.TryParse(value, out var clay); if (ok) s = s with { ClayColor = clay }; break;
                case "ao": ok = TryNumber(value, MinAoDistance, MaxAoDistance, out var ao); if (ok) s = s with { AoDistance = ao }; break;
                case "aos": ok = TryNumber(value, MinAoStrength, MaxAoStrength, out var aos); if (ok) s = s with { AoStrength = aos }; break;
                case "bands": ok = TryNumber(value, MinToonBands, MaxToonBands, out var bands); if (ok) s = s with { ToonBands = (int)Math.Round(bands) }; break;
                case "key": ok = TryEnum(value, out KeyLight light); if (ok) s = s with { KeyLight = light }; break;
                case "ink": ok = value is "0" or "1"; if (ok) s = s with { InkOutlines = value == "1" }; break;
                case "weight": ok = TryNumber(value, MinLineWeight, MaxLineWeight, out var weight); if (ok) s = s with { LineWeight = weight }; break;
                case "soft": ok = value is "0" or "1"; if (ok) s = s with { SoftEdges = value == "1" }; break;
                case "bg": ok = Background.TryParse(value, out var background); if (ok) s = s with { Background = background }; break;
                case "aoo": ok = value is "0" or "1"; if (ok) s = s with { AoOverlay = value == "1" }; break;
            }
            if (!ok) skipped?.Add($"{key} '{value}'");
        }
        return s;
    }

    internal static bool TryEnum<T>(string value, out T result) where T : struct, Enum
    {
        result = default;
        // Names only: Enum.TryParse would also accept numbers.
        var name = Enum.GetNames<T>().FirstOrDefault(n => n.Equals(value, StringComparison.OrdinalIgnoreCase));
        return name != null && Enum.TryParse(name, out result);
    }

    private static bool TryNumber(string value, double min, double max, out double result)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) || !double.IsFinite(result))
            return false;
        result = Math.Clamp(result, min, max);
        return true;
    }
}
