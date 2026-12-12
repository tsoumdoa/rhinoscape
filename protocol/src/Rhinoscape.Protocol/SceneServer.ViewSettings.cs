namespace Rhinoscape.Protocol;

// Named-view settings (messages 70-74) on the plugin side. Independent of the SceneSender:
// these messages carry no revision and are never part of a batch.
public sealed partial class SceneServer
{
    /// <summary>
    /// The app sent ViewSettingsSave or ViewSettingsRequest in the given session. Raised on the
    /// connection's receive thread; marshal to the UI thread before touching the document.
    /// </summary>
    public event Action<Guid, Message>? ViewSettingsReceived;

    /// <summary>
    /// Sends NamedViewList, ViewSettingsApply or ViewSettingsResult to the app, but only if
    /// <paramref name="sessionId"/> is still the connected session. Returns false otherwise.
    /// </summary>
    public bool SendViewSettings(Guid sessionId, Message message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        if (!ViewSettingsProtocol.IsPluginToApp(message))
            throw new ArgumentException($"{message.Type} is not a plugin-to-app view-settings message.", nameof(message));
        var s = _current;
        if (s is null || s.Sender.SessionId != sessionId) return false;
        Send(s.Connection, message);
        return s.Connection.IsConnected;
    }

    /// <summary>Returns true if the message was a named-view message (handled or deliberately dropped).</summary>
    private bool TryHandleViewSettings(Guid sessionId, Message m)
    {
        if (!ViewSettingsProtocol.IsViewSettings(m.Type)) return false;
        if (!ViewSettingsProtocol.IsAppToPlugin(m))
        {
            Log($"ignoring {m.Type} from the app (wrong direction)");
            return true;
        }
        try { ViewSettingsReceived?.Invoke(sessionId, m); }
        catch (Exception e) { Log($"ViewSettingsReceived handler: {e}"); }
        return true;
    }
}
