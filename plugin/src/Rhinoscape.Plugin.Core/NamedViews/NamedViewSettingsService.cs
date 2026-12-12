using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin.Core.NamedViews;

/// <summary>The document side of named-view settings: the named view table, the active camera and document data strings.</summary>
public interface INamedViewDocument
{
    IReadOnlyList<NamedViewInfo> NamedViews();
    /// <summary>The active viewport's camera, or null if there is none.</summary>
    CameraPose? ActiveCamera();
    string? ReadData(string entry);
    /// <summary>Writes one data string in <see cref="ViewSettingsFormat.Section"/>. Marks the document modified; never saves it to disk.</summary>
    void WriteData(string entry, string value);
    void DeleteData(string entry);
}

/// <summary>
/// Plugin-side logic of design doc F10 (settings per Rhino named view, stored in the .3dm).
/// Rhino-independent and single-threaded: call everything on Rhino's UI thread.
///
/// Rules that keep it session-bound and loop-free:
/// <list type="bullet">
/// <item>Everything is sent to one session id; requests from any other session are ignored, and
/// a reply goes only to the session that asked.</item>
/// <item>The document is written only on an explicit <see cref="ViewSettingsSave"/>, and not at
/// all when it already holds the same value. Polling and requests only read.</item>
/// <item>Unsolicited <see cref="ViewSettingsApply"/> is sent only when the matched named view
/// changes (or once at session start), never in reaction to a save, and the app never answers
/// an Apply, so a save cannot bounce back as an apply and vice versa.</item>
/// </list>
/// </summary>
public sealed class NamedViewSettingsService
{
    private readonly INamedViewDocument _doc;
    private readonly Func<Guid, Message, bool> _send;
    private readonly Action<string>? _log;
    private Guid? _session;
    private bool _sessionFresh;
    private NamedViewList? _lastList;
    private string? _lastMatch;

    /// <param name="doc">Document that owns the views.</param>
    /// <param name="send">Returns false if the target session has disconnected.</param>
    /// <param name="log">Optional diagnostics.</param>
    public NamedViewSettingsService(INamedViewDocument doc, Func<Guid, Message, bool> send, Action<string>? log = null)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _log = log;
    }

    public Guid? CurrentSession => _session;

    public void SessionStarted(Guid sessionId)
    {
        _session = sessionId;
        _sessionFresh = true;
        _lastList = null;
        _lastMatch = null;
        Poll();
    }

    public void SessionEnded(Guid sessionId)
    {
        if (_session != sessionId) return;
        _session = null;
        _lastList = null;
    }

    /// <summary>
    /// Sends the named view list if it changed, and an Apply when the active viewport has moved
    /// onto a named view that has settings. Cheap; call it from the idle/camera tick.
    /// </summary>
    public void Poll()
    {
        if (_session is not Guid session) return;
        var views = _doc.NamedViews();
        var stored = new Dictionary<NamedViewInfo, ViewSettings?>();
        ViewSettings? Stored(NamedViewInfo v)
        {
            if (!stored.TryGetValue(v, out var s)) stored[v] = s = Load(v, views);
            return s;
        }

        var camera = _doc.ActiveCamera();
        var match = camera is CameraPose c ? NamedViewMatcher.Match(c, views) : null;

        var list = new NamedViewList { ActiveView = match?.Name };
        foreach (var v in views) list.Views.Add(new NamedViewEntry { Name = v.Name, HasSettings = Stored(v) != null });
        if (_lastList == null || !SameList(_lastList, list))
        {
            if (!_send(session, list)) return; // session gone; SessionEnded follows
            _lastList = list;
        }

        bool fresh = _sessionFresh;
        bool moved = match?.Name != _lastMatch;
        _sessionFresh = false;
        // A detour through an unnamed viewport must not erase unsaved look adjustments.
        if (match != null) _lastMatch = match.Name;
        if (match != null && (fresh || moved) && Stored(match) is ViewSettings settings)
        {
            var reason = fresh ? ViewSettingsReason.SessionStart : ViewSettingsReason.ViewRestored;
            _log?.Invoke($"named view '{match.Name}' is active; sending its settings ({reason})");
            _send(session, new ViewSettingsApply { RequestId = 0, Reason = reason, ViewName = match.Name, Settings = settings });
        }
    }

    /// <summary>Handles ViewSettingsSave / ViewSettingsRequest from the app.</summary>
    public void Handle(Guid sessionId, Message message)
    {
        if (_session != sessionId)
        {
            _log?.Invoke($"ignoring {message.Type} from stale session {sessionId:N}");
            return;
        }
        switch (message)
        {
            case ViewSettingsSave save: HandleSave(sessionId, save); break;
            case ViewSettingsRequest req: HandleRequest(sessionId, req); break;
        }
    }

    private void HandleSave(Guid session, ViewSettingsSave save)
    {
        var views = _doc.NamedViews();
        var view = Find(views, save.ViewName);
        if (view == null)
        {
            Reply(session, save.RequestId, ViewSettingsStatus.NotFound, save.ViewName, $"The document has no named view '{save.ViewName}'.");
            return;
        }
        ViewSettingsStatus status;
        try
        {
            var (primary, fallback) = Entries(view, views);
            // Save can also delete the legacy name entry during migration. Protect both keys.
            foreach (var key in new[] { primary, fallback })
            {
                if (key != null && _doc.ReadData(key) is { } raw && !ViewSettingsFormat.TryParse(raw, out _, out _))
                {
                    Reply(session, save.RequestId, ViewSettingsStatus.Failed, view.Name,
                        "Existing settings are unreadable or from another version. Nothing changed.");
                    return;
                }
            }
            if (save.Remove)
            {
                bool any = false;
                foreach (var e in new[] { primary, fallback })
                {
                    if (e == null || _doc.ReadData(e) == null) continue;
                    _doc.DeleteData(e);
                    any = true;
                }
                status = any ? ViewSettingsStatus.Removed : ViewSettingsStatus.NotFound;
            }
            else
            {
                string text = ViewSettingsFormat.Serialize(view.Name, save.Settings);
                bool fallbackPresent = fallback != null && _doc.ReadData(fallback) != null;
                if (_doc.ReadData(primary) == text && !fallbackPresent) status = ViewSettingsStatus.Unchanged;
                else
                {
                    _doc.WriteData(primary, text);
                    if (fallbackPresent) _doc.DeleteData(fallback!); // migrate a name-keyed entry to the id key
                    status = ViewSettingsStatus.Saved;
                }
            }
        }
        catch (Exception e)
        {
            _log?.Invoke($"saving settings for '{view.Name}' failed: {e.Message}");
            Reply(session, save.RequestId, ViewSettingsStatus.Failed, view.Name, e.Message);
            return;
        }
        _log?.Invoke($"named view '{view.Name}': {status}");
        Reply(session, save.RequestId, status, view.Name, status switch
        {
            ViewSettingsStatus.Saved => "Saved in the document. Save the .3dm in Rhino to keep it.",
            ViewSettingsStatus.Unchanged => "The document already holds these settings.",
            ViewSettingsStatus.Removed => "Removed from the document.",
            _ => "No settings were stored for this view.",
        });
        Poll(); // HasSettings changed
    }

    private void HandleRequest(Guid session, ViewSettingsRequest req)
    {
        var views = _doc.NamedViews();
        var view = Find(views, req.ViewName);
        if (view == null)
        {
            Reply(session, req.RequestId, ViewSettingsStatus.NotFound, req.ViewName, $"The document has no named view '{req.ViewName}'.");
            return;
        }
        var settings = Load(view, views);
        if (settings == null)
        {
            Reply(session, req.RequestId, ViewSettingsStatus.NotFound, view.Name, "No settings are stored for this view.");
            return;
        }
        _send(session, new ViewSettingsApply { RequestId = req.RequestId, Reason = ViewSettingsReason.Requested, ViewName = view.Name, Settings = settings });
    }

    private void Reply(Guid session, uint requestId, ViewSettingsStatus status, string view, string text) =>
        _send(session, new ViewSettingsResult { RequestId = requestId, Status = status, ViewName = view, Message = text });

    private static NamedViewInfo? Find(IReadOnlyList<NamedViewInfo> views, string name)
    {
        foreach (var v in views) if (string.Equals(v.Name, name, StringComparison.Ordinal)) return v;
        foreach (var v in views) if (string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    /// <summary>Primary entry (by id if the id is set and unique in the table, else by name) and the name entry as fallback.</summary>
    private static (string Primary, string? Fallback) Entries(NamedViewInfo view, IReadOnlyList<NamedViewInfo> views)
    {
        string byName = ViewSettingsFormat.EntryForName(view.Name);
        if (view.Id == Guid.Empty) return (byName, null);
        int sharing = 0;
        foreach (var v in views) if (v.Id == view.Id) sharing++;
        return sharing == 1 ? (ViewSettingsFormat.EntryForId(view.Id), byName) : (byName, null);
    }

    private ViewSettings? Load(NamedViewInfo view, IReadOnlyList<NamedViewInfo> views)
    {
        var (primary, fallback) = Entries(view, views);
        foreach (var e in new[] { primary, fallback })
        {
            if (e == null) continue;
            var text = _doc.ReadData(e);
            if (text == null) continue;
            if (ViewSettingsFormat.TryParse(text, out _, out var s)) return s;
            _log?.Invoke($"ignoring unreadable settings for named view '{view.Name}' ({e})");
        }
        return null;
    }

    private static bool SameList(NamedViewList a, NamedViewList b) =>
        a.ActiveView == b.ActiveView && a.Views.SequenceEqual(b.Views);
}
