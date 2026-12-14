using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.ViewModels;

namespace Rhinoscape.App.Smoke;

/// <summary>Opt-in Rhino test. Record the actual bitmap delivered to the view model.
/// The script waits for a denoised frame before performing the next edit.</summary>
internal static class LiveFrameProbe
{
    private sealed record Commit(long Timestamp, SceneProbe.Summary Scene, CameraData? AppliedCamera,
                                 double? FrustumAspect, long CamerasApplied, EnvironmentData? Light);

    public static SceneProbe Attach(RenderController renderer, MainViewModel vm, string directory)
    {
        var probe = new SceneProbe(renderer.Remote!);
        if (Environment.GetEnvironmentVariable("RS_M0_DIR") != null)
            renderer.BenchmarkViewport = new Avalonia.Size(1280, 720);
        var commits = new ConcurrentDictionary<ulong, Commit>();
        // The sun case compares a fixed model while varying only the environment.
        bool compareLight = Environment.GetEnvironmentVariable("RS_SMOKE_SUN") != "1" &&
                            Environment.GetEnvironmentVariable("RS_SMOKE_LAMPS") != "1";
        float[]? depth = null;
        bool checkedExport = false;
        renderer.Remote!.Committing += (revision, ticks, _) =>
            commits[revision] = new(ticks, probe.Describe(compareLight), renderer.Remote.AppliedCamera,
                                    renderer.Remote.FrustumAspect, renderer.Remote.CamerasApplied, renderer.Remote.AppliedEnvironment);
        renderer.FrameUpdated += (image, frame) =>
        {
            if (frame.denoised == 0 || !commits.TryRemove(frame.scene_revision, out var commit)) return;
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
            if (Environment.GetEnvironmentVariable("RS_M0_CASE") == "motion" &&
                Environment.GetEnvironmentVariable("RS_M0_DIR") is { } motionRoot)
            {
                File.Move(prefix + ".tmp", prefix + ".txt");
                _ = MeasureMotion(renderer, vm, motionRoot);
            }
            else if (!checkedExport && Environment.GetEnvironmentVariable("RS_M0_DIR") is { } root &&
                Environment.GetEnvironmentVariable("RS_M0_CASE") is "stress" or "locked" &&
                Path.GetFileName(directory) is "exterior" or "locked")
            {
                checkedExport = true;
                _ = CheckExport(renderer, vm, root, prefix, Path.GetFileName(directory) == "locked");
            }
            else if (Environment.GetEnvironmentVariable("RS_M0_DIR") != null &&
                ViewModes.TryParse(Environment.GetEnvironmentVariable("RS_SMOKE_DIAGRAM"), out _))
                _ = ExportDiagrams(renderer, vm, prefix);
            else
                File.Move(prefix + ".tmp", prefix + ".txt");
        };
        return probe;
    }

    // Drive the Free camera for five seconds and time bitmap deliveries.
    private static async Task MeasureMotion(RenderController renderer, MainViewModel vm, string root)
    {
        var watch = new Stopwatch();
        var frames = new List<long>();
        long stop = 0, settled = 0;
        uint width = 0;
        CameraData? final = null;
        void Observe(Avalonia.Media.IImage _, rs_frame_info frame)
        {
            if (stop == 0 && frame.samples == 0)
            {
                width = frame.width;
                frames.Add(watch.ElapsedMilliseconds);
            }
            if (stop != 0 && frame.width == 1280 && frame.height == 720 && frame.denoised != 0 &&
                renderer.Remote!.AppliedCamera == final && settled == 0)
                settled = watch.ElapsedMilliseconds;
        }
        try
        {
            await Task.Delay(250);
            vm.FollowRhino = false;
            var initial = renderer.Camera;
            renderer.FrameUpdated += Observe;
            watch.Start();
            int inputs = 0;
            double last = 0;
            while (watch.ElapsedMilliseconds < 5000)
            {
                double now = watch.Elapsed.TotalSeconds;
                vm.Move(0, 1, 0, now - last);
                last = now;
                inputs++;
                await Task.Delay(16);
            }
            final = renderer.Camera;
            stop = watch.ElapsedMilliseconds;
            if (final == initial || frames.Count == 0) throw new Exception("No movement preview.");
            while (settled == 0)
            {
                if (watch.ElapsedMilliseconds - stop > 15000) throw new TimeoutException("No full-size preview.");
                await Task.Delay(20);
            }
            File.WriteAllText(Path.Combine(root, "motion.json"), JsonSerializer.Serialize(new
            {
                inputs, frames = frames.Count, width, firstMs = frames[0], durationMs = stop,
                fps = Math.Round(1000.0 * frames.Count / stop, 2), settleMs = settled - stop,
            }));
            File.WriteAllText(Path.Combine(root, "motion.ok"), "ok");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(root, "failure.txt"), ex.ToString()); }
        finally { renderer.FrameUpdated -= Observe; }
    }

    private static async Task CheckExport(RenderController renderer, MainViewModel vm, string root, string prefix, bool locked)
    {
        try
        {
            var remote = renderer.Remote!;
            var original = remote.AppliedCamera;
            if (locked) vm.CameraLocked = true;
            var watch = Stopwatch.StartNew();
            var export = renderer.ExportPngAsync(prefix + "-large.png", ExportSize.Standard[1]);
            // Release Rhino only after the export starts.
            if (locked) File.Move(prefix + ".tmp", prefix + ".txt");
            await export;
            File.WriteAllText(Path.Combine(root, "export-ms"), watch.ElapsedMilliseconds.ToString());
            if (!locked)
            {
                File.Move(prefix + ".tmp", prefix + ".txt");
                return;
            }
            if (original != remote.AppliedCamera || original == remote.LatestRemoteCamera)
                throw new Exception("Expected navigation with a frozen render camera during export.");
            var path = prefix + "-existing.png";
            File.WriteAllText(path, "previous");
            var second = renderer.ExportPngAsync(path, ExportSize.Standard[1]);
            File.WriteAllText(Path.Combine(root, "navigation.ok"), "ok");
            try
            {
                await second;
                throw new Exception("Geometry change did not cancel the export.");
            }
            catch (OperationCanceledException) when (File.ReadAllText(path) == "previous")
            {
                File.WriteAllText(Path.Combine(root, "cancellation.ok"), "ok");
            }

            // Wait for the staged geometry edit to reach the preview before navigating.
            var wait = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(root, "moved.ok")))
            {
                if (wait.Elapsed > TimeSpan.FromSeconds(40)) throw new TimeoutException("Waiting for the geometry edit.");
                await Task.Delay(30);
            }
            vm.CameraLocked = false;
            vm.FollowRhino = false;
            vm.WalkMode = true;
            var walkStart = vm.Camera!;
            vm.Move(1, 0, 0, .5);
            vm.Pitch = -12;
            vm.FieldOfView = 60;
            var size = new ExportSize("probe", 640, 360);
            await renderer.ExportPngAsync(prefix + "-free.png", size);
            var local = remote.AppliedCamera!;
            if (original == null || Math.Abs((local.Eye - walkStart.Eye).Length - 1) > 1e-6 ||
                local.Eye.Z != walkStart.Eye.Z || Math.Abs(ViewCamera.Pitch(local) + 12) > 1e-6 || local.FovYDeg != 60)
                throw new Exception("The free view did not apply the requested walk, pitch and lens.");
            vm.FollowRhino = true;
            await renderer.ExportPngAsync(prefix + "-sync.png", size);
            if (remote.AppliedCamera != remote.LatestRemoteCamera || remote.AppliedCamera == original ||
                vm.DenoiseDevice != renderer.SessionInfo.Denoiser.ToString() ||
                !vm.RenderDevice.Contains(renderer.SessionInfo.DeviceName))
                throw new Exception("Rejoining Rhino did not restore the latest view or device information.");
            File.WriteAllText(Path.Combine(root, "resync.ok"), "ok");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(root, "failure.txt"), ex.ToString()); }
    }

    private static async Task ExportDiagrams(RenderController renderer, MainViewModel vm, string prefix)
    {
        try
        {
            await renderer.ExportPngAsync(prefix + "-shown.png", ExportSize.Standard[0]);
            await renderer.ExportPngAsync(prefix + "-large.png", ExportSize.Standard[1]);
            if (Environment.GetEnvironmentVariable("RS_SMOKE_DIAGRAM") == "Line")
                await renderer.ExportAsync(prefix + "-passes.exr", ExportSize.Standard[1], true);
            if (Environment.GetEnvironmentVariable("RS_M0_PRINT") == "1")
            {
                await renderer.ExportPngAsync(prefix + "-print.png", ExportSize.Standard[3]);
                if (Environment.GetEnvironmentVariable("RS_SMOKE_DIAGRAM") == "Line")
                {
                    foreach (var (weight, label) in new[] { (.5f, "thin"), (2f, "bold") })
                    {
                        renderer.SetLook((vm.CurrentStyle with { LineWeight = weight }).ComposeLook(Presets.Default, ViewMode.Line, 0));
                        await renderer.ExportPngAsync(prefix + "-" + label + ".png", ExportSize.Standard[1]);
                    }
                }
            }
            File.Move(prefix + ".tmp", prefix + ".txt");
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("RS_M0_DIR")!, "failure.txt"), ex.ToString());
        }
    }
}
