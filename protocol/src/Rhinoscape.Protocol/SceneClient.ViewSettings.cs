namespace Rhinoscape.Protocol;

// Named-view settings (messages 70-74) on the app side. Kept apart from the scene sync: these
// messages never touch the receiver, revisions or the sink.
public sealed partial class SceneClient
{
    private sealed class ViewSettingsChannel
    {
        public ViewSettingsChannel(PipeConnection connection, Guid sessionId) { Connection = connection; SessionId = sessionId; }
        public PipeConnection Connection { get; }
        public Guid SessionId { get; }
    }

    private volatile ViewSettingsChannel? _viewSettings;

    /// <summary>
    /// A named-view message (NamedViewList, ViewSettingsApply, ViewSettingsResult) arrived for the
    /// session with the given id. Raised on the receive thread, possibly before <see cref="Connected"/>
    /// for the same session has been raised; handlers must ignore sessions they consider stale.
    /// </summary>
    public event Action<Guid, Message>? ViewSettingsReceived;

    /// <summary>
    /// Sends a ViewSettingsSave or ViewSettingsRequest, but only if <paramref name="sessionId"/> is still
    /// the live session; returns false otherwise (a request made in one session is never delivered in
    /// another).
    /// </summary>
    public bool SendViewSettings(Guid sessionId, Message message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        if (!ViewSettingsProtocol.IsAppToPlugin(message))
            throw new ArgumentException($"{message.Type} is not an app-to-plugin view-settings message.", nameof(message));
        var ch = _viewSettings;
        if (ch is null || ch.SessionId != sessionId) return false;
        Trace(message, true);
        return ch.Connection.Send(message);
    }

    private void OpenViewSettingsChannel(PipeConnection conn, Guid sessionId) => _viewSettings = new ViewSettingsChannel(conn, sessionId);

    private void CloseViewSettingsChannel(PipeConnection conn)
    {
        var ch = _viewSettings;
        if (ch is not null && ch.Connection == conn) _viewSettings = null;
    }

    /// <summary>Returns true if the message was a named-view message (handled or deliberately dropped).</summary>
    private bool TryDispatchViewSettings(Message m)
    {
        if (!ViewSettingsProtocol.IsViewSettings(m.Type)) return false;
        var ch = _viewSettings;
        if (ch is null || !ViewSettingsProtocol.IsPluginToApp(m))
        {
            Log($"ignoring {m.Type}: {(ch is null ? "no session" : "wrong direction")}");
            return true;
        }
        try { ViewSettingsReceived?.Invoke(ch.SessionId, m); }
        catch (Exception e) { Log($"ViewSettingsReceived handler: {e}"); } // never disturbs scene sync
        return true;
    }
}
