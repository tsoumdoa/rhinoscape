using Rhinoscape.App.ViewModels;
using Rhinoscape.Protocol;

namespace Rhinoscape.App.Sync;

/// <summary>
/// App side of design doc F10: connects the named-view controls to the plugin over messages
/// 70-74. Runs on the UI thread. Bound to one session at a time: a reply is accepted only for a
/// request made in the same session, and a request is only ever sent to the session it was made
/// in. Applying settings never sends anything back, so there is no save/apply loop.
/// </summary>
public sealed class NamedViewLink : INamedViewActions
{
    private readonly MainViewModel _vm;
    private readonly Func<Guid, Message, bool> _send;
    private readonly Dictionary<uint, string> _pending = new();
    private Guid? _session;
    private uint _nextRequestId;
    private int _sessionsSeen;

    public NamedViewLink(MainViewModel vm, Func<Guid, Message, bool> send)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _send = send ?? throw new ArgumentNullException(nameof(send));
    }

    /// <summary>Wires a client to the view model; <paramref name="ui"/> posts to the UI thread.</summary>
    public static NamedViewLink Attach(SceneClient client, MainViewModel vm, Action<Action> ui)
    {
        var link = new NamedViewLink(vm, client.SendViewSettings);
        client.ViewSettingsReceived += (id, m) => ui(() => link.OnMessage(id, m));
        client.Connected += w => ui(() => link.OnSession(w.SessionId));
        client.Disconnected += _ => ui(link.OnDisconnected);
        return link;
    }

    public Guid? Session => _session;
    public int PendingRequests => _pending.Count;

    /// <summary>A session is live (from Connected, or from its first message, whichever comes first).</summary>
    public void OnSession(Guid sessionId)
    {
        if (_session == sessionId) return;
        _session = sessionId;
        _sessionsSeen++;
        _pending.Clear();
        _vm.SetNamedViews(null);
        _vm.NamedViewActions = this;
    }

    public void OnDisconnected()
    {
        _session = null;
        _pending.Clear();
        _vm.NamedViewActions = null;
        _vm.SetNamedViews(null);
    }

    public void OnMessage(Guid sessionId, Message message)
    {
        OnSession(sessionId);
        switch (message)
        {
            case NamedViewList list:
                _vm.SetNamedViews(list);
                break;

            case ViewSettingsApply apply:
                if (apply.Reason == ViewSettingsReason.Requested)
                {
                    if (!_pending.Remove(apply.RequestId)) return; // not ours (or a stale request)
                }
                else
                {
                    if (!_vm.RecallOnViewRestore) return;
                    // After a reconnect the app keeps the user's current settings.
                    if (apply.Reason == ViewSettingsReason.SessionStart && _sessionsSeen > 1) return;
                    _vm.SelectNamedView(apply.ViewName);
                }
                var skipped = _vm.ApplyViewSettings(apply.Settings);
                _vm.StatusMessage = MainViewModel.DescribeApplied(apply.ViewName, skipped);
                break;

            case ViewSettingsResult result:
                if (!_pending.Remove(result.RequestId)) return;
                _vm.StatusMessage = result.Status switch
                {
                    ViewSettingsStatus.Saved => $"Saved settings to '{result.ViewName}'. Save the model in Rhino to keep them.",
                    ViewSettingsStatus.Unchanged => $"'{result.ViewName}' already has these settings.",
                    ViewSettingsStatus.Removed => $"Removed the settings of '{result.ViewName}'.",
                    ViewSettingsStatus.NotFound => $"'{result.ViewName}': {result.Message}",
                    _ => $"Could not save '{result.ViewName}': {result.Message}",
                };
                break;
        }
    }

    public bool Save(string viewName, ViewSettings settings) =>
        Send(id => new ViewSettingsSave { RequestId = id, ViewName = viewName, Settings = settings }, viewName);

    public bool Recall(string viewName) =>
        Send(id => new ViewSettingsRequest { RequestId = id, ViewName = viewName }, viewName);

    public bool Forget(string viewName) =>
        Send(id => new ViewSettingsSave { RequestId = id, ViewName = viewName, Remove = true }, viewName);

    private bool Send(Func<uint, Message> make, string viewName)
    {
        if (_session is not Guid session) return false;
        uint id = ++_nextRequestId;
        if (id == 0) id = ++_nextRequestId; // 0 means "unsolicited"
        _pending[id] = viewName;
        if (_send(session, make(id))) return true;
        _pending.Remove(id);
        return false;
    }
}
