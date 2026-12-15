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

    /// <summary>
    /// Resin colours for the clay surface in Resin. The first is the default
    /// (<see cref="RenderStyle.ResinColor"/>), the same as the core's default resin tint.
    /// </summary>
    public static IReadOnlyList<Swatch> Resin { get; } =
    [
        new("Aqua", "#35B8B0"),
        new("Milky white", "#F2F0EA"),
        new("Amber", "#F0A030"),
        new("Rose", "#EE6A8A"),
        new("Mint", "#5FD09A"),
        new("Violet", "#8F74E6"),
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
    public const double DefaultAoStrength = 1.2;
    public const double MinColorAmount = 0.1, MaxColorAmount = 1, DefaultColorAmount = 0.5;
    public const double MinResinOpacity = 0.05, MaxResinOpacity = 1, DefaultResinOpacity = 0.5;
    /// <summary>Automatic AO distance: this share of the model's diagonal, within the limits below.</summary>
    public const double AutoAoShare = 0.125, MinAutoAoDistance = 0.1, MaxAutoAoDistance = 5;

    /// <summary>True when <see cref="AoDistance"/> follows the model's size.</summary>
    public bool AoDistanceIsAuto => AoDistance <= 0;

    /// <summary>
    /// The AO distance that suits a model of this size: about 3 m for a house on its plot,
    /// a few centimetres for a chair. 1 m without a model.
    /// </summary>
    public static double AutoAoDistance(Bounds3? extents)
    {
        if (extents is not { } b) return 1;
        double diagonal = (b.Max - b.Min).Length;
        if (!double.IsFinite(diagonal) || diagonal <= 0) return 1;
        // Whole slider steps (0.05 m), so the slider shows it exactly.
        return Math.Clamp(Math.Round(AutoAoShare * diagonal * 20) / 20, MinAutoAoDistance, MaxAutoAoDistance);
    }

    /// <summary>The AO distance in metres for a model with these extents.</summary>
    public double EffectiveAoDistance(Bounds3? extents) =>
        AoDistanceIsAuto ? AutoAoDistance(extents) : Math.Clamp(AoDistance, MinAoDistance, MaxAoDistance);

    public SurfaceKind Surface { get; init; } = SurfaceKind.Material;
    public Srgb8 ClayColor { get; init; } = Swatches.Clay[0].Top;
    /// <summary>
    /// AO and Toon with the material or layer surface: how strongly that colour shows over the
    /// clay colour, like a layer's opacity (1 = full colour). See <see cref="FadesColour"/>.
    /// </summary>
    public double ColorAmount { get; init; } = DefaultColorAmount;
    /// <summary>
    /// True when the mode lays the material or layer colour over the clay colour at
    /// <see cref="ColorAmount"/> (AO and Toon, material or layer surface).
    /// </summary>
    public static bool UsesColorAmount(ViewMode mode, SurfaceKind surface) =>
        (mode is ViewMode.Ao or ViewMode.Toon) && (surface is SurfaceKind.Material or SurfaceKind.Layer);
    /// <summary>True when <see cref="ColorAmount"/> applies to this mode and fades the colour (below 1).</summary>
    public bool FadesColour(ViewMode mode) =>
        UsesColorAmount(mode, Surface) && Math.Clamp(ColorAmount, MinColorAmount, MaxColorAmount) < MaxColorAmount;
    /// <summary>
    /// Resin: how solid the resin is, from clear jelly (low) to solid glossy plastic (1). A
    /// material's transmission makes it clearer still, so glass stays see-through.
    /// </summary>
    public double ResinOpacity { get; init; } = DefaultResinOpacity;
    /// <summary>
    /// Resin with the clay surface: the resin's colour. Its own setting, apart from
    /// <see cref="ClayColor"/> (the matte clay of the other modes), and always sent as chosen.
    /// </summary>
    public Srgb8 ResinColor { get; init; } = Swatches.Resin[0].Top;
    /// <summary>
    /// AO: how far occlusion reaches, in metres. 0 (the default) follows the model's size,
    /// see <see cref="AutoAoDistance"/>.
    /// </summary>
    public double AoDistance { get; init; }
    /// <summary>AO: exponent on the occlusion, higher is darker.</summary>
    public double AoStrength { get; init; } = DefaultAoStrength;
    public int ToonBands { get; init; } = 3;
    /// <summary>Toon and Sketch: the camera light works outside and inside; the sun only outside.</summary>
    public KeyLight KeyLight { get; init; } = KeyLight.Camera;
    /// <summary>AO and Toon: a ground under the model that takes its occlusion or cast shadow.</summary>
    public bool Ground { get; init; } = true;
    /// <summary>Ink outlines over Photo, Muted, AO and Resin. Line, Toon, Sketch and Blueprint always draw them.</summary>
    public bool InkOutlines { get; init; }
    public double LineWeight { get; init; } = 1;
    /// <summary>Photo and Resin: round hard edges in shading so they catch the light.</summary>
    public bool SoftEdges { get; init; }
    public Background Background { get; init; } = Background.Scene;
    /// <summary>Photo, Muted and Toon: soft contact shading over the picture (AO distance and strength apply).</summary>
    public bool AoOverlay { get; init; }

    public static RenderStyle Default { get; } = new();

    public bool DrawsOutlines(ViewMode mode) => mode.DrawsOutlines() || (mode.OffersInk() && InkOutlines);

    /// <summary>
    /// The render settings for a mode. Values a mode does not use are left at their defaults, so
    /// changing them never restarts the render. <paramref name="flags"/> carries the scene
    /// switches (shadows, lamps, portals, Photo's document ground); transparency, soft edges and
    /// the AO and Toon ground come from the style. <paramref name="extents"/> (the model's world
    /// bounds) sets the automatic AO distance.
    /// </summary>
    public RenderParams ToRenderParams(ViewMode mode, uint maxSamples, double resolutionScale, RenderFlags flags,
                                       Bounds3? extents = null)
    {
        flags &= ~(RenderFlags.Transparent | RenderFlags.SoftEdges | RenderFlags.Preview | RenderFlags.Motion | RenderFlags.AoOverlay);
        bool aoOverlay = AoOverlay && mode.OffersAoOverlay();
        if (aoOverlay) flags |= RenderFlags.AoOverlay;
        if (ShownBackground(mode).Kind != BackgroundKind.Scene) flags |= RenderFlags.Transparent;
        if (mode.OffersSoftEdges() && SoftEdges) flags |= RenderFlags.SoftEdges;
        if (!mode.UsesShadows()) flags &= ~RenderFlags.NoShadows;
        // Photo: the document's ground. AO and Toon: the style's own ground. Elsewhere none.
        if (mode is ViewMode.Ao or ViewMode.Toon) flags = Ground ? flags | RenderFlags.Ground : flags & ~RenderFlags.Ground;
        else if (mode != ViewMode.Photo) flags &= ~RenderFlags.Ground;
        bool surface = mode.UsesSurface();
        // AO and Toon with material or layer: the colour is laid over the clay colour.
        bool fades = surface && FadesColour(mode);
        return new RenderParams(mode, maxSamples, resolutionScale, flags)
        {
            Surface = surface ? Surface : SurfaceKind.Material,
            // Resin's clay surface takes the resin colour, always as chosen. X-ray's default clay
            // is its own cool glow (zero asks the core for it). When the colour is faded, the
            // clay colour is the base it is laid over.
            ClayColor = mode == ViewMode.Resin
                ? (Surface == SurfaceKind.Clay ? ExplicitClay(ResinColor) : default)
                : (surface && Surface == SurfaceKind.Clay && !(mode == ViewMode.XRay && ClayColor == Default.ClayColor)) || fades
                    ? ExplicitClay(ClayColor) : default,
            ColorAmount = fades ? (float)Math.Clamp(ColorAmount, MinColorAmount, MaxColorAmount) : 1f,
            ResinOpacity = mode == ViewMode.Resin ? (float)Math.Clamp(ResinOpacity, MinResinOpacity, MaxResinOpacity) : 1f,
            AoDistance = mode == ViewMode.Ao || aoOverlay ? (float)EffectiveAoDistance(extents) : 1f,
            AoStrength = mode == ViewMode.Ao || aoOverlay ? (float)Math.Clamp(AoStrength, MinAoStrength, MaxAoStrength) : 1f,
            ToonBands = mode == ViewMode.Toon ? (uint)Math.Clamp(ToonBands, MinToonBands, MaxToonBands) : 3u,
            KeyLight = mode.UsesKeyLight() ? KeyLight : KeyLight.Sun,
        };
    }

    /// <summary>
    /// What is behind the model in this mode. The mode's own background (Scene) is the render's
    /// background, except in Resin, whose own background is a studio sheet shown as a backdrop
    /// (the sky still lights the model).
    /// </summary>
    public Background ShownBackground(ViewMode mode) =>
        Background.Kind == BackgroundKind.Scene && BackgroundPresets.OwnBackdrop(mode) is { } own ? own : Background;

    /// <summary>
    /// The clay colour as the core takes it. All zero asks the core for the mode's default clay,
    /// so a chosen black is sent as the darkest grey that is not zero.
    /// </summary>
    internal static Rgb ExplicitClay(Srgb8 clay)
    {
        var c = clay.ToLinear();
        return c.R == 0 && c.G == 0 && c.B == 0 ? new Rgb(1e-4f, 1e-4f, 1e-4f) : c;
    }

    /// <summary>
    /// Exposure lift for a white-model Photo. The meter aims the picture at a mid tone, which turns
    /// a model that is white all over grey; a light clay gets up to +0.8 EV so it reads as white,
    /// a mid or dark clay none.
    /// </summary>
    public static float ClayExposureBias(Srgb8 clay)
    {
        var c = clay.ToLinear();
        double luminance = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        return (float)(0.8 * Math.Clamp((luminance - 0.25) / 0.4, 0, 1));
    }

    /// <summary>
    /// The look for a mode: <see cref="Presets.ComposeLook"/> plus outlines, line weight and the
    /// backdrop. None of these restart the render.
    /// </summary>
    public LookData ComposeLook(Preset preset, ViewMode mode, double userExposureEv)
    {
        var look = Presets.ComposeLook(preset, mode, userExposureEv);
        if (mode == ViewMode.Photo && Surface == SurfaceKind.Clay)
            look = look with { ExposureEv = look.ExposureEv + ClayExposureBias(ClayColor) };
        bool lines = DrawsOutlines(mode);
        var b = ShownBackground(mode);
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

    /// <summary>
    /// The non-default settings as key=value pairs joined with '&amp;'. Empty for the defaults.
    /// With a <paramref name="mode"/>, the resin opacity and colour are written only for Resin, the
    /// one mode that uses them, and the clay colour (which Resin does not use) for every mode but
    /// Resin: that keeps every mode's text within what an older plugin stores.
    /// </summary>
    public string ToStyleString(ViewMode? mode = null)
    {
        var d = Default;
        var b = new StringBuilder();
        void Add(string key, string value) => b.Append(b.Length > 0 ? "&" : "").Append(key).Append('=').Append(value);
        static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        // Keys are short on purpose: an older plugin stores at most 128 characters of mode text.
        if (Surface != d.Surface) Add("sf", Surface.ToString().ToLowerInvariant());
        if (ClayColor != d.ClayColor && mode != ViewMode.Resin) Add("clay", ClayColor.Hex);
        if (ColorAmount != d.ColorAmount) Add("ca", N(ColorAmount));
        if (AoDistance != d.AoDistance) Add("ao", AoDistanceIsAuto ? "auto" : N(AoDistance));
        if (AoStrength != d.AoStrength) Add("aos", N(AoStrength));
        if (ToonBands != d.ToonBands) Add("tb", ToonBands.ToString(CultureInfo.InvariantCulture));
        if (KeyLight != d.KeyLight) Add("key", KeyLight.ToString().ToLowerInvariant());
        if (InkOutlines) Add("ink", "1");
        if (LineWeight != d.LineWeight) Add("lw", N(LineWeight));
        if (SoftEdges) Add("soft", "1");
        if (Background != d.Background) Add("bg", Background.Id);
        if (Ground != d.Ground) Add("gr", Ground ? "1" : "0");
        if (AoOverlay) Add("aoo", "1");
        if (ResinOpacity != d.ResinOpacity && mode is null or ViewMode.Resin) Add("op", N(ResinOpacity));
        if (ResinColor != d.ResinColor && mode is null or ViewMode.Resin) Add("rc", ResinColor.Hex);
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
                case "sf" or "surface": ok = TryEnum(value, out SurfaceKind surface); if (ok) s = s with { Surface = surface }; break;
                case "clay": ok = Srgb8.TryParse(value, out var clay); if (ok) s = s with { ClayColor = clay }; break;
                case "ca": ok = TryNumber(value, MinColorAmount, MaxColorAmount, out var amount); if (ok) s = s with { ColorAmount = amount }; break;
                case "ao":
                    if (value == "auto") { s = s with { AoDistance = 0 }; break; }
                    ok = TryNumber(value, MinAoDistance, MaxAoDistance, out var ao);
                    if (ok) s = s with { AoDistance = ao };
                    break;
                case "aos": ok = TryNumber(value, MinAoStrength, MaxAoStrength, out var aos); if (ok) s = s with { AoStrength = aos }; break;
                case "tb" or "bands": ok = TryNumber(value, MinToonBands, MaxToonBands, out var bands); if (ok) s = s with { ToonBands = (int)Math.Round(bands) }; break;
                case "key": ok = TryEnum(value, out KeyLight light); if (ok) s = s with { KeyLight = light }; break;
                case "ink": ok = value is "0" or "1"; if (ok) s = s with { InkOutlines = value == "1" }; break;
                case "lw" or "weight": ok = TryNumber(value, MinLineWeight, MaxLineWeight, out var weight); if (ok) s = s with { LineWeight = weight }; break;
                case "soft": ok = value is "0" or "1"; if (ok) s = s with { SoftEdges = value == "1" }; break;
                case "gr" or "ground": ok = value is "0" or "1"; if (ok) s = s with { Ground = value == "1" }; break;
                case "bg": ok = Background.TryParse(value, out var background); if (ok) s = s with { Background = background }; break;
                case "aoo": ok = value is "0" or "1"; if (ok) s = s with { AoOverlay = value == "1" }; break;
                case "rc": ok = Srgb8.TryParse(value, out var resin); if (ok) s = s with { ResinColor = resin }; break;
                case "op": ok = TryNumber(value, MinResinOpacity, MaxResinOpacity, out var opacity); if (ok) s = s with { ResinOpacity = opacity }; break;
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
