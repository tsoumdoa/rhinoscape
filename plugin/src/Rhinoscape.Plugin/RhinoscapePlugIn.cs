using System.IO;
using Rhino;
using Rhino.PlugIns;
using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin;

public sealed class RhinoscapePlugIn : PlugIn
{
    public const string AppPathSetting = "AppPath";

    public RhinoscapePlugIn() => Instance = this;

    public static RhinoscapePlugIn? Instance { get; private set; }

    protected override LoadReturnCode OnLoad(ref string errorMessage)
    {
        Log.Info($"plugin loaded: {GetType().Assembly.Location} on {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, Rhino {RhinoApp.Version}");
        return LoadReturnCode.Success;
    }

    protected override void OnShutdown()
    {
        Session.CloseAll("Rhino exiting");
        base.OnShutdown();
    }

    /// <summary>
    /// App executable: RHINOSCAPE_APP_PATH environment variable (dev and smoke tests), then the
    /// AppPath plugin setting, then next to the plugin, then the repo's dev build.
    /// </summary>
    public AppLocation LocateApp()
    {
        var env = System.Environment.GetEnvironmentVariable("RHINOSCAPE_APP_PATH");
        var configured = !string.IsNullOrWhiteSpace(env) ? env : Settings.GetString(AppPathSetting, "");
        var dir = Path.GetDirectoryName(Assembly.Location) ?? ".";
        return AppLocator.Resolve(configured, dir);
    }
}
