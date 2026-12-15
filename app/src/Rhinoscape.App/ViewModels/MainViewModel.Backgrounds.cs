using System.ComponentModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Rhinoscape.App.Look;

namespace Rhinoscape.App.ViewModels;

/// <summary>One entry of the Background menu: a preset of the mode, or a custom kind.</summary>
public sealed class BackgroundOption
{
    private BackgroundOption(string name, BackgroundPreset? preset, BackgroundKind kind, Swatch? swatch, string toolTip)
    {
        Name = name;
        Preset = preset;
        Kind = kind;
        _swatch = swatch;
        ToolTip = toolTip;
    }

    public static BackgroundOption For(BackgroundPreset preset, ViewMode mode) =>
        new(preset.Name, preset, preset.Background.Kind, preset.Swatch, preset.IsScene
            ? (mode.IsSheet() ? "The mode’s own sheet." : "What the mode shows behind the model.")
            : new SwatchItem(preset.Swatch).ToolTip);
    public static BackgroundOption CustomColour(ViewMode mode) =>
        new("Custom colour", null, BackgroundKind.Colour, null, mode.IsSheet() ? "A sheet of any colour." : "Any colour behind the model.");
    public static BackgroundOption CustomGradient(ViewMode mode) =>
        new("Custom gradient", null, BackgroundKind.Gradient, null, mode.IsSheet() ? "A sheet toned from top to bottom." : "Any two colours, top to bottom.");
    public static BackgroundOption Transparent(ViewMode mode) =>
        new("Transparent", null, BackgroundKind.Transparent, null, mode.IsSheet() ? "Only the drawing, without a sheet." : "Nothing behind the model.");

    public string Name { get; }
    /// <summary>The preset, or null for the custom entries.</summary>
    public BackgroundPreset? Preset { get; }
    public BackgroundKind Kind { get; }
    public string ToolTip { get; }
    public bool HasSwatch => _swatch is not null || Kind == BackgroundKind.Transparent;

    private readonly Swatch? _swatch;
    /// <summary>The chip: the preset's colours, a checkerboard for Transparent, none for the custom kinds.</summary>
    public IBrush? Brush => _brush ??= _swatch is { } s ? new SwatchItem(s).Brush
        : Kind == BackgroundKind.Transparent ? Checkerboard() : null;
    private IBrush? _brush;

    private static IBrush Checkerboard()
    {
        var light = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
        var dark = new SolidColorBrush(Color.FromRgb(0xC4, 0xC4, 0xC4));
        var group = new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing { Brush = light, Geometry = new RectangleGeometry(new Avalonia.Rect(0, 0, 8, 8)) },
                new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Avalonia.Rect(0, 0, 4, 4)) },
                new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Avalonia.Rect(4, 4, 4, 4)) },
            },
        };
        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            DestinationRect = new Avalonia.RelativeRect(0, 0, 8, 8, Avalonia.RelativeUnit.Absolute),
        };
    }

    public override string ToString() => Name;
}

// The Background menu with presets per mode, remembered per mode, and the AO overlay switch.
// The background itself stays in the Style controls (Background, SolidColor, Gradient*), so
// CurrentStyle, named views and headless renders see the current mode's choice.
public partial class MainViewModel
{
    // What each mode showed when it was left: its background, and whether it was a custom entry.
    private readonly Dictionary<ViewMode, (Background Background, bool Custom)> _modeBackgrounds = new();
    // The user chose Custom colour or Custom gradient (even if the colour equals a preset).
    private bool _customBackground;
    // A preset or a remembered background is being set: its steps are not typing.
    private bool _settingBackground;
    private readonly Dictionary<ViewMode, BackgroundOption[]> _backgroundOptions = new();

    /// <summary>The Background menu of the current mode: its presets, then the custom kinds.</summary>
    public IReadOnlyList<BackgroundOption> BackgroundOptions
    {
        get
        {
            var mode = SelectedMode;
            if (!_backgroundOptions.TryGetValue(mode, out var options))
            {
                options = BackgroundPresets.For(mode).Select(p => BackgroundOption.For(p, mode))
                    .Append(BackgroundOption.CustomColour(mode)).Append(BackgroundOption.CustomGradient(mode))
                    .Append(BackgroundOption.Transparent(mode)).ToArray();
                _backgroundOptions[mode] = options;
            }
            return options;
        }
    }

    /// <summary>The menu entry of the current background.</summary>
    public BackgroundOption? SelectedBackgroundOption
    {
        get
        {
            var options = BackgroundOptions;
            var current = CurrentStyle.Background;
            if (current.Kind == BackgroundKind.Transparent) return options.Single(o => o.Kind == BackgroundKind.Transparent && o.Preset is null);
            if (!_customBackground && options.FirstOrDefault(o => o.Preset?.Background == current) is { } preset) return preset;
            return current.Kind switch
            {
                BackgroundKind.Colour => options.Single(o => o.Preset is null && o.Kind == BackgroundKind.Colour),
                BackgroundKind.Gradient => options.Single(o => o.Preset is null && o.Kind == BackgroundKind.Gradient),
                _ => options[0],
            };
        }
        set
        {
            if (value is null || value == SelectedBackgroundOption) return;
            if (value.Preset is { } preset)
            {
                _customBackground = false;
                SetBackground(preset.Background);
            }
            else
            {
                // A custom entry starts from what is shown, so the colour can be adjusted from there.
                _customBackground = value.Kind != BackgroundKind.Transparent;
                if (value.Kind == BackgroundKind.Colour && Background == BackgroundKind.Gradient) SetSolidQuietly(GradientTop);
                if (value.Kind == BackgroundKind.Gradient && Background == BackgroundKind.Colour)
                    SetGradientQuietly(SolidColor, SolidColor);
                Background = value.Kind;
            }
            OnPropertyChanged(nameof(SelectedBackgroundOption));
            OnPropertyChanged(nameof(ShowSolidColours));
            OnPropertyChanged(nameof(ShowGradientColours));
        }
    }

    /// <summary>
    /// The panel shows the hex fields for the custom entries only; a preset is chosen from the menu.
    /// </summary>
    public bool ShowCustomColour => SelectedBackgroundOption is { Preset: null, Kind: BackgroundKind.Colour };
    public bool ShowCustomGradient => SelectedBackgroundOption is { Preset: null, Kind: BackgroundKind.Gradient };

    /// <summary>What a colour or gradient means in this mode, or what Transparent leaves.</summary>
    public string BackgroundHint => (SelectedMode.IsSheet(), Background) switch
    {
        (true, BackgroundKind.Colour or BackgroundKind.Gradient) => "The sheet the drawing is on. The pencil or ink suits its tone.",
        (true, BackgroundKind.Transparent) => "Only the drawing, without a sheet.",
        (false, BackgroundKind.Colour or BackgroundKind.Gradient) => "Shown behind the model only. Lighting is unchanged.",
        _ => "",
    };
    public bool ShowBackgroundHint => BackgroundHint.Length > 0;

    // ---- AO overlay ----

    [ObservableProperty] private bool _aoOverlay;

    /// <summary>Photo, Muted and Toon offer contact shading over the picture.</summary>
    public bool ShowAoOverlaySwitch => SelectedMode.OffersAoOverlay();
    /// <summary>Distance and strength: always in AO, and with the overlay on in Photo, Muted and Toon.</summary>
    public bool ShowAoControls => IsAo || (ShowAoOverlaySwitch && AoOverlay);

    partial void OnAoOverlayChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAoControls));
        PushStyle();
    }

    // ---- per-mode memory ----

    partial void OnSelectedModeChanging(ViewMode oldValue, ViewMode newValue)
    {
        if (oldValue == newValue) return;
        _modeBackgrounds[oldValue] = (CurrentStyle.Background, _customBackground);
        var (background, custom) = _modeBackgrounds.TryGetValue(newValue, out var kept) ? kept : (Look.Background.Scene, false);
        // Set quietly: the mode change pushes the render settings and the look once.
        bool suppress = _suppressPush;
        _suppressPush = true;
        try
        {
            _customBackground = custom;
            SetBackground(background);
        }
        finally { _suppressPush = suppress; }
    }

    /// <summary>Sets the style controls to a background (pushes once unless suppressed).</summary>
    private void SetBackground(Background b)
    {
        bool suppress = _suppressPush;
        _suppressPush = true;
        _settingBackground = true;
        try
        {
            if (b.Kind == BackgroundKind.Colour) SolidColor = b.Top;
            if (b.Kind == BackgroundKind.Gradient) (GradientTop, GradientBottom) = (b.Top, b.Bottom);
            Background = b.Kind;
        }
        finally { _suppressPush = suppress; _settingBackground = false; }
        PushStyle();
    }

    private void SetSolidQuietly(Srgb8 colour)
    {
        bool suppress = _suppressPush;
        _suppressPush = true;
        try { SolidColor = colour; }
        finally { _suppressPush = suppress; }
    }

    private void SetGradientQuietly(Srgb8 top, Srgb8 bottom)
    {
        bool suppress = _suppressPush;
        _suppressPush = true;
        try { (GradientTop, GradientBottom) = (top, bottom); }
        finally { _suppressPush = suppress; }
    }

    private static readonly HashSet<string> BackgroundInputs =
        [nameof(Background), nameof(SolidColor), nameof(GradientTop), nameof(GradientBottom), nameof(SelectedMode)];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not { } name || !BackgroundInputs.Contains(name)) return;
        if (name == nameof(SelectedMode))
        {
            OnPropertyChanged(nameof(BackgroundOptions));
            OnPropertyChanged(nameof(ShowAoOverlaySwitch));
            OnPropertyChanged(nameof(ShowAoControls));
        }
        // A typed colour that matches no preset is custom from then on.
        if (!_settingBackground && name is nameof(SolidColor) or nameof(GradientTop) or nameof(GradientBottom) &&
            Background is BackgroundKind.Colour or BackgroundKind.Gradient &&
            BackgroundPresets.Matching(SelectedMode, CurrentStyle.Background) is null)
            _customBackground = true;
        OnPropertyChanged(nameof(SelectedBackgroundOption));
        OnPropertyChanged(nameof(ShowCustomColour));
        OnPropertyChanged(nameof(ShowCustomGradient));
        OnPropertyChanged(nameof(BackgroundHint));
        OnPropertyChanged(nameof(ShowBackgroundHint));
    }
}
