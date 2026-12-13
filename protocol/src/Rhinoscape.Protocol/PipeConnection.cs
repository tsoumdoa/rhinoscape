using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;

namespace Rhinoscape.Protocol;

public sealed class PipeConnectionOptions
{
    /// <summary>Send a Ping when nothing has been received for this long (spec: 2 s).</summary>
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Disconnect after this many unanswered pings (spec: 3).</summary>
    public int MaxMissedPongs { get; set; } = 3;
    /// <summary>Optional diagnostic log sink.</summary>
    public Action<string>? Log { get; set; }
}

/// <summary>Why a connection ended.</summary>
public sealed class DisconnectInfo
{
    public DisconnectInfo(string reason, bool clean, Exception? error)
    {
        Reason = reason; Clean = clean; Error = error;
    }
    public string Reason { get; }
    /// <summary>True when ended by Goodbye (either direction) or a local close.</summary>
    public bool Clean { get; }
    public Exception? Error { get; }
    public override string ToString() => Error is null ? Reason : $"{Reason} ({Error.GetType().Name}: {Error.Message})";
}

/// <summary>
/// One duplex framed connection over a stream (normally a named pipe).
/// Reads on a background loop and raises <see cref="MessageReceived"/> sequentially
/// on that loop; <see cref="Send"/> is thread-safe and preserves order. Handles
/// Ping/Pong internally and disconnects after <see cref="PipeConnectionOptions.MaxMissedPongs"/>
/// unanswered pings. <see cref="Disconnected"/> is raised exactly once.
/// </summary>
public sealed class PipeConnection : IDisposable
{
    private const string PipePrefix = @"\\.\pipe\";

    private readonly Stream _stream;
    private readonly PipeConnectionOptions _options;
    private readonly FrameReader _reader;
    private readonly ConcurrentQueue<QueueItem> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<DisconnectInfo> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastReceivedMs;
    private int _missedPongs;
    private long _nonce;
    private int _started;
    private Task _readLoop = Task.CompletedTask;
    private int _closing;

    private readonly struct QueueItem
    {
        public QueueItem(byte[]? frame, TaskCompletionSource<bool>? flushed) { Frame = frame; Flushed = flushed; }
        public byte[]? Frame { get; }
        public TaskCompletionSource<bool>? Flushed { get; }
    }

    public PipeConnection(Stream stream, PipeConnectionOptions? options = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _options = options ?? new PipeConnectionOptions();
        _reader = new FrameReader(stream);
    }

    /// <summary>Raised on the read loop for every decoded message except Ping/Pong.</summary>
    public event Action<PipeConnection, Message>? MessageReceived;
    /// <summary>Raised on the read loop when a well-framed payload fails to decode. The connection stays up.</summary>
    public event Action<PipeConnection, MessageType, ProtocolDecodeException>? DecodeFailed;
    /// <summary>Raised exactly once when the connection ends, for any reason.</summary>
    public event Action<PipeConnection, DisconnectInfo>? Disconnected;

    public bool IsConnected => Volatile.Read(ref _closing) == 0;
    /// <summary>Completes when the connection has ended.</summary>
    public Task<DisconnectInfo> Completion => _closed.Task;
    /// <summary>
    /// Completes when the receive loop has exited, i.e. no <see cref="MessageReceived"/> handler is
    /// running or will run. A connection closed from another thread (heartbeat, writer) may still be
    /// inside a handler when <see cref="Completion"/> fires; await this before reusing shared state.
    /// </summary>
    public Task ReceiveLoopCompletion => _readLoop;

    /// <summary>Normalises "rhinoscape-x" or "\\.\pipe\rhinoscape-x" to the short pipe name.</summary>
    public static string NormalizePipeName(string pipeName)
    {
        if (string.IsNullOrEmpty(pipeName)) throw new ArgumentException("Pipe name is empty.", nameof(pipeName));
        return pipeName.StartsWith(PipePrefix, StringComparison.OrdinalIgnoreCase) ? pipeName.Substring(PipePrefix.Length) : pipeName;
    }

    /// <summary>Plugin side: creates the pipe and waits for one client. The returned connection is not started.</summary>
    public static async Task<PipeConnection> AcceptAsync(string pipeName, PipeConnectionOptions? options = null, CancellationToken ct = default)
    {
        var server = new NamedPipeServerStream(NormalizePipeName(pipeName), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        try
        {
            using (ct.Register(() => server.Dispose()))
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            server.Dispose();
            throw;
        }
        return new PipeConnection(server, options);
    }

    /// <summary>App side: connects to an existing pipe. The returned connection is not started.</summary>
    public static async Task<PipeConnection> ConnectAsync(string pipeName, TimeSpan timeout, PipeConnectionOptions? options = null, CancellationToken ct = default)
    {
        var client = new NamedPipeClientStream(".", NormalizePipeName(pipeName), PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync((int)Math.Max(0, timeout.TotalMilliseconds), ct).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        return new PipeConnection(client, options);
    }

    /// <summary>Starts the read, write and heartbeat loops. Subscribe to events first.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Already started.");
        _lastReceivedMs = _clock.ElapsedMilliseconds;
        _readLoop = Task.Run(ReadLoopAsync);
        _ = Task.Run(WriteLoopAsync);
        _ = Task.Run(HeartbeatLoopAsync);
    }

    /// <summary>
    /// Queues a message. Thread-safe; frames are written in call order. Returns false if the
    /// connection is closed. Encoding errors (e.g. oversize frame) throw to the caller.
    /// </summary>
    public bool Send(Message message)
    {
        var frame = MessageCodec.EncodeFrame(message);
        return SendEncoded(frame);
    }

    /// <summary>Queues a pre-encoded frame without re-serialising it.</summary>
    internal bool SendEncoded(byte[] frame)
    {
        if (!IsConnected) return false;
        _queue.Enqueue(new QueueItem(frame, null));
        _signal.Release();
        return true;
    }

    /// <summary>Completes when everything queued so far has been written (or the connection closed).</summary>
    public Task FlushAsync()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!IsConnected) { tcs.TrySetResult(false); return tcs.Task; }
        _queue.Enqueue(new QueueItem(null, tcs));
        _signal.Release();
        return tcs.Task;
    }

    /// <summary>Sends Goodbye, waits for it to be written (bounded), then closes.</summary>
    public async Task CloseAsync(string reason, TimeSpan? timeout = null)
    {
        if (!IsConnected) return;
        try
        {
            Send(new Goodbye { Reason = reason });
            var flush = FlushAsync();
            await Task.WhenAny(flush, Task.Delay(timeout ?? TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"goodbye failed: {e.Message}");
        }
        Close($"closed locally: {reason}", clean: true, error: null);
    }

    /// <summary>Closes immediately without Goodbye.</summary>
    public void Abort(string reason) => Close(reason, clean: false, error: null);

    public void Dispose() => Close("disposed", clean: true, error: null);

    private void Log(string s) => _options.Log?.Invoke(s);

    private async Task ReadLoopAsync()
    {
        try
        {
            while (IsConnected)
            {
                var raw = await _reader.ReadFrameAsync(_cts.Token).ConfigureAwait(false);
                if (raw is null)
                {
                    Close("peer closed the pipe", clean: false, error: null);
                    return;
                }
                var frame = raw.Value;
                Volatile.Write(ref _lastReceivedMs, _clock.ElapsedMilliseconds);
                Volatile.Write(ref _missedPongs, 0);

                Message msg;
                try
                {
                    msg = MessageCodec.DecodePayload(frame.Type, frame.Payload, 0, frame.Payload.Length);
                }
                catch (ProtocolDecodeException e)
                {
                    Log($"decode failure for type {(ushort)frame.Type}: {e.Message}");
                    try { DecodeFailed?.Invoke(this, frame.Type, e); }
                    catch (Exception he) { Log($"DecodeFailed handler threw: {he}"); }
                    continue;
                }

                switch (msg)
                {
                    case Ping ping:
                        Send(new Pong { Nonce = ping.Nonce });
                        continue;
                    case Pong:
                        continue;
                }

                try { MessageReceived?.Invoke(this, msg); }
                catch (Exception he) { Log($"MessageReceived handler threw on {msg.Type}: {he}"); }

                if (msg is Goodbye bye)
                {
                    Close($"peer said goodbye: {bye.Reason}", clean: true, error: null);
                    return;
                }
            }
        }
        catch (Exception e) when (!IsConnected)
        {
            _ = e; // closing; the read was interrupted
        }
        catch (Exception e)
        {
            Close(e is ProtocolDecodeException ? "framing error" : "read failed", clean: false, error: e);
        }
    }

    private async Task WriteLoopAsync()
    {
        var buffer = new MemoryStream();
        try
        {
            while (true)
            {
                await _signal.WaitAsync(_cts.Token).ConfigureAwait(false);
                buffer.SetLength(0);
                var flushed = new List<TaskCompletionSource<bool>>();
                while (_queue.TryDequeue(out var item))
                {
                    if (item.Frame is not null)
                    {
                        buffer.Write(item.Frame, 0, item.Frame.Length);
                        if (buffer.Length >= 1 << 20)
                        {
                            await _stream.WriteAsync(buffer.GetBuffer(), 0, (int)buffer.Length, _cts.Token).ConfigureAwait(false);
                            buffer.SetLength(0);
                        }
                    }
                    if (item.Flushed is not null) flushed.Add(item.Flushed);
                    if (flushed.Count > 0 && item.Flushed is not null) break;
                }
                if (buffer.Length > 0)
                    await _stream.WriteAsync(buffer.GetBuffer(), 0, (int)buffer.Length, _cts.Token).ConfigureAwait(false);
                await _stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                foreach (var f in flushed) f.TrySetResult(true);
            }
        }
        catch (Exception e) when (!IsConnected)
        {
            _ = e;
        }
        catch (Exception e)
        {
            Close("write failed", clean: false, error: e);
        }
        finally
        {
            while (_queue.TryDequeue(out var item)) item.Flushed?.TrySetResult(false);
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        var interval = _options.PingInterval;
        try
        {
            while (IsConnected)
            {
                await Task.Delay(interval, _cts.Token).ConfigureAwait(false);
                long idleMs = _clock.ElapsedMilliseconds - Volatile.Read(ref _lastReceivedMs);
                if (idleMs < (long)interval.TotalMilliseconds) continue;
                if (Volatile.Read(ref _missedPongs) >= _options.MaxMissedPongs)
                {
                    Close($"heartbeat timeout ({_options.MaxMissedPongs} missed pongs)", clean: false, error: null);
                    return;
                }
                Interlocked.Increment(ref _missedPongs);
                Send(new Ping { Nonce = (ulong)Interlocked.Increment(ref _nonce) });
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private void Close(string reason, bool clean, Exception? error)
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        var info = new DisconnectInfo(reason, clean, error);
        Log($"disconnected: {info}");
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _stream.Dispose(); } catch (Exception e) { Log($"stream dispose: {e.Message}"); }
        try { _signal.Release(); } catch (ObjectDisposedException) { }
        _closed.TrySetResult(info);
        try { Disconnected?.Invoke(this, info); }
        catch (Exception e) { Log($"Disconnected handler threw: {e}"); }
    }
}
