using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rhinoscape.App.Look;

namespace Rhinoscape.App.ViewModels;

/// <summary>One render mode in the toolbar and the mode menu.</summary>
public sealed partial class ModeItem(ViewMode mode) : ObservableObject
{
    public ViewMode Mode { get; } = mode;
    /// <summary>Marks the current mode in the menu.</summary>
    [ObservableProperty] private bool _isCurrent = mode == ViewMode.Photo;
    public string Label => Mode.Label();
    public string Description => Mode.Description();
    public override string ToString() => Label;
}

/// <summary>A colour choice. The brush is created lazily on the UI thread.</summary>
public sealed class SwatchItem(Swatch swatch)
{
    public Swatch Swatch { get; } = swatch;
    public string Name => Swatch.Name;
    public string ToolTip => Swatch.Top == Swatch.Bottom ? $"{Name} {Swatch.Top}" : $"{Name} {Swatch.Top} to {Swatch.Bottom}";

    public IBrush Brush => _brush ??= Swatch.Top == Swatch.Bottom
        ? new SolidColorBrush(ToColor(Swatch.Top))
        : new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
            GradientStops = { new GradientStop(ToColor(Swatch.Top), 0), new GradientStop(ToColor(Swatch.Bottom), 1) },
        };
    private IBrush? _brush;

    internal static Color ToColor(Srgb8 c) => Color.FromRgb(c.R, c.G, c.B);
}

// Per-mode controls of the Look panel (surface, AO, toon, outlines, soft edges) and the
// background. Everything here goes through RenderStyle, as headless renders do.
public partial class MainViewModel
{
    // ---- mode picker ----

    public IReadOnlyList<ModeItem> ModeItems { get; } = ViewModes.All.Select(m => new ModeItem(m)).ToArray();
    public IReadOnlyList<ModeItem> PinnedModeItems => _pinned ??= ViewModes.Pinned.Select(m => ModeItems.Single(i => i.Mode == m)).ToArray();
    private IReadOnlyList<ModeItem>? _pinned;

    /// <summary>The toolbar button of the current mode, or null when the mode is under More.</summary>
    public ModeItem? SelectedPinnedMode
    {
        get => PinnedModeItems.FirstOrDefault(i => i.Mode == SelectedMode);
        set { if (value is not null) SelectedMode = value.Mode; }
    }

    public bool IsMoreMode => !ViewModes.Pinned.Contains(SelectedMode);
    /// <summary>"More", or the name of the current mode when it is one of the others.</summary>
    public string MoreLabel => IsMoreMode ? SelectedMode.Label() : "More";
    public string ModeDescription => SelectedMode.Description();

    // ---- style ----

    public IReadOnlyList<SurfaceKind> SurfaceKinds { get; } = Enum.GetValues<SurfaceKind>();
    public IReadOnlyList<KeyLight> KeyLights { get; } = Enum.GetValues<KeyLight>();
    public IReadOnlyList<BackgroundKind> BackgroundKinds { get; } = Enum.GetValues<BackgroundKind>();
    public IReadOnlyList<SwatchItem> ClaySwatches { get; } = Swatches.Clay.Select(s => new SwatchItem(s)).ToArray();
    public IReadOnlyList<SwatchItem> ResinSwatches { get; } = Swatches.Resin.Select(s => new SwatchItem(s)).ToArray();
    public IReadOnlyList<SwatchItem> SolidSwatches { get; } = Swatches.Solid.Select(s => new SwatchItem(s)).ToArray();
    public IReadOnlyList<SwatchItem> GradientSwatches { get; } = Swatches.Gradients.Select(s => new SwatchItem(s)).ToArray();

    [ObservableProperty] private SurfaceKind _surface;
    [ObservableProperty] private Srgb8 _clayColor = RenderStyle.Default.ClayColor;
    [ObservableProperty] private Srgb8 _resinColor = RenderStyle.Default.ResinColor;
    [ObservableProperty] private double _colorAmount = RenderStyle.Default.ColorAmount;
    [ObservableProperty] private double _resinOpacity = RenderStyle.Default.ResinOpacity;
    // AO distance: automatic (from the model's size) until the slider is moved.
    [ObservableProperty] private bool _aoDistanceAuto = RenderStyle.Default.AoDistanceIsAuto;
    [ObservableProperty] private double _aoDistance = 1;
    [ObservableProperty] private double _aoStrength = RenderStyle.Default.AoStrength;
    [ObservableProperty] private double _toonBands = RenderStyle.Default.ToonBands;
    [ObservableProperty] private KeyLight _keyLight = RenderStyle.Default.KeyLight;
    [ObservableProperty] private bool _styleGround = RenderStyle.Default.Ground;
    [ObservableProperty] private bool _inkOutlines;
    [ObservableProperty] private bool _softEdges;
    [ObservableProperty] private BackgroundKind _background;
    [ObservableProperty] private Srgb8 _solidColor = Swatches.Solid[0].Top;
    [ObservableProperty] private Srgb8 _gradientTop = Swatches.Gradients[0].Top;
    [ObservableProperty] private Srgb8 _gradientBottom = Swatches.Gradients[0].Bottom;

    /// <summary>The slider: the automatic distance while Auto is on; moving it fixes the distance.</summary>
    public double AoDistanceSlider
    {
        get => Math.Clamp(AoDistanceAuto ? RenderStyle.AutoAoDistance(_host?.Extents) : AoDistance,
            MinAoDistanceSlider, MaxAoDistanceSlider);
        set
        {
            // The slider echoing what it shows (the automatic distance, or a stored distance
            // beyond its range pinned at the end) is not the user moving it.
            if (Math.Abs(value - AoDistanceSlider) < 1e-9) return;
            AoDistance = value;
            AoDistanceAuto = false;
        }
    }
    public string AoDistanceText
    {
        get
        {
            double d = AoDistanceAuto ? RenderStyle.AutoAoDistance(_host?.Extents) : AoDistance;
            return d.ToString(d < 1 ? "0.00" : "0.0", CultureInfo.InvariantCulture) + " m";
        }
    }
    public string AoStrengthText => AoStrength.ToString("0.00", CultureInfo.InvariantCulture) + "×";
    public string ToonBandsText => ((int)Math.Round(ToonBands)).ToString(CultureInfo.InvariantCulture);
    public string ColorAmountText => Math.Round(ColorAmount * 100).ToString(CultureInfo.InvariantCulture) + "%";
    public string ResinOpacityText => Math.Round(ResinOpacity * 100).ToString(CultureInfo.InvariantCulture) + "%";

    public SwatchItem? SelectedClaySwatch
    {
        get => ClaySwatches.FirstOrDefault(s => s.Swatch.Top == ClayColor);
        set { if (value is not null) ClayColor = value.Swatch.Top; }
    }
    /// <summary>The resin chip of the resin colour, its own setting apart from the clay colour.</summary>
    public SwatchItem? SelectedResinSwatch
    {
        get => ResinSwatches.FirstOrDefault(s => s.Swatch.Top == ResinColor);
        set { if (value is not null) ResinColor = value.Swatch.Top; }
    }
    public SwatchItem? SelectedSolidSwatch
    {
        get => SolidSwatches.FirstOrDefault(s => s.Swatch.Top == SolidColor);
        set { if (value is not null) SolidColor = value.Swatch.Top; }
    }
    public SwatchItem? SelectedGradientSwatch
    {
        get => GradientSwatches.FirstOrDefault(s => s.Swatch.Top == GradientTop && s.Swatch.Bottom == GradientBottom);
        set
        {
            if (value is null) return;
            _suppressPush = true;
            try { GradientTop = value.Swatch.Top; }
            finally { _suppressPush = false; }
            GradientBottom = value.Swatch.Bottom;
        }
    }

    // A typed colour applies as soon as it is complete. Incomplete text is kept while typing
    // and replaced by the current colour when the field loses focus (see RefreshColourText).
    public string SolidColorText
    {
        get => SolidColor.ToString();
        set { if (Srgb8.TryParse(value, out var c)) SolidColor = c; }
    }
    public string GradientTopText
    {
        get => GradientTop.ToString();
        set { if (Srgb8.TryParse(value, out var c)) GradientTop = c; }
    }
    public string GradientBottomText
    {
        get => GradientBottom.ToString();
        set { if (Srgb8.TryParse(value, out var c)) GradientBottom = c; }
    }
    public IBrush SolidColorBrush => new SolidColorBrush(SwatchItem.ToColor(SolidColor));
    public IBrush GradientTopBrush => new SolidColorBrush(SwatchItem.ToColor(GradientTop));
    public IBrush GradientBottomBrush => new SolidColorBrush(SwatchItem.ToColor(GradientBottom));

    /// <summary>Called when a colour field loses focus: shows the colour in use.</summary>
    public void RefreshColourText()
    {
        OnPropertyChanged(nameof(SolidColorText));
        OnPropertyChanged(nameof(GradientTopText));
        OnPropertyChanged(nameof(GradientBottomText));
    }

    // ---- what the panel shows for the current mode ----

    public bool ShowSurface => SelectedMode.UsesSurface();
    /// <summary>AO and Toon with material or layer: the Colour slider (how strongly that colour shows over the clay).</summary>
    public bool ShowColorAmount => RenderStyle.UsesColorAmount(SelectedMode, Surface);
    /// <summary>The clay chips: for the clay surface, and for the base a faded colour is laid over (not in Resin).</summary>
    public bool ShowClayColours => ShowSurface && !IsResin && (Surface == SurfaceKind.Clay || CurrentStyle.FadesColour(SelectedMode));
    /// <summary>Resin: the opacity slider, and resin tints for the clay surface.</summary>
    public bool IsResin => SelectedMode == ViewMode.Resin;
    public bool ShowResinColours => IsResin && Surface == SurfaceKind.Clay;
    public bool IsAo => SelectedMode == ViewMode.Ao;
    public bool ShowToonBands => SelectedMode == ViewMode.Toon;
    public bool ShowStyleGround => SelectedMode.UsesStyleGround();
    public bool ShowKeyLight => SelectedMode.UsesKeyLight();
    public bool ShowInkSwitch => SelectedMode.OffersInk();
    public bool ShowLineWeight => CurrentStyle.DrawsOutlines(SelectedMode);
    public bool ShowSoftEdges => SelectedMode.OffersSoftEdges();
    public bool ShowShadows => SelectedMode.UsesShadows();
    public bool ShowStyleSection => ShowSurface || IsAo || ShowToonBands || ShowKeyLight || ShowInkSwitch || ShowLineWeight;
    /// <summary>The style section is named after the mode; Photo and Muted call it Style.</summary>
    public string StyleHeading => SelectedMode switch
    {
        ViewMode.Photo or ViewMode.Muted => "STYLE",
        ViewMode.Ao => "AMBIENT OCCLUSION",
        _ => SelectedMode.Label().ToUpperInvariant(),
    };
    /// <summary>The time of day sets the sun of Photo's preset lighting and the key light of Toon and Sketch.</summary>
    public bool ShowTime => (UsesLighting && Lighting == LightingSource.Local) || (ShowKeyLight && KeyLight == KeyLight.Sun);
    public bool ShowSolidColours => Background == BackgroundKind.Colour;
    public bool ShowGradientColours => Background == BackgroundKind.Gradient;
    public bool ShowBackdropNote => Background is BackgroundKind.Colour or BackgroundKind.Gradient;

    /// <summary>The panel's current settings.</summary>
    public RenderStyle CurrentStyle => new()
    {
        Surface = Surface,
        ClayColor = ClayColor,
        ResinColor = ResinColor,
        ColorAmount = ColorAmount,
        ResinOpacity = ResinOpacity,
        AoDistance = AoDistanceAuto ? 0 : AoDistance,
        AoStrength = AoStrength,
        ToonBands = (int)Math.Round(ToonBands),
        KeyLight = KeyLight,
        InkOutlines = InkOutlines,
        LineWeight = LineWeight,
        SoftEdges = SoftEdges,
        Ground = StyleGround,
        AoOverlay = AoOverlay,
        Background = Background switch
        {
            BackgroundKind.Colour => Look.Background.Solid(SolidColor),
            BackgroundKind.Gradient => Look.Background.Gradient(GradientTop, GradientBottom),
            BackgroundKind.Transparent => Look.Background.Transparent,
            _ => Look.Background.Scene,
        },
    };

    /// <summary>Sets every style control (command line, named views) and pushes once.</summary>
    public void ApplyStyle(RenderStyle style)
    {
        _suppressPush = true;
        try
        {
            Surface = style.Surface;
            ClayColor = style.ClayColor;
            ResinColor = style.ResinColor;
            ColorAmount = Math.Clamp(style.ColorAmount, RenderStyle.MinColorAmount, RenderStyle.MaxColorAmount);
            ResinOpacity = Math.Clamp(style.ResinOpacity, RenderStyle.MinResinOpacity, RenderStyle.MaxResinOpacity);
            AoDistanceAuto = style.AoDistanceIsAuto;
            // The stored range is wider than the slider's: a view saved with 12 m keeps 12 m.
            if (!style.AoDistanceIsAuto) AoDistance = Math.Clamp(style.AoDistance, RenderStyle.MinAoDistance, RenderStyle.MaxAoDistance);
            StyleGround = style.Ground;
            AoStrength = Math.Clamp(style.AoStrength, RenderStyle.MinAoStrength, RenderStyle.MaxAoStrength);
            ToonBands = Math.Clamp(style.ToonBands, RenderStyle.MinToonBands, RenderStyle.MaxToonBands);
            KeyLight = style.KeyLight;
            InkOutlines = style.InkOutlines;
            LineWeight = Math.Clamp(style.LineWeight, RenderStyle.MinLineWeight, RenderStyle.MaxLineWeight);
            SoftEdges = style.SoftEdges;
            AoOverlay = style.AoOverlay;
            _customBackground = false;
            var b = style.Background;
            if (b.Kind == BackgroundKind.Colour) SolidColor = b.Top;
            if (b.Kind == BackgroundKind.Gradient) (GradientTop, GradientBottom) = (b.Top, b.Bottom);
            Background = b.Kind;
        }
        finally { _suppressPush = false; }
        PushEnvironmentIfChanged();
        PushStyle();
    }

    /// <summary>The AO distance slider's range in metres. The command line accepts more.</summary>
    public const double MinAoDistanceSlider = 0.05, MaxAoDistanceSlider = 5;

    private void NotifyStyle()
    {
        foreach (var item in ModeItems) item.IsCurrent = item.Mode == SelectedMode;
        foreach (var name in StyleNames) OnPropertyChanged(name);
    }

    private static readonly string[] StyleNames =
    [
        nameof(ShowSurface), nameof(ShowClayColours), nameof(ShowColorAmount), nameof(IsAo), nameof(ShowToonBands), nameof(ShowKeyLight),
        nameof(ShowInkSwitch), nameof(ShowLineWeight), nameof(ShowSoftEdges), nameof(ShowShadows), nameof(ShowStyleSection),
        nameof(StyleHeading), nameof(ShowTime), nameof(SelectedPinnedMode), nameof(IsMoreMode), nameof(MoreLabel),
        nameof(ModeDescription), nameof(ShowStyleGround), nameof(IsResin), nameof(ShowResinColours),
    ];

    /// <summary>A new scene can change the automatic AO distance.</summary>
    private void RefreshAutoAoDistance()
    {
        if (!AoDistanceAuto) return;
        OnPropertyChanged(nameof(AoDistanceSlider));
        OnPropertyChanged(nameof(AoDistanceText));
        PushStyle();
    }

    // Style changes push the look (instant) and restart only when the render settings change.
    private void PushStyle()
    {
        if (_suppressPush) return;
        if (CurrentRenderOptions != _pushedOptions) PushRenderOptions();
        PushLook();
    }

    partial void OnSurfaceChanged(SurfaceKind value)
    {
        OnPropertyChanged(nameof(ShowClayColours));
        OnPropertyChanged(nameof(ShowResinColours));
        OnPropertyChanged(nameof(ShowColorAmount));
        PushStyle();
    }
    partial void OnResinOpacityChanged(double value)
    {
        OnPropertyChanged(nameof(ResinOpacityText));
        PushStyle();
    }
    partial void OnColorAmountChanged(double value)
    {
        OnPropertyChanged(nameof(ColorAmountText));
        OnPropertyChanged(nameof(ShowClayColours));
        PushStyle();
    }
    partial void OnClayColorChanged(Srgb8 value)
    {
        OnPropertyChanged(nameof(SelectedClaySwatch));
        PushStyle();
    }
    partial void OnResinColorChanged(Srgb8 value)
    {
        OnPropertyChanged(nameof(SelectedResinSwatch));
        PushStyle();
    }
    partial void OnAoDistanceChanged(double value)
    {
        OnPropertyChanged(nameof(AoDistanceSlider));
        OnPropertyChanged(nameof(AoDistanceText));
        PushStyle();
    }
    partial void OnAoDistanceAutoChanged(bool value)
    {
        OnPropertyChanged(nameof(AoDistanceSlider));
        OnPropertyChanged(nameof(AoDistanceText));
        PushStyle();
    }
    partial void OnStyleGroundChanged(bool value) => PushStyle();
    partial void OnAoStrengthChanged(double value)
    {
        OnPropertyChanged(nameof(AoStrengthText));
        PushStyle();
    }
    partial void OnToonBandsChanged(double value)
    {
        OnPropertyChanged(nameof(ToonBandsText));
        PushStyle();
    }
    partial void OnKeyLightChanged(KeyLight value)
    {
        OnPropertyChanged(nameof(ShowTime));
        PushStyle();
    }
    partial void OnInkOutlinesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLineWeight));
        OnPropertyChanged(nameof(ShowStyleSection));
        PushStyle();
    }
    partial void OnSoftEdgesChanged(bool value) => PushStyle();
    partial void OnBackgroundChanged(BackgroundKind value)
    {
        OnPropertyChanged(nameof(ShowSolidColours));
        OnPropertyChanged(nameof(ShowGradientColours));
        OnPropertyChanged(nameof(ShowBackdropNote));
        PushStyle();
    }
    partial void OnSolidColorChanged(Srgb8 value)
    {
        OnPropertyChanged(nameof(SelectedSolidSwatch));
        OnPropertyChanged(nameof(SolidColorText));
        OnPropertyChanged(nameof(SolidColorBrush));
        PushStyle();
    }
    partial void OnGradientTopChanged(Srgb8 value)
    {
        OnPropertyChanged(nameof(SelectedGradientSwatch));
        OnPropertyChanged(nameof(GradientTopText));
        OnPropertyChanged(nameof(GradientTopBrush));
        PushStyle();
    }
    partial void OnGradientBottomChanged(Srgb8 value)
    {
        OnPropertyChanged(nameof(SelectedGradientSwatch));
        OnPropertyChanged(nameof(GradientBottomText));
        OnPropertyChanged(nameof(GradientBottomBrush));
        PushStyle();
    }
}
