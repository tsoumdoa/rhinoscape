using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;

namespace Rhinoscape.App;

/// <summary>Command line: see <see cref="Usage"/>.</summary>
public sealed class AppOptions
{
    public bool Demo { get; set; }
    public ViewMode Mode { get; set; } = ViewMode.Photo;
    public LightingSource Lighting { get; set; } = LightingSource.Local;
    public double Rotation { get; set; }
    public RenderFlags Flags { get; set; }
    public string? CoreDir { get; set; }
    public string? Pipe { get; set; }
    public string? SmokeOutput { get; set; }
    public uint Samples { get; set; } = 64;
    public uint Width { get; set; } = 1280;
    public uint Height { get; set; } = 720;
    public double TimeoutSeconds { get; set; } = 300;
    public int Deltas { get; set; } = 5;
    public RsBackendKind Backend { get; set; } = RsBackendKind.Auto;
    public RsDeviceKind Device { get; set; } = RsDeviceKind.Auto;
    public bool Help { get; set; }
    /// <summary>A saved scene to open instead of the demo.</summary>
    public string? ScenePath { get; set; }
    /// <summary>Where to save the current scene (also <c>RHINOSCAPE_SAVE_SCENE</c>, applied by Program).</summary>
    public string? SaveScenePath { get; set; }
    public Preset Preset { get; set; } = Presets.Default;
    /// <summary>Time of day for the preset; null uses the preset's default hour.</summary>
    public double? Hour { get; set; }
    public double ExposureEv { get; set; }
    /// <summary>Surface, AO, toon, outline, soft-edge and background settings, as in the Look panel.</summary>
    public RenderStyle Style { get; set; } = RenderStyle.Default;

    public bool IsSmoke => SmokeOutput is not null;
    public double PresetHour => Hour ?? Preset.DefaultHour;

    public const string Usage = """
        Rhinoscape.App [options]
          --demo                 open the built-in demo scene (no Rhino needed)
          --scene <file>         open a saved .rsscene instead of the demo (no Rhino needed);
                                 its camera and viewport shape start the view
          --save-scene <file>    save the current scene as .rsscene; with --pipe after every
                                 Rhino update (env RHINOSCAPE_SAVE_SCENE does the same)
          --mode <mode>          photo | muted | ao | toon | line | sketch | blueprint | xray |
                                 resin (default photo)
          --lighting <source>    preset | rhino (pipe only) | scene (--scene only: the file's
                                 own lighting) | cloudy | midday | sunset | dusk | studio | warehouse
          --preset <id>          overcast-soft | morning-sun | golden-hour | gallery-white |
                                 dusk-interior (default overcast-soft)
          --hour <h>             time of day for the preset, 5 to 21 (default: the preset's)
          --exposure <ev>        exposure offset in EV, -5 to 5 (default 0)
          --rotation <degrees>   panorama rotation, 0 to 360
          --pipe <name>          connect to the Rhino plugin
          --core <dir>           folder containing rhinoscape_core.dll
          --backend <b>          auto | reference | cycles
          --device <d>           auto | cpu | hip | hiprt | cuda | optix | oneapi | metal
          --surface <s>          photo, ao, toon, xray and resin: material | clay | layer
                                 (default material)
          --clay-color <hex>     clay colour, e.g. #EFEBE4; with --mode resin the resin colour
                                 (default #35B8B0 aqua) (implies --surface clay; a --surface
                                 after it keeps material or layer over this clay)
          --color-amount <x>     ao and toon with material or layer: how strongly that colour
                                 shows over the clay colour, 0.1 to 1 (default 0.5; 1 = full)
          --opacity <x>          resin: how solid the resin is, 0.05 (clear jelly) to 1 (solid
                                 plastic) (default 0.5); glass stays clearer
          --ao-distance <m>      ao: occlusion distance in metres, 0.05 to 20, or auto
                                 (default auto: follows the model's size)
          --ao-strength <x>      ao: 0.25 to 4, higher is darker (default 1.2)
          --toon-bands <n>       toon: tone steps, 2 to 5 (default 3)
          --toon-light <l>       toon and sketch key light: sun (follows --hour) | camera
                                 (default camera)
          --outline              ink outlines in photo, muted, ao and resin (always on in line,
                                 toon, sketch and blueprint)
          --line-weight <x>      outline weight, 0.25 to 4 (default 1)
          --soft-edges           photo and resin: round hard edges so they catch the light
          --ground               photo: use the Rhino ground plane of the scene; over a colour,
                                 gradient or transparent background only its shadow shows
          --no-ground            ao and toon: no ground under the model (default on)
          --background <b>       scene | transparent | <hex> | <hex>,<hex> (top, bottom) | a preset
                                 of the mode, e.g. kraft (sketch), white-sheet (blueprint);
                                 a colour or gradient is shown behind the model only and
                                 does not change the lighting; in sketch and blueprint it is
                                 the sheet the drawing is on
          --ao-overlay           photo, muted and toon: soft contact shading over the picture
                                 (--ao-distance and --ao-strength apply)
          --transparent          same as --background transparent
          --no-shadows           disable cast shadows and ambient occlusion
          --smoke <path>         render the demo, --scene file or connected scene to .png
                                 or .exr, print timings and exit
          --samples <n>          smoke: samples to render (default 64)
          --size <w>x<h>         smoke: image size (default 1280x720)
          --deltas <k>           pipe smoke: edits to wait for (0 = initial snapshot, default 5)
          --timeout <seconds>    smoke: give up after this long (default 300)
        """;

    public static AppOptions Parse(IReadOnlyList<string> args)
    {
        var o = new AppOptions();
        string? backgroundPreset = null;
        Srgb8? clayArg = null;
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{a} needs a value");
            switch (a)
            {
                case "--demo": o.Demo = true; break;
                case "--lighting":
                    var id = Next();
                    o.Lighting = LightingSource.Available(true, true).Append(LightingSource.Scene).FirstOrDefault(x =>
                        x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"Unknown or unavailable lighting source '{id}'");
                    break;
                case "--scene": o.ScenePath = Next(); break;
                case "--save-scene": o.SaveScenePath = Next(); break;
                case "--preset":
                    var presetId = Next();
                    o.Preset = Presets.All.FirstOrDefault(p => p.Id.Equals(presetId, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"Unknown preset '{presetId}' ({string.Join(" | ", Presets.All.Select(p => p.Id))})");
                    break;
                case "--hour": o.Hour = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--exposure": o.ExposureEv = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--rotation":
                    o.Rotation = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "--transparent": o.Style = o.Style with { Background = Background.Transparent }; break;
                case "--background":
                    var bg = Next();
                    // A preset name depends on the mode, which may come later: resolved below.
                    if (Background.TryParse(bg, out var background)) (o.Style, backgroundPreset) = (o.Style with { Background = background }, null);
                    else backgroundPreset = bg;
                    break;
                case "--ao-overlay": o.Style = o.Style with { AoOverlay = true }; break;
                case "--surface":
                    var surface = Next();
                    o.Style = o.Style with
                    {
                        Surface = RenderStyle.TryEnum(surface, out SurfaceKind kind) ? kind
                            : throw new ArgumentException($"--surface expects material, clay or layer (got '{surface}')"),
                    };
                    break;
                case "--clay-color" or "--clay-colour":
                    var clay = Next();
                    clayArg = Srgb8.TryParse(clay, out var clayColour) ? clayColour
                        : throw new ArgumentException($"--clay-color expects a colour such as #EFEBE4 (got '{clay}')");
                    o.Style = o.Style with { Surface = SurfaceKind.Clay, ClayColor = clayColour };
                    break;
                case "--color-amount" or "--colour-amount":
                    o.Style = o.Style with { ColorAmount = Number(Next(), a, RenderStyle.MinColorAmount, RenderStyle.MaxColorAmount) };
                    break;
                case "--opacity":
                    o.Style = o.Style with { ResinOpacity = Number(Next(), a, RenderStyle.MinResinOpacity, RenderStyle.MaxResinOpacity) };
                    break;
                case "--ao-distance":
                    var aoDistance = Next();
                    o.Style = o.Style with
                    {
                        AoDistance = aoDistance.Equals("auto", StringComparison.OrdinalIgnoreCase) ? 0
                            : Number(aoDistance, a, RenderStyle.MinAoDistance, RenderStyle.MaxAoDistance),
                    };
                    break;
                case "--ao-strength":
                    o.Style = o.Style with { AoStrength = Number(Next(), a, RenderStyle.MinAoStrength, RenderStyle.MaxAoStrength) };
                    break;
                case "--toon-bands":
                    var bands = Number(Next(), a, RenderStyle.MinToonBands, RenderStyle.MaxToonBands);
                    if (bands != Math.Round(bands)) throw new ArgumentException("--toon-bands expects a whole number");
                    o.Style = o.Style with { ToonBands = (int)bands };
                    break;
                case "--toon-light":
                    var light = Next();
                    o.Style = o.Style with
                    {
                        KeyLight = RenderStyle.TryEnum(light, out KeyLight key) ? key
                            : throw new ArgumentException($"--toon-light expects sun or camera (got '{light}')"),
                    };
                    break;
                case "--outline": o.Style = o.Style with { InkOutlines = true }; break;
                case "--line-weight":
                    o.Style = o.Style with { LineWeight = Number(Next(), a, RenderStyle.MinLineWeight, RenderStyle.MaxLineWeight) };
                    break;
                case "--soft-edges": o.Style = o.Style with { SoftEdges = true }; break;
                case "--ground": o.Flags |= RenderFlags.Ground; break;
                case "--no-ground": o.Style = o.Style with { Ground = false }; break;
                case "--no-shadows": o.Flags |= RenderFlags.NoShadows; break;
                case "--mode":
                    var modeName = Next();
                    if (!ViewModes.TryParse(modeName, out var mode))
                        throw new ArgumentException($"Unknown render mode '{modeName}' ({string.Join(" | ", ViewModes.All.Select(m => m.Id().ToLowerInvariant()))})");
                    o.Mode = mode;
                    break;
                case "--core": o.CoreDir = Next(); break;
                case "--pipe": o.Pipe = Next(); break;
                case "--smoke": o.SmokeOutput = Next(); break;
                case "--samples": o.Samples = uint.Parse(Next()); break;
                case "--deltas": o.Deltas = int.Parse(Next()); break;
                case "--timeout": o.TimeoutSeconds = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--size":
                {
                    var parts = Next().Split('x', 'X');
                    if (parts.Length != 2) throw new ArgumentException("--size expects <w>x<h>");
                    o.Width = uint.Parse(parts[0]);
                    o.Height = uint.Parse(parts[1]);
                    break;
                }
                case "--backend": o.Backend = Enum.Parse<RsBackendKind>(Next(), ignoreCase: true); break;
                case "--device": o.Device = ParseDevice(Next()); break;
                case "-h" or "--help" or "/?": o.Help = true; break;
                default: throw new ArgumentException($"unknown argument '{a}'");
            }
        }
        // Resin keeps its colour apart from the clay colour; the mode may come after the colour.
        if (o.Mode == ViewMode.Resin && clayArg is { } resin)
            o.Style = o.Style with { ResinColor = resin, ClayColor = RenderStyle.Default.ClayColor };
        if (backgroundPreset is { } presetName)
            o.Style = o.Style with
            {
                Background = BackgroundPresets.Find(o.Mode, presetName)?.Background
                    ?? throw new ArgumentException($"--background expects scene, transparent, a colour such as #F3EFE7, two colours such as #FFFFFF,#D5DADE or a preset of the mode ({string.Join(" | ", BackgroundPresets.For(o.Mode).Select(p => p.Id))}) (got '{presetName}')"),
            };
        if (o.Samples == 0) throw new ArgumentException("--samples must be at least 1");
        if (o.Deltas < 0) throw new ArgumentException("--deltas must be non-negative");
        if (!double.IsFinite(o.TimeoutSeconds) || o.TimeoutSeconds <= 0 || o.TimeoutSeconds > int.MaxValue / 1000.0)
            throw new ArgumentException("--timeout must be a positive duration within the timer range");
        if (o.Width == 0 || o.Height == 0) throw new ArgumentException("--size must be non-zero");
        if (o.SmokeOutput is { } file && Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".exr"))
            throw new ArgumentException("--smoke expects a .png or .exr path");
        if (o.Lighting == LightingSource.Rhino && o.Pipe == null)
            throw new ArgumentException("Rhino sun requires --pipe");
        if (o.Lighting == LightingSource.Scene && o.ScenePath == null)
            throw new ArgumentException("Scene lighting requires --scene");
        if (o.ScenePath != null && (o.Pipe != null || o.Demo))
            throw new ArgumentException("--scene cannot be combined with --pipe or --demo");
        if (o.ScenePath is { } scene && !Path.GetExtension(scene).Equals(Rhinoscape.App.Scene.SceneFile.Extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--scene expects a .rsscene file");
        if (o.SaveScenePath is { } save && !Path.GetExtension(save).Equals(Rhinoscape.App.Scene.SceneFile.Extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--save-scene expects a .rsscene path");
        if (o.Hour is { } hour && (!double.IsFinite(hour) || hour < Presets.MinHour || hour > Presets.MaxHour))
            throw new ArgumentException($"--hour must be between {Presets.MinHour} and {Presets.MaxHour}");
        if (!double.IsFinite(o.ExposureEv) || Math.Abs(o.ExposureEv) > 5)
            throw new ArgumentException("--exposure must be between -5 and 5");
        if (o.Lighting.Asset != null && o.Backend == RsBackendKind.Reference)
            throw new ArgumentException("Panoramas require Cycles");
        if (!double.IsFinite(o.Rotation) || o.Rotation is < 0 or > 360 || (o.Rotation != 0 && o.Lighting.Asset == null))
            throw new ArgumentException("Use --rotation 0 to 360 with a panorama");
        if (o.Lighting != LightingSource.Local && !o.Mode.UsesLighting())
            throw new ArgumentException("Lighting selection applies to Photo and Resin");
        return o;
    }

    private static double Number(string text, string option, double min, double max)
    {
        if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ||
            !double.IsFinite(v) || v < min || v > max)
            throw new ArgumentException(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0} must be between {1} and {2} (got '{3}')", option, min, max, text));
        return v;
    }

    // Exact names only: Enum.Parse would also accept "42" or "cpu,hip" (= HipRt).
    internal static RsDeviceKind ParseDevice(string value) =>
        Enum.GetNames<RsDeviceKind>().FirstOrDefault(n => n.Equals(value, StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<RsDeviceKind>(name)
            : throw new ArgumentException($"unknown device '{value}' (auto | cpu | hip | hiprt | cuda | optix | oneapi | metal)");
}
