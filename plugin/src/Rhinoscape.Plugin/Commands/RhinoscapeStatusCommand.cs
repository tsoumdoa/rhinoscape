using Rhino;
using Rhino.Commands;

namespace Rhinoscape.Plugin.Commands;

public sealed class RhinoscapeStatusCommand : Command
{
    public override string EnglishName => "RhinoscapeStatus";

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var plugin = RhinoscapePlugIn.Instance!;
        Log.Info($"plugin {plugin.Version} on {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {Session.All.Count} session(s)");
        var session = Session.Find(doc.RuntimeSerialNumber);
        if (session == null)
        {
            var app = plugin.LocateApp();
            Log.Info($"no session for '{doc.Name}'. Run RhinoscapeOpen. App: " + (app.Found ? $"{app.Path} ({app.Source})" : "not found"));
            return Result.Success;
        }
        session.Tick(flushQueue: true, force: true);
        foreach (var line in session.StatusLines()) Log.Info(line);
        // Replay the committed scene as a snapshot: its counts must match the incremental state above.
        session.WriteCommittedSnapshot(new LoggingSceneSink());
        return Result.Success;
    }
}
