namespace Rhinoscape.Protocol;

public sealed class SceneClientOptions
{
    public string AppVersion { get; set; } = "0.0.1";
    public PipeConnectionOptions Connection { get; set; } = new();
    /// <summary>Timeout of one connect attempt.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>How long the plugin has to answer Hello.</summary>
    public TimeSpan WelcomeTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan InitialBackoff { get; set; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Verify each mesh's content hash against its MeshId when copying it out.</summary>
    public bool VerifyMeshHashes { get; set; } = true;
    public Action<string>? Log { get; set; }
    /// <summary>Called for every message sent (outgoing = true) or received, except Ping/Pong.</summary>
    public Action<Message, bool>? Trace { get; set; }
}

public enum ClientState
{
    Stopped,
    Connecting,
    Handshaking,
    Connected,
    /// <summary>The pipe broke; waiting to reconnect. Show "Disconnected" in the UI.</summary>
    Disconnected,
}

/// <summary>
/// App side: connects to the plugin's pipe, says Hello, and on Welcome creates a
/// <see cref="SceneReceiver"/> that applies the session's snapshots and deltas to the sink.
/// Reconnects with exponential back-off whenever the pipe breaks; every reconnect is a new
/// session that starts with a snapshot. Sink calls happen on the connection's receive thread,
/// one session at a time.
/// </summary>
public sealed partial class SceneClient : IDisposable
{
    private readonly string _pipeName;
    private readonly ISceneSink _sink;
    private readonly SceneClientOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private volatile PipeConnection? _connection;
    private volatile SceneReceiver? _receiver;
    private int _state = (int)ClientState.Stopped;

    public SceneClient(string pipeName, ISceneSink sink, SceneClientOptions? options = null)
    {
        _pipeName = PipeConnection.NormalizePipeName(pipeName);
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _options = options ?? new SceneClientOptions();
    }

    public ClientState State => (ClientState)Volatile.Read(ref _state);
    /// <summary>The current session's Welcome, or null while not connected.</summary>
    public Welcome? Session { get; private set; }
    public SceneReceiver? Receiver => _receiver;
    public int SessionCount { get; private set; }

    public event Action<ClientState>? StateChanged;
    /// <summary>Welcome received: a new session started (a snapshot follows).</summary>
    public event Action<Welcome>? Connected;
    public event Action<DisconnectInfo>? Disconnected;
    /// <summary>A snapshot or delta was committed to the sink: (revision, wasSnapshot).</summary>
    public event Action<ulong, bool>? Committed;
    public event Action<string, ErrorCode>? SnapshotRequested;
    /// <summary>The plugin sent Error (e.g. VersionMismatch).</summary>
    public event Action<ErrorMessage>? ErrorReceived;

    public void Start()
    {
        if (_loop is not null) throw new InvalidOperationException("Already started.");
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Sends Goodbye (if connected) and stops reconnecting.</summary>
    public async Task StopAsync(string reason = "app closing")
    {
        _cts.Cancel();
        var c = _connection;
        if (c is not null) await c.CloseAsync(reason).ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch (Exception e) { Log($"client loop: {e.Message}"); }
        }
        SetState(ClientState.Stopped);
    }

    /// <summary>Drops the current connection without Goodbye (tests). The client reconnects.</summary>
    public void DropConnection(string reason = "dropped") => _connection?.Abort(reason);

    public void Dispose()
    {
        _cts.Cancel();
        _connection?.Abort("client disposed");
    }

    private void Log(string s) => _options.Log?.Invoke(s);

    /// <summary>Trace callbacks are diagnostics: they must never affect delivery.</summary>
    private void Trace(Message m, bool outgoing)
    {
        try { _options.Trace?.Invoke(m, outgoing); }
        catch (Exception e) { Log($"Trace callback threw: {e.Message}"); }
    }

    private void SetState(ClientState s)
    {
        if (Interlocked.Exchange(ref _state, (int)s) != (int)s)
        {
            try { StateChanged?.Invoke(s); } catch (Exception e) { Log($"StateChanged handler: {e}"); }
        }
    }

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        var backoff = _options.InitialBackoff;
        while (!ct.IsCancellationRequested)
        {
            SetState(ClientState.Connecting);
            PipeConnection conn;
            try
            {
                conn = await PipeConnection.ConnectAsync(_pipeName, _options.ConnectTimeout, _options.Connection, ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                Log($"connect failed: {e.GetType().Name}: {e.Message}; retrying in {backoff.TotalMilliseconds:0} ms");
                SetState(ClientState.Disconnected);
                if (!await DelayAsync(backoff, ct).ConfigureAwait(false)) break;
                backoff = Next(backoff);
                continue;
            }

            bool welcomed = false;
            try { welcomed = await RunSessionAsync(conn, ct).ConfigureAwait(false); }
            catch (Exception e) { Log($"session failed: {e}"); conn.Abort("session failed"); }
            if (ct.IsCancellationRequested) break;
            SetState(ClientState.Disconnected);
            backoff = welcomed ? _options.InitialBackoff : Next(backoff);
            if (!await DelayAsync(backoff, ct).ConfigureAwait(false)) break;
        }
        SetState(ClientState.Stopped);
    }

    private TimeSpan Next(TimeSpan b) => TimeSpan.FromTicks(Math.Min(b.Ticks * 2, _options.MaxBackoff.Ticks));

    private static async Task<bool> DelayAsync(TimeSpan t, CancellationToken ct)
    {
        try { await Task.Delay(t, ct).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Runs one connection; returns true if a session was established.</summary>
    private async Task<bool> RunSessionAsync(PipeConnection conn, CancellationToken ct)
    {
        SetState(ClientState.Handshaking);
        var welcome = new TaskCompletionSource<Welcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new MeshMapReader { VerifyHashes = _options.VerifyMeshHashes };
        SceneReceiver? receiver = null;
        void Send(Message m) { Trace(m, true); conn.Send(m); }

        conn.MessageReceived += (_, m) =>
        {
            Trace(m, false);
            try
            {
                Dispatch(m);
            }
            catch (Exception e)
            {
                // Never let a half-delivered batch commit: discard and resync.
                Log($"dispatch of {m.Type} failed: {e}");
                receiver?.HandleDispatchFailure(m.Type, e);
            }
        };

        void Dispatch(Message m)
        {
            switch (m)
            {
                case Welcome w when receiver is null:
                    if (w.ProtocolVersion != ProtocolConstants.Version)
                    {
                        Log($"plugin speaks protocol v{w.ProtocolVersion}, app v{ProtocolConstants.Version}");
                        conn.Abort("version mismatch");
                        return;
                    }
                    receiver = new SceneReceiver(_sink, Send, reader);
                    receiver.Committed += (rev, snap) => Committed?.Invoke(rev, snap);
                    receiver.SnapshotRequested += (reason, code) => { Log($"requesting snapshot: {reason}"); SnapshotRequested?.Invoke(reason, code); };
                    receiver.ErrorReceived += e => ErrorReceived?.Invoke(e);
                    // (The receiver isolates exceptions from these observers.)
                    _receiver = receiver;
                    OpenViewSettingsChannel(conn, w.SessionId);
                    OpenMaterialLibraryChannel(conn, w.SessionId);
                    welcome.TrySetResult(w);
                    return;
                case ErrorMessage err when receiver is null:
                    Log($"plugin error during handshake: {err}");
                    ErrorReceived?.Invoke(err);
                    return;
                case Goodbye bye:
                    Log($"plugin said goodbye: {bye.Reason}");
                    return;
            }
            if (receiver is not null && TryDispatchViewSettings(m)) return;
            if (receiver is not null && TryDispatchMaterialLibrary(m)) return;
            receiver?.HandleMessage(m);
        }
        conn.DecodeFailed += (_, type, e) => receiver?.HandleDecodeFailure(type, e);
        conn.Disconnected += (_, info) => welcome.TrySetCanceled();
        _connection = conn;
        conn.Start();
        Send(new Hello { AppVersion = _options.AppVersion });

        bool welcomed = false;
        try
        {
            var first = await Task.WhenAny(welcome.Task, Task.Delay(_options.WelcomeTimeout, ct)).ConfigureAwait(false);
            if (first == welcome.Task && welcome.Task.Status == TaskStatus.RanToCompletion)
            {
                welcomed = true;
                Session = welcome.Task.Result;
                SessionCount++;
                SetState(ClientState.Connected);
                Log($"connected: {Session}");
                try { Connected?.Invoke(Session); } catch (Exception e) { Log($"Connected handler: {e}"); }
            }
            else
            {
                conn.Abort("no Welcome");
            }
            var info = await conn.Completion.ConfigureAwait(false);
            if (welcomed)
            {
                Log($"disconnected: {info}");
                try { Disconnected?.Invoke(info); } catch (Exception e) { Log($"Disconnected handler: {e}"); }
            }
        }
        finally
        {
            // The connection may have been closed by the heartbeat or writer while the receive loop
            // is still applying a batch. Wait for that loop to exit and fence the receiver before the
            // next session touches the shared sink.
            try { await conn.ReceiveLoopCompletion.ConfigureAwait(false); } catch (Exception e) { Log($"receive loop: {e.Message}"); }
            receiver?.Dispose();
            _connection = null;
            _receiver = null;
            CloseViewSettingsChannel(conn);
            CloseMaterialLibraryChannel(conn);
            Session = null;
            reader.Dispose();
        }
        return welcomed;
    }
}
