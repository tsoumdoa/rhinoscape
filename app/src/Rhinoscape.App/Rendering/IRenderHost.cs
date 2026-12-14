using Avalonia.Media;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Rendering;

/// <summary>Render options whose change restarts rendering.</summary>
public sealed record RenderParams(ViewMode Mode, uint MaxSamples, double ResolutionScale,
                                  RenderFlags Flags = RenderFlags.None);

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
