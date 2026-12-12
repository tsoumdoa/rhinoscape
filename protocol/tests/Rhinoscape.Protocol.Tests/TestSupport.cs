using System.Collections.Concurrent;
using System.Diagnostics;
using Rhinoscape.Protocol;

namespace Rhinoscape.Protocol.Tests;

internal static class TestMeshes
{
    /// <summary>Axis-aligned box centred at origin, 24 vertices with normals and uvs.</summary>
    public static MeshData Box(float sx, float sy, float sz)
    {
        var pos = new List<float>(); var nrm = new List<float>(); var uv = new List<float>(); var idx = new List<uint>();
        void Face(float nx, float ny, float nz, float ux, float uy, float uz, float vx, float vy, float vz)
        {
            uint b = (uint)(pos.Count / 3);
            float cx = nx * sx / 2, cy = ny * sy / 2, cz = nz * sz / 2;
            foreach (var (a, c) in new[] { (-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f) })
            {
                pos.Add(cx + a * ux * sx / 2 + c * vx * sx / 2);
                pos.Add(cy + a * uy * sy / 2 + c * vy * sy / 2);
                pos.Add(cz + a * uz * sz / 2 + c * vz * sz / 2);
                nrm.Add(nx); nrm.Add(ny); nrm.Add(nz);
                uv.Add((a + 1) / 2); uv.Add((c + 1) / 2);
            }
            idx.AddRange(new[] { b, b + 1, b + 2, b, b + 2, b + 3 });
        }
        Face(1, 0, 0, 0, 1, 0, 0, 0, 1); Face(-1, 0, 0, 0, -1, 0, 0, 0, 1);
        Face(0, 1, 0, -1, 0, 0, 0, 0, 1); Face(0, -1, 0, 1, 0, 0, 0, 0, 1);
        Face(0, 0, 1, 1, 0, 0, 0, 1, 0); Face(0, 0, -1, -1, 0, 0, 0, 1, 0);
        return new MeshData(pos.ToArray(), idx.ToArray(), nrm.ToArray(), uv.ToArray());
    }

    /// <summary>Single triangle without normals/uvs (exercises the optional-buffer layout).</summary>
    public static MeshData Triangle(float scale) =>
        new(new[] { 0f, 0, 0, scale, 0, 0, 0, scale, 0 }, new uint[] { 0, 1, 2 });

    public static double[] Translation(double x, double y, double z) =>
        new double[] { 1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1 };
}

internal static class Wait
{
    public static void Until(Func<bool> condition, int timeoutMs = 10000, string what = "condition")
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException($"Timed out after {timeoutMs} ms waiting for {what}.");
            Thread.Sleep(10);
        }
    }
}

/// <summary>
/// In-process plugin ⇄ app link without a pipe: frames are encoded, queued and delivered by
/// <see cref="Pump"/>, so tests control ordering, can drop frames and can withhold acks.
/// Mesh buffers still go through real memory-mapped files.
/// </summary>
internal sealed class Loopback : IDisposable
{
    private readonly ConcurrentQueue<byte[]> _toApp = new();
    private readonly ConcurrentQueue<byte[]> _toPlugin = new();

    public Loopback(Action<SceneBatch> fillSnapshot, int maxUnacknowledged = 2)
    {
        Sender = new SceneSender(Guid.NewGuid(), m => _toApp.Enqueue(MessageCodec.EncodeFrame(m)), fillSnapshot,
            new SceneSenderOptions { MaxUnacknowledged = maxUnacknowledged });
        Receiver = new SceneReceiver(AppModel, m => _toPlugin.Enqueue(MessageCodec.EncodeFrame(m)));
    }

    public SceneSender Sender { get; }
    public SceneReceiver Receiver { get; }
    public SceneModel AppModel { get; } = new();
    public List<Message> ToAppLog { get; } = new();
    public List<Message> ToPluginLog { get; } = new();
    /// <summary>Return false to drop a frame on its way to the app.</summary>
    public Func<Message, bool> AppFilter { get; set; } = _ => true;
    public bool DeliverToPlugin { get; set; } = true;

    /// <summary>Delivers queued frames both ways until both queues stay empty for idleMs (snapshots are built on the thread pool).</summary>
    public void Pump(int idleMs = 150)
    {
        var idle = Stopwatch.StartNew();
        while (idle.ElapsedMilliseconds < idleMs)
        {
            bool any = false;
            while (_toApp.TryDequeue(out var f))
            {
                any = true;
                var m = MessageCodec.DecodeFrame(f);
                if (!AppFilter(m)) continue;
                ToAppLog.Add(m);
                Receiver.HandleMessage(m);
            }
            while (DeliverToPlugin && _toPlugin.TryDequeue(out var f))
            {
                any = true;
                var m = MessageCodec.DecodeFrame(f);
                ToPluginLog.Add(m);
                Sender.HandleMessage(m);
            }
            if (any) idle.Restart(); else Thread.Sleep(5);
        }
    }

    public void Dispose() { Sender.Dispose(); Receiver.Dispose(); }
}
