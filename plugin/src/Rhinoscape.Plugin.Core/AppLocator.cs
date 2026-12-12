namespace Rhinoscape.Plugin.Core;

public sealed record AppLocation(string? Path, string Source, IReadOnlyList<string> Tried)
{
    public bool Found => Path != null;
}

/// <summary>
/// Finds the rhinoscape app executable: the "AppPath" plugin setting first, then folders
/// next to the plugin (installed layout), then the newest dev build under
/// app/src/Rhinoscape.App/bin in the repository the plugin was built from.
/// </summary>
public static class AppLocator
{
    public const string ExeName = "Rhinoscape.App.exe";

    public static AppLocation Resolve(string? configuredPath, string pluginDirectory)
    {
        var tried = new List<string>();

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var p = configuredPath!.Trim().Trim('"');
            var candidate = Directory.Exists(p) ? Path.Combine(p, ExeName) : p;
            tried.Add(candidate);
            if (File.Exists(candidate)) return new AppLocation(Path.GetFullPath(candidate), "setting", tried);
        }

        var dir = Path.GetFullPath(pluginDirectory);
        var parent = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var siblings = new List<string> { Path.Combine(dir, ExeName), Path.Combine(dir, "app", ExeName) };
        if (parent != null) siblings.Add(Path.Combine(parent, "app", ExeName));
        foreach (var s in siblings)
        {
            tried.Add(s);
            if (File.Exists(s)) return new AppLocation(s, "sibling", tried);
        }

        for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
        {
            if (!File.Exists(Path.Combine(d.FullName, "rhinoscape.slnx"))) continue;
            var bin = Path.Combine(d.FullName, "app", "src", "Rhinoscape.App", "bin");
            tried.Add(Path.Combine(bin, "**", ExeName));
            if (Directory.Exists(bin))
            {
                var newest = new DirectoryInfo(bin).GetFiles(ExeName, SearchOption.AllDirectories)
                    .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                if (newest != null) return new AppLocation(newest.FullName, "dev", tried);
            }
            break;
        }

        return new AppLocation(null, "none", tried);
    }
}
