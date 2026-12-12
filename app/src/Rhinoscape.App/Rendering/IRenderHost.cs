using Avalonia.Media;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Rendering;

/// <summary>Render options whose change restarts rendering.</summary>
public sealed record RenderParams(ViewMode Mode, uint MaxSamples, double ResolutionScale);

public enum NavigateKind { Orbit, Pan, Zoom }

/// <summary>Export resolution choice; Width/Height 0 means "the frame as shown".</summary>
public sealed record ExportSize(string Label, uint Width, uint Height)
{
    public bool IsCurrentFrame => Width == 0 || Height == 0;
    public override string ToString() => Label;

    public static IReadOnlyList<ExportSize> Standard { get; } =
    [
        new("As shown", 0, 0),
        new("1920 × 1080", 1920, 1080),
        new("2560 × 1440", 2560, 1440),
        new("3840 × 2160", 3840, 2160),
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
    void SetEnvironment(EnvironmentData environment);

    /// <summary>Look changes never restart rendering.</summary>
    void SetLook(LookData look);

    void SetRenderOptions(RenderParams options);

    void SetViewportSize(double width, double height);

    void Navigate(NavigateKind kind, double dx, double dy, double viewHeight);

    /// <summary>Connected: freeze the camera (geometry keeps updating). Demo: no-op.</summary>
    void SetCameraLocked(bool locked);

    Task<string> ExportPngAsync(string path, ExportSize size, IProgress<string>? progress = null);
}
