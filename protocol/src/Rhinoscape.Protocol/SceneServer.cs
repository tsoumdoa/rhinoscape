namespace Rhinoscape.Protocol;

public sealed class SceneServerOptions
{
    public Guid DocumentId { get; set; }
    public string DocumentName { get; set; } = "";
    public string RhinoVersion { get; set; } = "";
    public double UnitScaleToMetres { get; set; } = 1.0;
    public PipeConnectionOptions Connection { get; set; } = new();
    public SceneSenderOptions Sender { get; set; } = new();
    /// <summary>How long a new client has to send Hello.</summary>
    public TimeSpan HelloTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public Action<string>? Log { get; set; }
    /// <summary>Called for every message sent (outgoing = true) or received, except Ping/Pong.</summary>
    public Action<Message, bool>? Trace { get; set; }
}

/// <summary>
/// Plugin side: owns the pipe name, accepts one app connection at a time, performs the
/// handshake (Hello → Welcome or Error VersionMismatch), mints a SessionId per accepted
/// connection, creates a <see cref="SceneSender"/> and sends the initial snapshot. When the
/// connection drops it waits for the next one (which gets a new session and snapshot).
/// </summary>
public sealed partial class SceneServer : IDisposable
{
    private readonly string _pipeName;
    private readonly Action<SceneBatch> _fillSnapshot;
    private readonly SceneServerOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private volatile Session? _current;

    private sealed class Session
    {
        public Session(PipeConnection connection, SceneSender sender) { Connection = connection; Sender = sender; }
        public PipeConnection Connection { get; }
        public SceneSender Sender { get; }
    }

    /// <param name="pipeName">e.g. "rhinoscape-1234-1" (or the full \\.\pipe\ path).</param>
    /// <param name="fillSnapshot">Writes the full current scene into a snapshot batch; called on a thread-pool thread.</param>
    public SceneServer(string pipeName, Action<SceneBatch> fillSnapshot, SceneServerOptions? options = null)
    {
        _pipeName = PipeConnection.NormalizePipeName(pipeName);
        _fillSnapshot = fillSnapshot ?? throw new ArgumentNullException(nameof(fillSnapshot));
        _options = options ?? new SceneServerOptions();
    }

    public string PipeName => _pipeName;
    /// <summary>The current session's sender, or null when no app is connected.</summary>
    public SceneSender? Sender => _current?.Sender;
    public Guid? SessionId => _current?.Sender.SessionId;
    public bool IsConnected => _current is not null;

    /// <summary>A new session has been established (Welcome sent, initial snapshot started).</summary>
    public event Action<Guid>? SessionStarted;
    /// <summary>A session ended.</summary>
    public event Action<Guid, DisconnectInfo>? SessionEnded;

    public void Start()
    {
        if (_loop is not null) throw new InvalidOperationException("Already started.");
        _loop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Starts a delta on the current session, or returns null if no app is connected (changes then reach the app via the next session's snapshot).</summary>
    public SceneBatch? BeginDelta() => _current?.Sender.BeginDelta();

    /// <summary>Drops the current connection without Goodbye (tests, simulator).</summary>
    public void DropConnection(string reason = "dropped") => _current?.Connection.Abort(reason);

    /// <summary>Sends Goodbye to the app (if connected) and stops accepting.</summary>
    public async Task StopAsync(string reason)
    {
        _cts.Cancel();
        var s = _current;
        if (s is not null) await s.Connection.CloseAsync(reason).ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch (Exception e) { Log($"accept loop: {e.Message}"); }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _current?.Connection.Abort("server disposed");
    }

    private void Log(string s) => _options.Log?.Invoke(s);

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            PipeConnection conn;
            try
            {
                Log($"waiting for app on \\\\.\\pipe\\{_pipeName}");
                conn = await PipeConnection.AcceptAsync(_pipeName, _options.Connection, ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                Log($"accept failed: {e.Message}");
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            try { await RunSessionAsync(conn, ct).ConfigureAwait(false); }
            catch (Exception e) { Log($"session failed: {e}"); conn.Abort("session failed"); }
        }
    }

    private async Task RunSessionAsync(PipeConnection conn, CancellationToken ct)
    {
        var hello = new TaskCompletionSource<Hello>(TaskCreationOptions.RunContinuationsAsynchronously);
        SceneSender? sender = null;

        conn.MessageReceived += (_, m) =>
        {
            Trace(m, false);
            var s = Volatile.Read(ref sender);
            if (s is null)
            {
                if (m is Hello h) hello.TrySetResult(h);
                return;
            }
            if (TryHandleViewSettings(s.SessionId, m)) return;
            if (TryHandleMaterialLibrary(s.SessionId, m)) return;
            if (!s.HandleMessage(m) && m is ErrorMessage err) Log($"app error: {err}");
        };
        conn.DecodeFailed += (_, type, e) => Log($"undecodable frame from app (type {(ushort)type}): {e.Message}");
        conn.Disconnected += (_, info) => hello.TrySetCanceled();
        conn.Start();

        var first = await Task.WhenAny(hello.Task, Task.Delay(_options.HelloTimeout, ct)).ConfigureAwait(false);
        if (first != hello.Task || hello.Task.IsCanceled)
        {
            conn.Abort("no Hello");
            Log("client connected but did not say Hello");
            return;
        }
        var h0 = hello.Task.Result;
        if (h0.ProtocolVersion != ProtocolConstants.Version)
        {
            Send(conn, new ErrorMessage { Code = ErrorCode.VersionMismatch, Message = $"plugin speaks protocol v{ProtocolConstants.Version}, app v{h0.ProtocolVersion}" });
            await conn.CloseAsync("version mismatch").ConfigureAwait(false);
            return;
        }

        var sessionId = Guid.NewGuid();
        var newSender = new SceneSender(
            sessionId,
            m => Send(conn, m),
            (m, frame) => { Trace(m, true); conn.SendEncoded(frame); },
            _fillSnapshot,
            _options.Sender);
        newSender.Faulted += (reason, e) =>
        {
            Log($"session {sessionId:N}: sender faulted ({reason}: {e?.Message}); dropping the connection so the app resyncs");
            conn.Abort($"sender faulted: {reason}");
        };
        Send(conn, new Welcome
        {
            SessionId = sessionId,
            DocumentId = _options.DocumentId,
            DocumentName = _options.DocumentName,
            RhinoVersion = _options.RhinoVersion,
            UnitScaleToMetres = _options.UnitScaleToMetres,
        });
        Volatile.Write(ref sender, newSender);
        _current = new Session(conn, newSender);
        Log($"session {sessionId:N} started (app {h0.AppVersion})");
        try { SessionStarted?.Invoke(sessionId); } catch (Exception e) { Log($"SessionStarted handler: {e}"); }
        _ = newSender.SendSnapshotAsync("new session");

        var info = await conn.Completion.ConfigureAwait(false);
        _current = null;
        newSender.Dispose();
        Log($"session {sessionId:N} ended: {info}");
        try { SessionEnded?.Invoke(sessionId, info); } catch (Exception e) { Log($"SessionEnded handler: {e}"); }
    }

    private void Send(PipeConnection conn, Message m)
    {
        Trace(m, true);
        conn.Send(m);
    }

    /// <summary>Trace callbacks are diagnostics: they must never affect delivery.</summary>
    private void Trace(Message m, bool outgoing)
    {
        try { _options.Trace?.Invoke(m, outgoing); }
        catch (Exception e) { Log($"Trace callback threw: {e.Message}"); }
    }
}
