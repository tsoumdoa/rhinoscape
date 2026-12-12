using Rhino;
using Rhino.Commands;

namespace Rhinoscape.Plugin.Commands;

/// <summary>Stops live sync for the active document; the app receives Goodbye.</summary>
public sealed class RhinoscapeCloseCommand : Command
{
    public override string EnglishName => "RhinoscapeClose";

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var session = Session.Find(doc.RuntimeSerialNumber);
        if (session == null)
        {
            Log.Info("no session to close");
            return Result.Nothing;
        }
        session.Close("closed in Rhino");
        return Result.Success;
    }
}
