namespace Rhinoscape.App.Look;

/// <summary>The render mode. Values match rs_mode in core.h (Clay 1 and Paper 3 are not offered).</summary>
public enum ViewMode { Photo = 0, Line = 2, Muted = 4, Ao = 5, Toon = 6, Sketch = 7, Blueprint = 8, XRay = 9, Resin = 10 }

/// <summary>
/// What each mode offers. Every place that depends on the mode asks here, so a new mode is
/// decided once instead of falling into another mode's branch.
/// </summary>
public static class ViewModes
{
    /// <summary>The order of the mode menu.</summary>
    public static IReadOnlyList<ViewMode> All { get; } =
        [ViewMode.Photo, ViewMode.Muted, ViewMode.Ao, ViewMode.Toon, ViewMode.Line, ViewMode.Sketch, ViewMode.Blueprint, ViewMode.XRay, ViewMode.Resin];

    /// <summary>The modes with their own button in the toolbar. The others are under More.</summary>
    public static IReadOnlyList<ViewMode> Pinned { get; } = [ViewMode.Photo, ViewMode.Line, ViewMode.Ao, ViewMode.Toon];

    public static string Label(this ViewMode mode) => mode switch
    {
        ViewMode.Ao => "AO",
        ViewMode.XRay => "X-ray",
        _ => mode.ToString(),
    };

    public static string Description(this ViewMode mode) => mode switch
    {
        ViewMode.Photo => "Physical light, sky and materials.",
        ViewMode.Muted => "Material colours under soft, even light.",
        ViewMode.Ao => "Soft contact shading only, without light.",
        ViewMode.Toon => "Flat tone steps and ink outlines.",
        ViewMode.Line => "Layer colours and crisp outlines for diagrams.",
        ViewMode.Sketch => "Pencil hatching and loose lines on paper.",
        ViewMode.Blueprint => "White linework on blueprint blue.",
        ViewMode.XRay => "See-through shells with glowing edges.",
        ViewMode.Resin => "A model cast in frosted, translucent resin.",
        _ => "",
    };

    /// <summary>The name used on the command line and in saved settings.</summary>
    public static string Id(this ViewMode mode) => mode.ToString();

    /// <summary>Command-line and saved names, case-insensitive. Accepts "x-ray" for XRay.</summary>
    public static bool TryParse(string? text, out ViewMode mode)
    {
        mode = ViewMode.Photo;
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Equals("x-ray", StringComparison.OrdinalIgnoreCase)) { mode = ViewMode.XRay; return true; }
        foreach (var m in All)
            if (m.ToString().Equals(text, StringComparison.OrdinalIgnoreCase)) { mode = m; return true; }
        return false;
    }

    /// <summary>Sky, sun or panorama lighting is chosen in the Look panel (Photo and Resin).</summary>
    public static bool UsesLighting(this ViewMode mode) => mode is ViewMode.Photo or ViewMode.Resin;

    /// <summary>Hard edges can be rounded in shading so they catch the light (Photo and Resin).</summary>
    public static bool OffersSoftEdges(this ViewMode mode) => mode is ViewMode.Photo or ViewMode.Resin;

    /// <summary>
    /// A display-ready picture rather than a photograph: plain sRGB, no auto-exposure, haze,
    /// glare, grain or vignette. Line has its own branch in ComposeLook with the same result.
    /// </summary>
    public static bool IsStylised(this ViewMode mode) =>
        mode is ViewMode.Ao or ViewMode.Toon or ViewMode.Sketch or ViewMode.Blueprint or ViewMode.XRay;

    /// <summary>
    /// Material, clay or layer colour (rs_surface). X-ray tints its glowing edges with it. In Resin it
    /// is the colour of the resin, and clay is one resin tint for everything.
    /// </summary>
    public static bool UsesSurface(this ViewMode mode) =>
        mode is ViewMode.Photo or ViewMode.Ao or ViewMode.Toon or ViewMode.XRay or ViewMode.Resin;

    /// <summary>A generated ground under the model takes its occlusion (AO) or cast shadow (Toon).</summary>
    public static bool UsesStyleGround(this ViewMode mode) => mode is ViewMode.Ao or ViewMode.Toon;

    /// <summary>One key light, from the sun or over the camera's shoulder (rs_toon_light).</summary>
    public static bool UsesKeyLight(this ViewMode mode) => mode is ViewMode.Toon or ViewMode.Sketch;

    /// <summary>Outlines are part of the mode and always drawn.</summary>
    public static bool DrawsOutlines(this ViewMode mode) =>
        mode is ViewMode.Line or ViewMode.Toon or ViewMode.Sketch or ViewMode.Blueprint;

    /// <summary>Ink outlines can be switched on over the picture. X-ray draws its own glowing edges.</summary>
    public static bool OffersInk(this ViewMode mode) =>
        mode is ViewMode.Photo or ViewMode.Muted or ViewMode.Ao or ViewMode.Resin;

    /// <summary>
    /// Cast shadows can be switched off. AO is all occlusion; Blueprint, X-ray and Resin have none
    /// (light soaks through a resin cast).
    /// </summary>
    public static bool UsesShadows(this ViewMode mode) =>
        mode is ViewMode.Photo or ViewMode.Muted or ViewMode.Line or ViewMode.Toon or ViewMode.Sketch;

    /// <summary>Glass ghosting reads in modes that shade surfaces.</summary>
    public static bool UsesGhost(this ViewMode mode) =>
        mode is ViewMode.Photo or ViewMode.Muted or ViewMode.Ao or ViewMode.Toon or ViewMode.Resin;
}
