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
