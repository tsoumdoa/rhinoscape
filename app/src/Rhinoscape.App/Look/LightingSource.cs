using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Look;

/// <summary>Only bundled panoramas can be selected. Paths from a remote scene are never opened.</summary>
public sealed class LightingSource
{
    private LightingSource(string id, string label, string? asset = null) => (Id, Label, Asset) = (id, label, asset);
    public string Id { get; }
    public string Label { get; }
    public string? Asset { get; }

    public static readonly LightingSource Local = new("preset", "Preset lighting");
    public static readonly LightingSource Rhino = new("rhino", "Rhino sun");

    /// <summary>The lighting saved in a scene file (<c>--lighting scene</c>). Use <see cref="ForScene"/> for the loaded one.</summary>
    public static readonly LightingSource Scene = new("scene", "Scene lighting");

    private EnvironmentData? _scene;

    /// <summary>The saved lighting of a loaded scene file.</summary>
    public static LightingSource ForScene(EnvironmentData environment) => new(Scene.Id, Scene.Label) { _scene = environment };

    public bool IsScene => Id == Scene.Id;
    public static IReadOnlyList<LightingSource> Panoramas { get; } =
    [
        new("cloudy", "Overcast sky", "kloofendal_overcast_puresky"),
        new("midday", "Midday clouds", "kloofendal_48d_partly_cloudy_puresky"),
        new("sunset", "Venice sunset", "venice_sunset"),
        new("dusk", "Dusk sky", "qwantani_dusk_2_puresky"),
        new("studio", "Soft studio", "studio_small_09"),
        new("warehouse", "Warehouse", "empty_warehouse_01"),
    ];

    public string? PathOnDisk => Asset == null ? null : Path.Combine(AppContext.BaseDirectory, "Environments", Asset + ".hdr");

    public static IEnumerable<LightingSource> Available(bool connected, bool cycles)
    {
        yield return Local;
        if (connected) yield return Rhino;
        if (cycles)
            foreach (var source in Panoramas)
                if (File.Exists(source.PathOnDisk)) yield return source;
    }

    public EnvironmentData Resolve(Preset preset, double hour, double rotation)
    {
        if (_scene != null) return _scene;
        if (this == Local || this == Scene) return preset.Environment(hour);
        if (this == Rhino) return Presets.Default.Environment(Presets.Default.DefaultHour);
        return new(EnvironmentKind.Hdri, new Rgb(1, 1, 1), 1, Vec3.UnitZ, 0,
            HdriPath: PathOnDisk, HdriRotationDeg: (float)rotation);
    }

    public override string ToString() => Label;
}
