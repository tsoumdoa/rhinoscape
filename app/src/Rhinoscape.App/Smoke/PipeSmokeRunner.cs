using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.Sync;
using Rhinoscape.Protocol;

namespace Rhinoscape.App.Smoke;

/// <summary>
/// Headless protocol check: <c>--pipe X --smoke out.png --samples N --deltas K</c>.
/// Connects to the plugin (or tools/sim), renders continuously while snapshots
/// and deltas arrive, and measures connect → first frame and, per commit,
/// commit → first frame carrying that revision. After K deltas it says Goodbye,
/// waits for that live render to reach N samples, exports a PNG and exits.
/// Exit codes as <see cref="SmokeRunner"/>.
/// </summary>
public static class PipeSmokeRunner
{
    private sealed record Pending(long Timestamp, bool Snapshot);

    public static int Run(AppOptions o, Stopwatch sinceProcessStart)
    {
        static string Ms(double ms) => ms.ToString("F0", CultureInfo.InvariantCulture) + " ms";
        static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        SceneClient? client = null;
        try
        {
            if (!CoreLibrary.TryLoad())
            {
                Console.Error.WriteLine("smoke: FAILED, core not loaded: " + CoreLibrary.LastLoadError);
                return SmokeRunner.ExitNoCore;
            }
            using var session = CoreSession.Create(new SessionOptions(o.Backend, o.Device));
            var info = session.GetInfo();
            Console.WriteLine($"smoke: session {info.Backend} on {info.Device} '{info.DeviceName}', denoise {info.Denoiser}");

            if (o.Lighting.Asset != null && info.Backend != RsBackendKind.Cycles)
                throw new InvalidOperationException("Panoramas require Cycles.");
            var preset = o.Preset;
            var recorder = new SceneRecorder(new CoreSceneSink(session));
            var remote = new ProtocolSceneSink(recorder)
            {
                EnvironmentProvider = () => o.Lighting.Resolve(preset, o.PresetHour, o.Rotation),
                FollowRhinoSun = o.Lighting == LightingSource.Rhino,
            };
            var saver = o.SaveScenePath is { } savePath
                ? SceneCapture.Attach(remote, recorder, savePath, s => Console.WriteLine("smoke: " + s))
                : null;
            session.SetLook(Presets.ComposeLook(preset, o.Mode, o.ExposureEv).ToNative());

            // ---- measurement state (written from pipe and render threads) ----
            var pending = new ConcurrentDictionary<ulong, Pending>();
            var deltaLatencies = new ConcurrentBag<double>();
            var snapshotLatencies = new ConcurrentBag<double>();
            long connectedAt = 0, firstSceneFrameAt = 0;
            int deltas = 0, snapshots = 0, snapshotRequests = 0, sessions = 0;
            ulong lastRevision = 0;
            var enoughDeltas = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            remote.Committing += (rev, ts, snap) => pending[rev] = new Pending(ts, snap);
            session.FrameAvailable += f =>
            {
                long now = Stopwatch.GetTimestamp();
                // Revision 0 is the empty scene rendered before the first snapshot.
                if (f.scene_revision > 0) Interlocked.CompareExchange(ref firstSceneFrameAt, now, 0);
                if (!pending.TryRemove(f.scene_revision, out var p)) return;
                (p.Snapshot ? snapshotLatencies : deltaLatencies).Add(ToMs(now - p.Timestamp));
            };

            client = new SceneClient(o.Pipe!, remote, new SceneClientOptions { AppVersion = "rhinoscape-smoke" });
            client.Connected += w =>
            {
                Interlocked.Increment(ref sessions);
                Interlocked.CompareExchange(ref connectedAt, Stopwatch.GetTimestamp(), 0);
                Console.WriteLine($"smoke: connected to '{w.DocumentName}' (Rhino {w.RhinoVersion}, session {w.SessionId})");
            };
            client.Disconnected += d => Console.WriteLine($"smoke: disconnected: {d}");
            client.SnapshotRequested += (reason, code) =>
            {
                Interlocked.Increment(ref snapshotRequests);
                Console.WriteLine($"smoke: requested snapshot ({code}): {reason}");
            };
            client.Committed += (rev, snap) =>
            {
                Volatile.Write(ref lastRevision, rev);
                if (snap)
                {
                    Interlocked.Increment(ref snapshots);
                    Console.WriteLine($"smoke: snapshot r{rev} applied ({remote.InstancesSet} instance sets so far)");
                    if (o.Deltas == 0) enoughDeltas.TrySetResult();
                }
                else if (Interlocked.Increment(ref deltas) >= o.Deltas) enoughDeltas.TrySetResult();
            };

            // Render from the start (an empty scene until the snapshot lands), so each
            // commit's latency is measured on a live progressive render as in the UI.
            var settings = rs_render_settings.Create();
            settings.width = o.Width; settings.height = o.Height; settings.mode = (RsMode)o.Mode;
            settings.flags = o.Flags;
            settings.max_samples = o.Samples; settings.preview_scale = 1f; settings.ao_distance = 1f;
            session.StartRender(settings);

            Console.WriteLine($"smoke: connecting to pipe '{o.Pipe}', waiting for {o.Deltas} deltas");
            client.Start();
            if (!SmokeRunner.WaitFor(session, enoughDeltas.Task, TimeSpan.FromSeconds(o.TimeoutSeconds)))
            {
                Console.Error.WriteLine($"smoke: TIMEOUT waiting for deltas: state {client.State}, {deltas}/{o.Deltas} deltas, {snapshots} snapshots");
                return SmokeRunner.ExitTimeout;
            }
            if (!client.StopAsync("smoke done").Wait(TimeSpan.FromSeconds(5)))
            {
                Console.Error.WriteLine("smoke: TIMEOUT stopping the pipe");
                return SmokeRunner.ExitTimeout;
            }

            // A separate render would mask a broken live update. A small scene
            // may already have converged while we were closing the connection.
            ulong finalRev = Volatile.Read(ref lastRevision);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool Complete(rs_frame_info f) => f.scene_revision == finalRev && (f.samples >= o.Samples || f.converged != 0);
            void Observe(rs_frame_info f) { if (Complete(f)) done.TrySetResult(); }
            session.FrameAvailable += Observe;
            Observe(session.LatestFrame);
            if (!SmokeRunner.WaitFor(session, done.Task, TimeSpan.FromSeconds(o.TimeoutSeconds)))
            {
                Console.Error.WriteLine($"smoke: TIMEOUT rendering the final frame (last {session.LatestFrame.samples} spp)");
                return SmokeRunner.ExitTimeout;
            }
            byte[]? buffer = null;
            if (!session.TryReadDisplay(ref buffer, out int stride, out var shown) || !Complete(shown))
            {
                Console.Error.WriteLine("smoke: FAILED, no display frame");
                return SmokeRunner.ExitFailure;
            }
            var stats = FrameStats.Compute(buffer, (int)shown.width, (int)shown.height, stride);
            SmokeRunner.WriteOutput(o.SmokeOutput!, session, shown, buffer!, stride);
            if (saver != null && !saver.Flush(TimeSpan.FromSeconds(o.TimeoutSeconds)))
            {
                Console.Error.WriteLine($"smoke: TIMEOUT saving {saver.Path}");
                return SmokeRunner.ExitTimeout;
            }

            // ---- report ----
            Console.WriteLine($"smoke: connect (Welcome) -> first frame of Rhino's scene {(firstSceneFrameAt > 0 && connectedAt > 0 ? Ms(ToMs(firstSceneFrameAt - connectedAt)) : "n/a")}");
            Console.WriteLine($"smoke: snapshots {snapshots} (requested by app {snapshotRequests}), sessions {sessions}, deltas {deltas}, failed commits {remote.FailedCommits}");
            Console.WriteLine("smoke: snapshot commit -> first frame: " + Describe(snapshotLatencies));
            Console.WriteLine("smoke: delta commit -> first frame:    " + Describe(deltaLatencies));
            int unframed = snapshots + deltas - snapshotLatencies.Count - deltaLatencies.Count;
            if (unframed > 0)
                Console.WriteLine($"smoke: note: {unframed} commit(s) got no frame of their own (superseded by the next commit within one sample, or the render had converged)");
            Console.WriteLine($"smoke: final live r{finalRev}: {shown.samples} spp in {Ms(shown.elapsed_ms)} at {shown.width}x{shown.height}, denoised {shown.denoised != 0}");
            Console.WriteLine($"smoke: wrote {Path.GetFullPath(o.SmokeOutput!)} (mean luma {stats.MeanLuma:F1}/255, {stats.DistinctSample} distinct colours sampled)");
            if (stats.MeanLuma < 1 || stats.DistinctSample < 4)
            {
                Console.Error.WriteLine("smoke: FAILED, image looks blank");
                return SmokeRunner.ExitFailure;
            }
            Console.WriteLine("smoke: OK");
            return SmokeRunner.ExitOk;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("smoke: FAILED: " + ex);
            return SmokeRunner.ExitFailure;
        }
        finally
        {
            client?.Dispose();
        }
    }

    /// <summary>"n=…, min …, median …, p95 …" in milliseconds.</summary>
    public static string Describe(IEnumerable<double> samples)
    {
        var s = samples.OrderBy(x => x).ToArray();
        if (s.Length == 0) return "n=0";
        static string F(double v) => v.ToString("F0", CultureInfo.InvariantCulture);
        return $"n={s.Length}, min {F(s[0])} ms, median {F(Percentile(s, 0.5))} ms, p95 {F(Percentile(s, 0.95))} ms, max {F(s[^1])} ms";
    }

    /// <summary>Nearest-rank percentile of a sorted array.</summary>
    public static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return double.NaN;
        int rank = (int)Math.Ceiling(p * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }
}
