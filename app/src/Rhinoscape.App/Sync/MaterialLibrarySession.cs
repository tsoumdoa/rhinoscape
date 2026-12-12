using Avalonia.Threading;
using Rhinoscape.App.Library;
using Rhinoscape.App.ViewModels;
using Rhinoscape.Protocol;

namespace Rhinoscape.App.Sync;

/// <summary>
/// App side of design doc F8: connects the material library drawer to the plugin over messages
/// 60-62. Session-bound: a request is only sent to the session it was made in (the client checks
/// again before writing), and replies from any other session are ignored by the view model.
/// </summary>
public sealed class MaterialLibrarySession : IMaterialAssignSender
{
    private readonly SceneClient _client;
    private volatile object? _session; // boxed Guid: read from the UI thread, written from the UI thread

    private MaterialLibrarySession(SceneClient client) => _client = client;

    public Guid? Session => _session as Guid?;

    public bool Send(MaterialAssign request) => _client.SendMaterialAssign(request);

    /// <summary>Wires a client, the layer directory and the drawer; <paramref name="ui"/> posts to the UI thread.</summary>
    public static MaterialLibrarySession Attach(SceneClient client, MaterialLibraryViewModel vm, LayerDirectorySink layers, Action<Action> ui)
    {
        var link = new MaterialLibrarySession(client);
        vm.Sender = link;
        client.Connected += w => ui(() => { link._session = w.SessionId; vm.OnSession(w.SessionId); });
        client.Disconnected += _ => ui(() => { link._session = null; vm.OnSession(null); });
        client.MaterialAssignCompleted += (id, r) => ui(() => vm.OnResult(id, r));
        client.SelectionCountReceived += (id, c) => ui(() =>
        {
            // The plugin sends the count right after the session starts; it may beat Connected.
            if (link.Session is null && client.Session?.SessionId == id) { link._session = id; vm.OnSession(id); }
            vm.OnSelectionCount(id, c.Count);
        });
        layers.Changed += list => ui(() => vm.SetLayers(list));
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => vm.Tick());
        timer.Start();
        return link;
    }
}
