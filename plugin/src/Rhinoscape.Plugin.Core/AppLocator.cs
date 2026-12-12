namespace Rhinoscape.Plugin.Core;

public sealed record AppLocation(string? Path, string Source, IReadOnlyList<string> Tried)
{
    public bool Found => Path != null;
}

/// <summary>
/// Finds the rhinoscape app executable: the "AppPath" plugin setting first, then folders
/// next to the plugin, then the newest dev build under app/src/Rhinoscape.App/bin in the
/// repository the plugin was built from, then the per-user installer's fixed folder
/// (%LOCALAPPDATA%\Programs\rhinoscape, see packaging/README.md).
/// </summary>
public static class AppLocator
{
    public const string ExeName = "Rhinoscape.App.exe";

    /// <summary>
    /// Install folder of the per-user Windows installer, relative to %LOCALAPPDATA%. The MSI
    /// keeps this folder fixed (its directory id is private, so it cannot be redirected on the
    /// msiexec command line) so the plugin can find the app without a setting.
    /// </summary>
    public static readonly string InstalledRelativeDir = System.IO.Path.Combine("Programs", "rhinoscape");

    public static AppLocation Resolve(string? configuredPath, string pluginDirectory) =>
        Resolve(configuredPath, pluginDirectory, DefaultLocalAppData());

    /// <param name="configuredPath">AppPath setting or override: an exe or the folder holding it.</param>
    /// <param name="pluginDirectory">Folder of the loaded plugin assembly.</param>
    /// <param name="localAppData">%LOCALAPPDATA% (or null to skip the installed location); a parameter for tests.</param>
    public static AppLocation Resolve(string? configuredPath, string pluginDirectory, string? localAppData)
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

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var installed = Path.Combine(Path.GetFullPath(localAppData!.Trim()), InstalledRelativeDir, ExeName);
            tried.Add(installed);
            if (File.Exists(installed)) return new AppLocation(installed, "installed", tried);
        }

        return new AppLocation(null, "none", tried);
    }

    private static string? DefaultLocalAppData()
    {
        try
        {
            var p = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(p) ? null : p;
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }
}
