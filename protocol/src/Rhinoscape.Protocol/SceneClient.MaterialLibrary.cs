namespace Rhinoscape.Protocol;

// Material library (messages 60-64) on the app side. Kept apart from the scene sync and the
// named-view channel: these messages never touch the receiver, revisions or the sink.
public sealed partial class SceneClient
{
    private sealed class MaterialLibraryChannel
    {
        public MaterialLibraryChannel(PipeConnection connection, Guid sessionId) { Connection = connection; SessionId = sessionId; }
        public PipeConnection Connection { get; }
        public Guid SessionId { get; }
    }

    private volatile MaterialLibraryChannel? _materialLibrary;

    /// <summary>
    /// A MaterialAssignResult arrived for the session with the given id. Raised on the receive
    /// thread; handlers must ignore sessions they consider stale.
    /// </summary>
    public event Action<Guid, MaterialAssignResult>? MaterialAssignCompleted;

    /// <summary>Rhino's selection count changed (or a session started). Raised on the receive thread.</summary>
    public event Action<Guid, SelectionCount>? SelectionCountReceived;

    /// <summary>
    /// Sends a MaterialAssign, but only if its <see cref="MaterialAssign.SessionId"/> is the live
    /// session; returns false otherwise (a request made in one session is never delivered in another).
    /// </summary>
    public bool SendMaterialAssign(MaterialAssign request)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        var ch = _materialLibrary;
        if (ch is null || ch.SessionId != request.SessionId) return false;
        Trace(request, true);
        return ch.Connection.Send(request);
    }

    private void OpenMaterialLibraryChannel(PipeConnection conn, Guid sessionId) => _materialLibrary = new MaterialLibraryChannel(conn, sessionId);

    private void CloseMaterialLibraryChannel(PipeConnection conn)
    {
        var ch = _materialLibrary;
        if (ch is not null && ch.Connection == conn) _materialLibrary = null;
    }

    /// <summary>Returns true if the message was a material-library message (handled or deliberately dropped).</summary>
    private bool TryDispatchMaterialLibrary(Message m)
    {
        if (!MaterialLibraryProtocol.IsMaterialLibrary(m.Type)) return false;
        var ch = _materialLibrary;
        try
        {
            switch (m)
            {
                case MaterialAssignResult result when ch is not null:
                    MaterialAssignCompleted?.Invoke(ch.SessionId, result);
                    break;
                case SelectionCount count when ch is not null:
                    SelectionCountReceived?.Invoke(ch.SessionId, count);
                    break;
                default:
                    Log($"ignoring {m.Type}: {(ch is null ? "no session" : "wrong direction")}");
                    break;
            }
        }
        catch (Exception e) { Log($"material library handler: {e}"); } // never disturbs scene sync
        return true;
    }
}
