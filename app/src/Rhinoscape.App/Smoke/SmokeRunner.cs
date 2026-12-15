using System.Diagnostics;
using System.Globalization;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Smoke;

/// <summary>
/// Headless end-to-end check: load the core, build the demo scene through the
/// same sink the UI uses, render to N samples, read the display frame the UI
/// would show, write the export and print timings. Exit codes: 0 ok, 1 failure,
/// 2 core DLL not found, 3 timeout.
/// </summary>
public static class SmokeRunner
{
    public const int ExitOk = 0, ExitFailure = 1, ExitNoCore = 2, ExitTimeout = 3;

    internal static bool WaitFor(CoreSession session, Task completion, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!completion.IsCompleted)
        {
            if (session.GetRenderError() is { } error) throw new InvalidOperationException(error);
            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero) return false;
            completion.Wait(TimeSpan.FromMilliseconds(Math.Min(100, left.TotalMilliseconds)));
        }
        return true;
    }

    internal static void WriteOutput(string path, CoreSession session, rs_frame_info shown, byte[] buffer, int stride)
    {
        if (path.EndsWith(".exr", StringComparison.OrdinalIgnoreCase))
            ExrWriter.Write(path, (int)shown.width, (int)shown.height,
                ExrCapture.Read(session, shown, CancellationToken.None));
        else
            PngWriter.Write(path, buffer, (int)shown.width, (int)shown.height, stride);
    }

    public static int Run(AppOptions o, Stopwatch sinceProcessStart)
    {
        static string Ms(double ms) => ms.ToString("F0", CultureInfo.InvariantCulture) + " ms";
        try
        {
            if (!CoreLibrary.TryLoad())
            {
                Console.Error.WriteLine("smoke: FAILED, core not loaded: " + CoreLibrary.LastLoadError);
                return ExitNoCore;
            }
            var (major, minor) = CoreSession.ApiVersion;
            Console.WriteLine($"smoke: core {CoreLibrary.LoadedPath} (API {major}.{minor})");
            if (major != 0) Console.WriteLine($"smoke: warning, app was built against API 0.x, core reports {major}.{minor}");

            var tCreate = Stopwatch.StartNew();
            using var session = CoreSession.Create(new SessionOptions(o.Backend, o.Device));
            double createMs = tCreate.Elapsed.TotalMilliseconds;
            var info = session.GetInfo();
            Console.WriteLine($"smoke: session {info.Backend} on {info.Device} '{info.DeviceName}', denoise {info.Denoiser} (create {Ms(createMs)})");
            if (info.FallbackReason != null) Console.WriteLine($"smoke: {info.FallbackReason}");

            const ulong revision = 1;
            var firstFrame = new TaskCompletionSource<(rs_frame_info Info, double Ms)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new TaskCompletionSource<(rs_frame_info Info, double Ms)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var renderClock = new Stopwatch();
            session.FrameAvailable += f =>
            {
                if (f.scene_revision != revision) return;
                double t = renderClock.Elapsed.TotalMilliseconds;
                firstFrame.TrySetResult((f, t));
                if (f.samples >= o.Samples || f.converged != 0) done.TrySetResult((f, t));
            };

            var tScene = Stopwatch.StartNew();
            var preset = o.Preset;
            var sink = new CoreSceneSink(session);
            Bounds3? extents = null; // the automatic AO distance follows the model's size
            if (o.Lighting.Asset != null && info.Backend != RsBackendKind.Cycles)
                throw new InvalidOperationException("Panoramas require Cycles.");
            if (o.ScenePath is { } scenePath)
            {
                var tRead = Stopwatch.StartNew();
                var scene = SceneFile.Read(scenePath);
                extents = scene.Bounds();
                Console.WriteLine($"smoke: read {Path.GetFullPath(scenePath)} in {Ms(tRead.Elapsed.TotalMilliseconds)}: " +
                    $"{scene.Instances.Count} instances, {scene.Meshes.Count} meshes, {scene.TriangleCount} mesh triangles " +
                    $"({scene.InstancedTriangleCount} instanced), {scene.Materials.Count} materials, {scene.Layers.Count} layers, " +
                    $"{scene.Environment?.Lights?.Length ?? 0} lamps");
                var sky = o.Lighting == LightingSource.Scene
                    ? scene.Environment ?? throw new InvalidOperationException("The scene file has no lighting.")
                    : o.Lighting.Resolve(preset, o.PresetHour, o.Rotation);
                SceneFile.Replay(scene, sink, camera: false);
                sink.SetEnvironment(SceneFile.WithDocumentLighting(sky, scene.Environment));
                // As in the app's preview: widen the view until the source viewport's frame fits the image.
                var camera = SceneFile.StartCamera(scene, new OrbitCamera().ToCameraData(), (double)o.Width / o.Height);
                double overscan = ViewCamera.Overscan(scene.Aspect, (double)o.Width / o.Height);
                if (scene.Camera is null) Console.WriteLine("smoke: the scene has no camera; framing the whole model");
                if (overscan != 1)
                    Console.WriteLine($"smoke: viewport aspect {scene.FrustumAspect:F3} is wider than the image; widening the view {overscan:F3}x");
                sink.SetCamera(ViewCamera.Widen(camera, overscan));
                if (o.SaveScenePath is { } copy) SceneFile.WriteAtomic(copy, scene);
            }
            else
            {
                var recorder = new SceneRecorder(sink);
                DemoScene.Build(recorder, new OrbitCamera().ToCameraData(), o.Lighting.Resolve(preset, o.PresetHour, o.Rotation));
                recorder.Commit(revision);
                if (o.SaveScenePath is { } save)
                {
                    SceneFile.WriteAtomic(save, recorder.Snapshot());
                    Console.WriteLine($"smoke: saved the demo scene to {Path.GetFullPath(save)}");
                }
            }
            // The same composition as the Look panel (MainViewModel.PushLook / PushRenderOptions).
            session.SetLook(o.Style.ComposeLook(preset, o.Mode, o.ExposureEv).ToNativeLook());
            if (o.ScenePath != null) sink.Commit(revision);
            double sceneMs = tScene.Elapsed.TotalMilliseconds;
            Console.WriteLine(o.ScenePath != null
                ? $"smoke: scene staged+committed in {Ms(sceneMs)} (mode {o.Mode}, lighting {o.Lighting.Id}, preset {preset.Id} at {o.PresetHour:0.##} h, exposure {o.ExposureEv:+0.##;-0.##;0} EV)"
                : $"smoke: demo scene {DemoScene.InstanceCount} instances staged+committed in {Ms(sceneMs)} (mode {o.Mode})");
            if (o.Style.ToStyleString() is { Length: > 0 } style) Console.WriteLine($"smoke: style {style}");

            var settings = rs_render_settings.Create();
            settings.width = o.Width;
            settings.height = o.Height;
            o.Style.ToRenderParams(o.Mode, o.Samples, 1, o.Flags, extents).Fill(ref settings);
            if (o.Mode == ViewMode.Ao) Console.WriteLine($"smoke: ao distance {settings.ao_distance:0.###} m");
            settings.max_samples = o.Samples;
            settings.preview_scale = 1f;
            renderClock.Start();
            session.StartRender(settings);

            var timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
            if (!WaitFor(session, done.Task, timeout))
            {
                var last = session.LatestFrame;
                Console.Error.WriteLine($"smoke: TIMEOUT after {o.TimeoutSeconds}s; first frame: {(firstFrame.Task.IsCompleted ? Ms(firstFrame.Task.Result.Ms) : "never")}, last samples {last.samples}");
                return ExitTimeout;
            }
            var (first, firstMs) = firstFrame.Task.Result;
            var (final, finalMs) = done.Task.Result;

            byte[]? buffer = null;
            if (!session.TryReadDisplay(ref buffer, out int stride, out var shown))
            {
                Console.Error.WriteLine("smoke: FAILED, rs_frame_read_display returned no frame after completion");
                return ExitFailure;
            }
            if (shown.width == 0 || shown.height == 0)
            {
                Console.Error.WriteLine("smoke: FAILED, display frame is empty");
                return ExitFailure;
            }
            var stats = FrameStats.Compute(buffer, (int)shown.width, (int)shown.height, stride);
            WriteOutput(o.SmokeOutput!, session, shown, buffer!, stride);
            var outPath = Path.GetFullPath(o.SmokeOutput!);

            Console.WriteLine($"smoke: first frame {Ms(firstMs)} after render start ({first.samples} spp, {first.width}x{first.height}, core elapsed {Ms(first.elapsed_ms)})");
            Console.WriteLine($"smoke: {final.samples} spp after {Ms(finalMs)} (core elapsed {Ms(final.elapsed_ms)}, denoised {final.denoised != 0}, converged {final.converged != 0})");
            Console.WriteLine($"smoke: process start to first frame {Ms(firstMs + (sinceProcessStart.Elapsed.TotalMilliseconds - renderClock.Elapsed.TotalMilliseconds))}");
            Console.WriteLine($"smoke: wrote {outPath} ({shown.width}x{shown.height}, {shown.samples} spp, mean luma {stats.MeanLuma:F1}/255, {stats.DistinctSample} distinct colours sampled)");

            if (stats.MeanLuma < 1 || stats.DistinctSample < 4)
            {
                Console.Error.WriteLine("smoke: FAILED, image looks blank (all black or a single colour)");
                return ExitFailure;
            }
            Console.WriteLine("smoke: OK");
            return ExitOk;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("smoke: FAILED: " + ex);
            return ExitFailure;
        }
    }
}

/// <summary>Cheap sanity statistics so the smoke test catches blank frames.</summary>
public readonly record struct FrameStats(double MeanLuma, int DistinctSample)
{
    public static FrameStats Compute(ReadOnlySpan<byte> rgba, int width, int height, int stride)
    {
        double sum = 0;
        long n = 0;
        var distinct = new HashSet<int>();
        int step = Math.Max(1, Math.Min(width, height) / 64);
        for (int y = 0; y < height; y += step)
        for (int x = 0; x < width; x += step)
        {
            int i = y * stride + x * 4;
            byte r = rgba[i], g = rgba[i + 1], b = rgba[i + 2];
            sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
            n++;
            if (distinct.Count < 4096) distinct.Add(r << 16 | g << 8 | b);
        }
        return new FrameStats(n == 0 ? 0 : sum / n, distinct.Count);
    }
}
