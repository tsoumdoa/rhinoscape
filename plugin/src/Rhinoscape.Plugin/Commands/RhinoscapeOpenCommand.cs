using Rhino;
using Rhino.Commands;

namespace Rhinoscape.Plugin.Commands;

/// <summary>Starts live sync for the active document and launches (or focuses) the app.</summary>
public sealed class RhinoscapeOpenCommand : Command
{
    public override string EnglishName => "RhinoscapeOpen";

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var plugin = RhinoscapePlugIn.Instance!;
        try
        {
            var app = plugin.LocateApp();
            if (!app.Found)
            {
                Log.Info("Install the matching Rhinoscape app MSI, then run RhinoscapeOpen again.");
                Log.Info($"App search paths: {string.Join(", ", app.Tried)}", commandLine: false);
                return Result.Failure;
            }
            // Open translates and commits the whole document before the pipe accepts an app.
            var session = Session.Find(doc.RuntimeSerialNumber) ?? Session.Open(plugin.Id, doc);
            session.LaunchOrFocusApp(app);
            return Result.Success;
        }
        catch (Exception ex)
        {
            Log.Error("could not open a session", ex);
            return Result.Failure;
        }
    }
}
