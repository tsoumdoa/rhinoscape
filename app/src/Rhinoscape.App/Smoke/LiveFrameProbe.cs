using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Smoke;

/// <summary>Opt-in Rhino test. Record the actual bitmap delivered to the view model.
/// The Cycles run requires a denoised frame. The CPU preview probe has no denoiser.</summary>
internal static class LiveFrameProbe
{
    private sealed record Commit(long Timestamp, SceneProbe.Summary Scene, CameraData? AppliedCamera,
                                 double? FrustumAspect, long CamerasApplied, EnvironmentData? Light);

    public static SceneProbe Attach(RenderController renderer, string directory)
    {
        var probe = new SceneProbe(renderer.Remote!);
        if (Environment.GetEnvironmentVariable("RS_M0_DIR") != null)
            renderer.BenchmarkViewport = new Avalonia.Size(1280, 720);
        var commits = new ConcurrentDictionary<ulong, Commit>();
        // The sun case compares a fixed model while varying only the environment.
        bool compareLight = Environment.GetEnvironmentVariable("RS_SMOKE_SUN") != "1" &&
                            Environment.GetEnvironmentVariable("RS_SMOKE_LAMPS") != "1";
        float[]? depth = null;
        renderer.Remote!.Committing += (revision, ticks, _) =>
            commits[revision] = new(ticks, probe.Describe(compareLight), renderer.Remote.AppliedCamera,
                                    renderer.Remote.FrustumAspect, renderer.Remote.CamerasApplied, renderer.Remote.AppliedEnvironment);
        bool reference = Environment.GetEnvironmentVariable("RS_SMOKE_REFERENCE") == "1" &&
                         renderer.SessionInfo?.Backend == RsBackendKind.Reference;
        renderer.FrameUpdated += (image, frame) =>
        {
            if ((!reference && frame.denoised == 0) || !commits.TryRemove(frame.scene_revision, out var commit)) return;
            long displayed = Stopwatch.GetTimestamp();
            var info = renderer.Session.GetInfo();
            var prefix = Path.Combine(directory, $"frame-{frame.scene_revision}");
            ((Bitmap)image).Save(prefix + ".png", PngBitmapEncoderOptions.Default);
            // A sky-only render can have noise, grain and vignette. Check actual geometry.
            int hits = 0;
            if (renderer.Session.TryReadPass(RsPass.Depth, ref depth, out var stride, out var channels, out var pass)
                && pass.scene_revision == frame.scene_revision && channels == 1)
                for (int y = 0; y < pass.height; y++)
                    foreach (float z in depth.AsSpan(y * (stride / sizeof(float)), (int)pass.width))
                        if (float.IsFinite(z) && z > 0) hits++;
            // Publish the marker last. Stopwatch ticks are comparable across processes on Windows.
            File.WriteAllText(prefix + ".tmp",
                $"{commit.Timestamp} {displayed} {frame.width}x{frame.height} {frame.samples} {info.Backend} {info.Device} {info.Denoiser} {hits} {info.DeviceName}");
            using var process = Process.GetCurrentProcess();
            File.WriteAllText(prefix + ".json", JsonSerializer.Serialize(new
            {
                process.Id, process.PeakWorkingSet64, commit.Scene, commit.AppliedCamera,
                commit.FrustumAspect, renderer.Remote.FailedCommits, commit.CamerasApplied, commit.Light,
                Lamps = commit.Light?.Lights?.Select(l => new { l.Kind, l.Power, l.Location.X,
                    l.Location.Y, l.Location.Z, l.Color.R, l.Color.G, l.Color.B }),
            }));
            File.AppendAllText(Path.Combine(directory, "cameras.log"),
                $"r{frame.scene_revision} peakWorkingSet={process.PeakWorkingSet64} {commit.AppliedCamera}\n");
            if (Environment.GetEnvironmentVariable("RS_M0_DIR") != null &&
                Environment.GetEnvironmentVariable("RS_SMOKE_DIAGRAM") is "Clay" or "Line" or "Paper" or "Muted" or "Photo")
                _ = ExportDiagrams(renderer, prefix);
            else
                File.Move(prefix + ".tmp", prefix + ".txt");
        };
        return probe;
    }

    private static async Task ExportDiagrams(RenderController renderer, string prefix)
    {
        try
        {
            await renderer.ExportPngAsync(prefix + "-shown.png", ExportSize.Standard[0]);
            await renderer.ExportPngAsync(prefix + "-large.png", ExportSize.Standard[1]);
            if (Environment.GetEnvironmentVariable("RS_SMOKE_DIAGRAM") == "Line")
                await renderer.ExportAsync(prefix + "-passes.exr", ExportSize.Standard[1], true);
            File.Move(prefix + ".tmp", prefix + ".txt");
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("RS_M0_DIR")!, "failure.txt"), ex.ToString());
        }
    }
}
