using System.Buffers.Binary;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Tests;

public sealed class ExportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rs-export-").FullName;
    private string Output => Path.Combine(_dir, "image.png");
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Failed_write_preserves_previous_file_and_removes_temp()
    {
        File.WriteAllText(Output, "previous");
        Assert.Throws<ArgumentException>(() => PngWriter.Write(Output, [1], 2, 2, 8, TestContext.Current.CancellationToken));
        Assert.Equal("previous", File.ReadAllText(Output));
        Assert.Single(Directory.GetFiles(_dir));
    }

    private static RenderController Connected()
    {
        if (!CoreLibrary.TryLoad()) Assert.Skip(CoreLibrary.LastLoadError!);
        var host = RenderController.CreateConnected(CoreSession.Create(new(RsBackendKind.Reference, RsDeviceKind.Cpu)));
        host.SetRenderOptions(new RenderParams(ViewMode.Line, 1, 1));
        var sink = host.Remote!;
        sink.Clear();
        sink.SetCamera(new P.CameraMessage { Eye = new(0, -5, 2), Target = new(0, 0, 0),
            Up = new(0, 0, 1), FrustumAspect = 1.5, FovYDeg = 45 });
        sink.Commit(8);
        return host;
    }

    [Fact]
    public async Task Export_requires_a_fresh_frame_and_preserves_locked_aspect()
    {
        using var host = Connected();
        host.SetCameraLocked(true);
        host.Remote!.SetCamera(new P.CameraMessage { Eye = new(0, -5, 2), Target = new(0, 0, 0),
            Up = new(0, 0, 1), FrustumAspect = 2, FovYDeg = 45 });
        host.Remote.Commit(9);
        var size = new ExportSize("test", 120, 90);
        for (int i = 0; i < 2; ++i)
        {
            var before = host.Session.FrameCounter;
            await host.ExportPngAsync(Output, size, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(host.Session.FrameCounter > before);
            byte[] png = File.ReadAllBytes(Output);
            Assert.Equal(120, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
            Assert.Equal(80, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Locked_navigation_completes_but_replacing_the_same_revision_cancels(bool exr)
    {
        using var host = Connected();
        host.SetCameraLocked(true);
        var token = TestContext.Current.CancellationToken;
        var size = new ExportSize("test", 96, 64);
        var path = exr ? Path.ChangeExtension(Output, ".exr") : Output;
        var export = host.ExportAsync(path, size, exr, cancellationToken: token);
        var sink = host.Remote!;
        sink.SetCamera(new P.CameraMessage { Eye = new(1, -5, 2), Target = new(0, 0, 0),
            Up = new(0, 0, 1), FrustumAspect = 2, FovYDeg = 45 });
        sink.Commit(9);
        await export;
        Assert.NotEqual(sink.AppliedCamera, sink.LatestRemoteCamera);
        Assert.Equal(8UL, host.Revision);
        File.WriteAllText(path, "previous");
        var replacement = host.ExportAsync(path, size, exr, cancellationToken: token);
        sink.Clear();
        sink.Commit(8);
        await Assert.ThrowsAsync<OperationCanceledException>(() => replacement);
        Assert.Equal("previous", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
        await host.ExportAsync(path, size, exr, cancellationToken: token);
        Assert.True(new FileInfo(path).Length > 8);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(8)]
    [InlineData(1)]
    public async Task Commit_during_export_never_overwrites_the_destination(int nextRevision)
    {
        using var host = Connected();
        File.WriteAllText(Output, "previous");
        Task<string> export = host.ExportPngAsync(Output, new ExportSize("test", 96, 64),
            cancellationToken: TestContext.Current.CancellationToken);
        host.Remote!.Commit((ulong)nextRevision);
        await Assert.ThrowsAsync<OperationCanceledException>(() => export);
        Assert.Equal("previous", File.ReadAllText(Output));
    }

    [Fact]
    public async Task Free_camera_survives_Rhino_edits_and_resync_adopts_latest_pose_and_aspect()
    {
        using var host = Connected();
        host.SetCameraLocked(true);
        var local = host.Camera! with { FovYDeg = 72 };
        host.SetLocalCamera(local);
        var remote = host.Remote!;
        remote.SetCamera(new P.CameraMessage { Eye = new(4, -5, 2), Target = new(0, 0, 0),
            Up = new(0, 0, 1), FrustumAspect = 2, FovYDeg = 55 });
        remote.Commit(9);
        var size = new ExportSize("test", 120, 90);
        var token = TestContext.Current.CancellationToken;
        await host.ExportPngAsync(Output, size, cancellationToken: token);
        Assert.Equal(local, remote.AppliedCamera);
        Assert.Equal(80, BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(Output).AsSpan(20)));
        remote.Clear();
        remote.SetCamera(new P.CameraMessage { Eye = new(5, -5, 2), Target = new(0, 0, 0),
            Up = new(0, 0, 1), FrustumAspect = 2, FovYDeg = 50 });
        remote.Commit(10);
        Assert.Equal(local, remote.AppliedCamera);
        host.SetCameraLocked(false);
        await host.ExportPngAsync(Output, size, cancellationToken: token);
        Assert.Equal(remote.LatestRemoteCamera, remote.AppliedCamera);
        Assert.Equal(50, host.Camera!.FovYDeg);
        Assert.Equal(60, BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(Output).AsSpan(20)));
    }

    [Fact]
    public async Task Matching_once_in_Free_copies_parallel_scale_shift_and_aspect_without_following()
    {
        using var host = Connected();
        host.SetCameraLocked(true);
        var sink = host.Remote!;
        sink.SetCamera(new P.CameraMessage
        {
            Projection = P.Projection.Parallel, Eye = new(0, 0, 20), Target = new(0, 0, 0), Up = new(0, 1, 0),
            OrthoHeight = 12, LensShiftY = .2, FrustumAspect = .75,
        });
        sink.Commit(9);
        var expected = sink.LatestRemoteCamera;
        Assert.True(host.MatchRhinoView());
        Assert.Equal(expected, host.Camera);
        Assert.Equal(.75, host.Aspect);
        sink.SetCamera(new P.CameraMessage
        {
            Projection = P.Projection.TwoPoint, Eye = new(0, -5, 0), Target = new(0, 0, 0), Up = new(0, 0, 1),
            FovYDeg = 47, LensShiftY = .12, FrustumAspect = 2,
        });
        sink.Commit(10);
        await host.ExportPngAsync(Output, new ExportSize("test", 120, 90), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(expected, sink.AppliedCamera);
        Assert.Equal(160, BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(Output).AsSpan(20)));
        host.SetCameraLocked(false);
        Assert.Equal(sink.LatestRemoteCamera, host.Camera);
        Assert.Equal(2, host.Aspect);
    }

    [Fact]
    public async Task Exr_requires_fresh_render_and_writes_all_passes()
    {
        using var host = Connected();
        string path = Path.ChangeExtension(Output, ".exr");
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            host.ExportAsync(path, ExportSize.Standard[0], true, cancellationToken: token));
        Assert.False(File.Exists(path));
        await host.ExportAsync(path, new ExportSize("test", 96, 64), true, cancellationToken: token);
        byte[] file = File.ReadAllBytes(path);
        Assert.Equal(20000630, BinaryPrimitives.ReadInt32LittleEndian(file));
        Assert.True(file.Length > 96 * 64 * 17 * sizeof(float));
        string header = System.Text.Encoding.ASCII.GetString(file, 0, 600);
        foreach (string name in new[] { "Normal.X", "Albedo.B", "Z", "ObjectID", "AO", "Display.A" })
            Assert.Contains(name + "\0", header);
    }

    [Fact]
    public async Task User_can_cancel_and_export_again()
    {
        using var host = Connected();
        using var cts = new CancellationTokenSource();
        var size = new ExportSize("test", 96, 64);
        var export = host.ExportPngAsync(Output, size, cancellationToken: cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        Assert.False(File.Exists(Output));
        await host.ExportPngAsync(Output, size, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(File.Exists(Output));
    }
}
