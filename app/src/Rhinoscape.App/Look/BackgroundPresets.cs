namespace Rhinoscape.App.Look;

/// <summary>
/// A named background that suits a mode. <see cref="Swatch"/> is what the panel shows for it:
/// for the mode's own background (<see cref="Background.Scene"/>) a likeness of what the mode
/// draws, otherwise the colours themselves.
/// </summary>
public sealed record BackgroundPreset(string Name, Background Background, Swatch Swatch)
{
    public bool IsScene => Background.Kind == BackgroundKind.Scene;
    /// <summary>The command-line name: lower case, words joined by '-'.</summary>
    public string Id => Name.ToLowerInvariant().Replace(' ', '-');
    public override string ToString() => Name;
}

/// <summary>
/// The background presets of each mode, the mode's own background first. In Photo, Muted, AO,
/// Toon, Line, X-ray and Resin a colour or gradient is a backdrop behind the model (the lighting
/// is unchanged); Resin's own background is one too (<see cref="OwnBackdrop"/>). In Sketch and Blueprint it is the sheet the drawing is made on, and the core
/// picks the medium to suit it (graphite or chalk, white or blue ink).
/// </summary>
public static class BackgroundPresets
{
    private static BackgroundPreset Own(string name, string top, string? bottom = null) =>
        new(name, Background.Scene, new Swatch(name, top, bottom ?? top));
    private static BackgroundPreset Colour(string name, string colour) =>
        new(name, Background.Solid(Srgb8.Parse(colour)), new Swatch(name, colour));
    private static BackgroundPreset Gradient(string name, string top, string bottom) =>
        new(name, Background.Gradient(Srgb8.Parse(top), Srgb8.Parse(bottom)), new Swatch(name, top, bottom));

    // Studio backdrops for the photographic modes: the sky still lights the model.
    private static readonly BackgroundPreset[] Photographic =
    [
        Own("Sky", "#9DB9D6", "#E4ECF2"),
        Colour("White", "#FFFFFF"),
        Colour("Warm grey", "#D8D3CB"),
        Gradient("Soft light", "#FFFFFF", "#D9DEE3"),
        Gradient("Dark slate", "#3C434B", "#1F2327"),
    ];

    private static readonly Dictionary<ViewMode, BackgroundPreset[]> ByMode = new()
    {
        [ViewMode.Photo] = Photographic,
        [ViewMode.Muted] = Photographic,
        // AO is shading only: quiet grounds that keep the grey scale readable.
        [ViewMode.Ao] =
        [
            Own("White", "#FFFFFF"),
            Colour("Light grey", "#E4E6E8"),
            Colour("Warm paper", "#F2EDE3"),
            Colour("Charcoal", "#2B2D30"),
        ],
        // Toon: flat, friendly colours, as in a comic panel.
        [ViewMode.Toon] =
        [
            Own("Pale sky", "#A9B3BC"),
            Colour("Cream", "#F5EEDC"),
            Colour("Sky blue", "#BCD7EE"),
            Colour("Mint", "#CDE7D6"),
            Colour("Peach", "#F6D2BE"),
            Colour("Night", "#232A3B"),
        ],
        // Line: diagram paper. Its layer colours need a light ground.
        [ViewMode.Line] =
        [
            Own("White", "#FFFFFF"),
            Colour("Cream", "#F6F1E5"),
            Colour("Light grey", "#E9EBED"),
        ],
        // Sheets of drawing paper. Light paper takes graphite, black takes white chalk, and
        // the toned papers take both (graphite in the shade, chalk in the light).
        [ViewMode.Sketch] =
        [
            Own("Drawing paper", "#F6F3EB"),
            Colour("Cream", "#EEE2C6"),
            Colour("Kraft", "#B89068"),
            Colour("Grey pastel", "#8F9296"),
            Colour("Black", "#1D1D1F"),
        ],
        // White lines on dark sheets, blue lines on the white one.
        [ViewMode.Blueprint] =
        [
            Own("Classic blue", "#143E80"),
            Colour("Dark navy", "#0F2240"),
            Colour("Black", "#141618"),
            Colour("White sheet", "#F6F7F4"),
        ],
        // The glowing edges need a dark ground.
        [ViewMode.XRay] =
        [
            Own("Dark navy", "#0E1626"),
            Colour("Black", "#050608"),
            Colour("Charcoal", "#1E2024"),
            Colour("Deep teal", "#0A2328"),
            Gradient("Midnight", "#1A2338", "#07090F"),
        ],
        // A resin model photographed in a studio: its own background is a white sheet
        // (ResinSheet, a backdrop).
        [ViewMode.Resin] =
        [
            Own("Studio white", "#FFFFFF"), // ResinSheet
            Colour("Soft grey", "#D9DCDF"),
            Colour("Black", "#0B0C0E"),
            Gradient("Pale studio", "#FFFFFF", "#DCE1E6"),
            Gradient("Mist", "#E3ECF2", "#FAFBFB"),
        ],
    };

    /// <summary>The sheet behind a resin model: Resin's own background.</summary>
    public static Srgb8 ResinSheet => new(0xFF, 0xFF, 0xFF);

    /// <summary>
    /// A mode whose own background is a backdrop rather than the render's background: Resin's
    /// studio sheet. Null for the other modes.
    /// </summary>
    public static Background? OwnBackdrop(ViewMode mode) => mode == ViewMode.Resin ? Background.Solid(ResinSheet) : null;

    /// <summary>The presets of a mode, its own background first.</summary>
    public static IReadOnlyList<BackgroundPreset> For(ViewMode mode) =>
        ByMode.TryGetValue(mode, out var presets) ? presets : Photographic;

    /// <summary>The preset with exactly this background in the mode, if any.</summary>
    public static BackgroundPreset? Matching(ViewMode mode, Background background) =>
        For(mode).FirstOrDefault(p => p.Background == background);

    /// <summary>A preset by name or id ("Kraft", "kraft", "grey-pastel"), case-insensitive.</summary>
    public static BackgroundPreset? Find(ViewMode mode, string name)
    {
        var n = name.Trim();
        return For(mode).FirstOrDefault(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase) ||
                                             p.Id.Equals(n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// In Sketch and Blueprint the background is the sheet: a colour or gradient changes the
    /// whole drawing, and Transparent leaves only the marks.
    /// </summary>
    public static bool IsSheet(this ViewMode mode) => mode is ViewMode.Sketch or ViewMode.Blueprint;
}

/// <summary>Where the AO overlay (RS_RENDER_AO_OVERLAY) is offered.</summary>
public static class AoOverlayModes
{
    /// <summary>
    /// Photo, Muted and Toon can add contact shading. AO is occlusion already; Line, Sketch and
    /// Blueprint draw theirs into the fill, the hatching and the surface tone; X-ray is see-through.
    /// </summary>
    public static bool OffersAoOverlay(this ViewMode mode) => mode is ViewMode.Photo or ViewMode.Muted or ViewMode.Toon;
}
