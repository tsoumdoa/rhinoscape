using Avalonia.Media;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Rendering;

/// <summary>
/// Render options whose change restarts rendering. Build them with
/// <see cref="RenderStyle.ToRenderParams"/>, which leaves values a mode does not use at their
/// defaults so that changing those never restarts the render.
/// </summary>
public sealed record RenderParams(ViewMode Mode, uint MaxSamples, double ResolutionScale,
                                  RenderFlags Flags = RenderFlags.None)
{
    /// <summary>Photo, AO and Toon: material, clay or layer colour.</summary>
    public SurfaceKind Surface { get; init; } = SurfaceKind.Material;
    /// <summary>Linear clay colour; black = the core's default.</summary>
    public Rgb ClayColor { get; init; }
    /// <summary>Occlusion distance in metres (AO, and the AO fill of Line).</summary>
    public float AoDistance { get; init; } = 1f;
    public float AoStrength { get; init; } = 1f;
    public uint ToonBands { get; init; } = 3;
    public KeyLight KeyLight { get; init; } = KeyLight.Sun;
    /// <summary>AO and Toon with material or layer: how strongly that colour shows over the clay colour, 0..1.</summary>
    public float ColorAmount { get; init; } = 1f;
    /// <summary>Resin: how solid the resin is, 0..1 (low is clear jelly, 1 solid plastic).</summary>
    public float ResinOpacity { get; init; } = 1f;

    /// <summary>Copies everything except size and samples into the core settings.</summary>
    public unsafe void Fill(ref rs_render_settings s)
    {
        s.mode = (RsMode)(int)Mode;
        s.flags = Flags;
        s.ao_distance = AoDistance;
        s.surface = (uint)Surface;
        s.clay_color[0] = ClayColor.R;
        s.clay_color[1] = ClayColor.G;
        s.clay_color[2] = ClayColor.B;
        s.ao_strength = AoStrength;
        s.toon_bands = ToonBands;
        s.toon_light = (uint)KeyLight;
        s.edge_radius = 0f; // the core's default rounding
        s.color_amount = ColorAmount;
        s.resin_opacity = ResinOpacity;
    }
}

public enum NavigateKind { Orbit, Pan, Zoom, Look }

/// <summary>Export resolution choice; Width/Height 0 means "the frame as shown".</summary>
public sealed record ExportSize(string Label, uint Width, uint Height)
{
    public bool IsCurrentFrame => Width == 0 || Height == 0;
    internal ExportSize Fit(double? aspect)
    {
        if (aspect is not > 0 || !double.IsFinite(aspect.Value)) return this;
        double height = Math.Round(Width / aspect.Value);
        if (height is < 16 or > 16384)
            throw new InvalidOperationException("View proportions exceed the export size limit. Resize the view or choose a smaller width.");
        return this with { Height = (uint)height };
    }
    public override string ToString() => Label;

    public static IReadOnlyList<ExportSize> Standard { get; } =
    [
        new("As shown", 0, 0),
        new("1920 px wide", 1920, 1080),
        new("2560 px wide", 2560, 1440),
        new("3840 px wide", 3840, 2160),
    ];
}

/// <summary>What the view model drives. Implemented by RenderController; faked in tests.</summary>
public interface IRenderHost
{
    /// <summary>Raised on the UI thread when a new frame is on screen.</summary>
    event Action<IImage, rs_frame_info>? FrameUpdated;

    /// <summary>Null when no core is loaded.</summary>
    SessionInfo? SessionInfo { get; }

    /// <summary>Environment changes restart rendering (they are scene edits, committed with a new revision).</summary>
    void SetEnvironment(EnvironmentData environment, bool followRhinoSun = false);

    /// <summary>Look changes never restart rendering.</summary>
    void SetLook(LookData look);

    void SetRenderOptions(RenderParams options);

    void SetViewportSize(double width, double height);

    CameraData? Camera { get; }
    bool MatchRhinoView() => false;
    double Aspect => 1;

    /// <summary>Rhino's viewport shape, when known. The view fills its pane and
    /// marks this frame inside it.</summary>
    double? FrameAspect => null;
    double? GroundHeight(Vec3 eye) => null;
    Bounds3? Extents => null;
    Bounds3? Pick(double x, double y) => null;
    void SetLocalCamera(CameraData camera);
    void Navigate(NavigateKind kind, double dx, double dy, double viewHeight);

    /// <summary>Connected: freeze the camera (geometry keeps updating). Demo: no-op.</summary>
    void SetCameraLocked(bool locked);

    Task<string> ExportAsync(string path, ExportSize size, bool exr, IProgress<string>? progress = null,
                             CancellationToken cancellationToken = default);
}
