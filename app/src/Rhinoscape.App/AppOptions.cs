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

    public bool IsSmoke => SmokeOutput is not null;

    public const string Usage = """
        Rhinoscape.App [options]
          --demo                 open the built-in demo scene (no Rhino needed)
          --mode <mode>          photo | clay | line | paper | muted (default photo)
          --lighting <source>    preset | rhino (pipe only) | cloudy | midday | sunset | dusk | studio | warehouse
          --rotation <degrees>   panorama rotation, 0 to 360
          --pipe <name>          connect to the Rhino plugin
          --core <dir>           folder containing rhinoscape_core.dll
          --backend <b>          auto | reference | cycles
          --device <d>           auto | cpu | hip | hiprt | cuda | optix | oneapi | metal
          --transparent          render with a transparent sky
          --no-shadows           disable cast shadows and ambient occlusion
          --smoke <path>         render the demo or connected scene to .png or .exr,
                                 print timings and exit
          --samples <n>          smoke: samples to render (default 64)
          --size <w>x<h>         smoke: image size (default 1280x720)
          --deltas <k>           pipe smoke: edits to wait for (0 = initial snapshot, default 5)
          --timeout <seconds>    smoke: give up after this long (default 300)
        """;

    public static AppOptions Parse(IReadOnlyList<string> args)
    {
        var o = new AppOptions();
        bool lightingSpecified = false;
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{a} needs a value");
            switch (a)
            {
                case "--demo": o.Demo = true; break;
                case "--lighting":
                    lightingSpecified = true;
                    var id = Next();
                    o.Lighting = LightingSource.Available(true, true).FirstOrDefault(x =>
                        x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"Unknown or unavailable lighting source '{id}'");
                    break;
                case "--rotation":
                    o.Rotation = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "--transparent": o.Flags |= RenderFlags.Transparent; break;
                case "--no-shadows": o.Flags |= RenderFlags.NoShadows; break;
                case "--mode":
                    if (!Enum.TryParse<ViewMode>(Next(), true, out var mode) || !Enum.IsDefined(mode))
                        throw new ArgumentException("Unknown render mode");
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
        if (o.Samples == 0) throw new ArgumentException("--samples must be at least 1");
        if (o.Deltas < 0) throw new ArgumentException("--deltas must be non-negative");
        if (!double.IsFinite(o.TimeoutSeconds) || o.TimeoutSeconds <= 0 || o.TimeoutSeconds > int.MaxValue / 1000.0)
            throw new ArgumentException("--timeout must be a positive duration within the timer range");
        if (o.Width == 0 || o.Height == 0) throw new ArgumentException("--size must be non-zero");
        if (o.SmokeOutput is { } file && Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".exr"))
            throw new ArgumentException("--smoke expects a .png or .exr path");
        if (!lightingSpecified && o.Pipe != null && o.Mode is not (ViewMode.Line or ViewMode.Muted))
            o.Lighting = LightingSource.Rhino;
        if (o.Lighting == LightingSource.Rhino && o.Pipe == null)
            throw new ArgumentException("Rhino sun requires --pipe");
        if (o.Lighting.Asset != null && o.Backend == RsBackendKind.Reference)
            throw new ArgumentException("Panoramas require Cycles");
        if (!double.IsFinite(o.Rotation) || o.Rotation is < 0 or > 360 || (o.Rotation != 0 && o.Lighting.Asset == null))
            throw new ArgumentException("Use --rotation 0 to 360 with a panorama");
        if (o.Lighting != LightingSource.Local && o.Mode is ViewMode.Muted or ViewMode.Line)
            throw new ArgumentException("Lighting selection applies to Photo, Clay and Paper");
        return o;
    }

    // Exact names only: Enum.Parse would also accept "42" or "cpu,hip" (= HipRt).
    internal static RsDeviceKind ParseDevice(string value) =>
        Enum.GetNames<RsDeviceKind>().FirstOrDefault(n => n.Equals(value, StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<RsDeviceKind>(name)
            : throw new ArgumentException($"unknown device '{value}' (auto | cpu | hip | hiprt | cuda | optix | oneapi | metal)");
}
