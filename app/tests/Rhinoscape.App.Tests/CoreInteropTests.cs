using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Tests;

/// <summary>Live calls into rhinoscape_core.dll. Skipped when the DLL is not built yet.</summary>
public class CoreInteropTests
{
    private static void RequireCore()
    {
        if (!CoreLibrary.TryLoad())
            Assert.Skip("rhinoscape_core.dll not found: " + CoreLibrary.LastLoadError);
    }

    [Fact]
    public void Api_version_is_0_x_and_reference_backend_exists()
    {
        RequireCore();
        var (major, minor) = CoreSession.ApiVersion;
        Assert.Equal(0, major);
        Assert.True(minor >= 1);
        Assert.True(CoreSession.BackendAvailable(RsBackendKind.Reference));
        var devices = CoreSession.GetDevices(RsBackendKind.Reference);
        Assert.NotEmpty(devices);
        Assert.All(devices, d => Assert.False(string.IsNullOrEmpty(d.Name)));
    }

    [Fact]
    public void Errors_surface_as_CoreException_with_last_error()
    {
        RequireCore();
        using var session = CoreSession.Create(new SessionOptions(RsBackendKind.Reference, RsDeviceKind.Cpu));
        var bad = rs_render_settings.Create(); // width/height 0 is invalid
        var ex = Assert.Throws<CoreException>(() => session.StartRender(bad));
        Assert.Equal(RsStatus.InvalidArg, ex.Status);
        Assert.Equal("rs_render_start", ex.Function);
        Assert.False(string.IsNullOrWhiteSpace(ex.NativeMessage), "rs_last_error text is carried");
    }

    [Fact]
    public async Task Demo_scene_renders_a_non_blank_frame()
    {
        RequireCore();
        using var session = CoreSession.Create(new SessionOptions(RsBackendKind.Reference, RsDeviceKind.Cpu));
        var info = session.GetInfo();
        Assert.Equal(RsBackendKind.Reference, info.Backend);

        var done = new TaskCompletionSource<rs_frame_info>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameAvailable += f => { if (f.samples >= 4 || f.converged != 0) done.TrySetResult(f); };

        var sink = new CoreSceneSink(session);
        var preset = Presets.Default;
        DemoScene.Build(sink, new OrbitCamera().ToCameraData(), preset.Environment(preset.DefaultHour));
        session.SetLook(Presets.ComposeLook(preset, ViewMode.Photo, 0).ToNative());
        sink.Commit(7);

        var s = rs_render_settings.Create();
        s.width = 96; s.height = 64; s.mode = RsMode.Photo; s.max_samples = 4; s.preview_scale = 1; s.ao_distance = 1;
        session.StartRender(s);

        var frame = await done.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal(7ul, frame.scene_revision);
        Assert.Null(session.GetRenderError());

        byte[]? buffer = null;
        Assert.True(session.TryReadDisplay(ref buffer, out int stride, out var shown));
        Assert.Equal(96u, shown.width);
        Assert.Equal(64u, shown.height);
        var stats = Smoke.FrameStats.Compute(buffer, (int)shown.width, (int)shown.height, stride);
        Assert.True(stats.MeanLuma > 1, "frame is not black");
        Assert.True(stats.DistinctSample > 4, "frame is not a single colour");
    }

    [Fact]
    public async Task Dispose_waits_for_concurrent_reads_and_later_reads_throw()
    {
        RequireCore();
        var session = CoreSession.Create(new SessionOptions(RsBackendKind.Reference, RsDeviceKind.Cpu));
        try
        {
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.FrameAvailable += _ => first.TrySetResult();
            var sink = new CoreSceneSink(session);
            var preset = Presets.Default;
            DemoScene.Build(sink, new OrbitCamera().ToCameraData(), preset.Environment(preset.DefaultHour));
            sink.Commit(1);
            var s = rs_render_settings.Create();
            s.width = 64; s.height = 48; s.mode = RsMode.Photo; s.max_samples = 0; s.preview_scale = 1; s.ao_distance = 1;
            session.StartRender(s); // renders until Dispose cancels it
            await first.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

            // Readers on other threads keep reading while the session is disposed:
            // every read either completes on a live session or throws ObjectDisposedException.
            // A busy CI worker may schedule some readers late. Race disposal with
            // active readers only after each has successfully copied a frame.
            const int readerCount = 4;
            int pending = readerCount;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = Enumerable.Range(0, readerCount).Select(i => Task.Factory.StartNew(() =>
            {
                byte[]? buffer = null;
                int reads = 0;
                while (true)
                {
                    try
                    {
                        if (!session.TryReadDisplay(ref buffer, out _, out _)) continue;
                        reads++;
                        if (reads == 1 && Interlocked.Decrement(ref pending) == 0) ready.TrySetResult();
                    }
                    catch (ObjectDisposedException)
                    {
                        return reads;
                    }
                }
            }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            session.Dispose();
            var counts = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.All(counts, c => Assert.True(c > 0));
            Assert.True(session.IsDisposed);
            Assert.Throws<ObjectDisposedException>(() => session.GetRenderError());
        }
        finally
        {
            session.Dispose();
        }
    }
}
