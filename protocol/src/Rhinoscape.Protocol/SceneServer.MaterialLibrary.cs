namespace Rhinoscape.Protocol;

// Material library (messages 60-64) on the plugin side. Independent of the SceneSender and of the
// named-view channel: these messages carry no revision and are never part of a batch.
public sealed partial class SceneServer
{
    /// <summary>
    /// The app asked for a library material to be assigned, in the session with the given id (the
    /// request's own SessionId has already been checked against it). Raised on the connection's
    /// receive thread: marshal to Rhino's UI thread, and check the session is still live there,
    /// before touching the document.
    /// </summary>
    public event Action<Guid, MaterialAssign>? MaterialAssignRequested;

    /// <summary>
    /// Sends MaterialAssignResult or SelectionCount to the app, but only if
    /// <paramref name="sessionId"/> is still the connected session. Returns false otherwise.
    /// </summary>
    public bool SendMaterialLibrary(Guid sessionId, Message message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        if (!MaterialLibraryProtocol.IsPluginToApp(message))
            throw new ArgumentException($"{message.Type} is not a plugin-to-app material-library message.", nameof(message));
        var s = _current;
        if (s is null || s.Sender.SessionId != sessionId) return false;
        Send(s.Connection, message);
        return s.Connection.IsConnected;
    }

    /// <summary>Returns true if the message was a material-library message (handled or deliberately dropped).</summary>
    private bool TryHandleMaterialLibrary(Guid sessionId, Message m)
    {
        if (!MaterialLibraryProtocol.IsMaterialLibrary(m.Type)) return false;
        if (m is not MaterialAssign request)
        {
            Log($"ignoring {m.Type} from the app (wrong direction)");
            return true;
        }
        if (request.SessionId != sessionId)
        {
            // Made for an earlier session (e.g. queued across a reconnect): never apply it here.
            var s = _current;
            if (s is not null && s.Sender.SessionId == sessionId)
                Send(s.Connection, new MaterialAssignResult
                {
                    RequestId = request.RequestId,
                    Status = MaterialAssignStatus.StaleSession,
                    Message = "The request was made in an earlier session; nothing changed.",
                });
            return true;
        }
        try { MaterialAssignRequested?.Invoke(sessionId, request); }
        catch (Exception e) { Log($"MaterialAssignRequested handler: {e}"); }
        return true;
    }
}
