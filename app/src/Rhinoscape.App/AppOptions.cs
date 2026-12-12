using Rhinoscape.App.Interop;

namespace Rhinoscape.App;

/// <summary>Command line: see <see cref="Usage"/>.</summary>
public sealed class AppOptions
{
    public bool Demo { get; set; }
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
          --pipe <name>          connect to the Rhino plugin (phase 2)
          --core <dir>           folder containing rhinoscape_core.dll
          --backend <b>          auto | reference | cycles
          --device <d>           auto | cpu | hip | hiprt | cuda | optix
          --smoke <out.png>      headless: render the demo scene (or, with --pipe,
                                 the Rhino/sim scene), save PNG, print timings, exit
          --samples <n>          smoke: samples to render (default 64)
          --size <w>x<h>         smoke: image size (default 1280x720)
          --deltas <k>           pipe smoke: deltas to apply before the final render (default 5)
          --timeout <seconds>    smoke: give up after this long (default 300)
        """;

    public static AppOptions Parse(IReadOnlyList<string> args)
    {
        var o = new AppOptions();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{a} needs a value");
            switch (a)
            {
                case "--demo": o.Demo = true; break;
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
                case "--device": o.Device = Enum.Parse<RsDeviceKind>(Next(), ignoreCase: true); break;
                case "-h" or "--help" or "/?": o.Help = true; break;
                default: throw new ArgumentException($"unknown argument '{a}'");
            }
        }
        if (o.Samples == 0) throw new ArgumentException("--samples must be at least 1");
        if (o.Width == 0 || o.Height == 0) throw new ArgumentException("--size must be non-zero");
        return o;
    }
}
