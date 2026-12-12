using System.Reflection;
using System.Runtime.InteropServices;

namespace Rhinoscape.App.Interop;

/// <summary>
/// Locates and loads rhinoscape_core.dll. Search order:
/// 1. the directory given with <c>--core &lt;dir&gt;</c> (or RHINOSCAPE_CORE_DIR),
/// 2. next to the app,
/// 3. the dev build tree: <c>&lt;repo&gt;/core/build/**</c>, newest file wins.
/// A candidate that fails to load (e.g. a copy missing its dependencies) is
/// skipped and the next one is tried.
/// </summary>
public static class CoreLibrary
{
    public const string FileName = "rhinoscape_core.dll";

    /// <summary>Accepted file names: MSVC builds produce rhinoscape_core.dll, MinGW/zig builds add a lib prefix.</summary>
    public static readonly string[] FileNames = [FileName, "lib" + FileName];

    private static readonly object Gate = new();
    private static bool _resolverInstalled;
    private static nint _handle;
    private static string? _explicitDir;

    /// <summary>Full path of the loaded DLL, or null if not loaded yet.</summary>
    public static string? LoadedPath { get; private set; }

    /// <summary>Why the last load attempt failed (for diagnostics).</summary>
    public static string? LastLoadError { get; private set; }

    /// <summary>Directory from <c>--core</c>. Must be set before the first P/Invoke.</summary>
    public static void SetExplicitDirectory(string? dir) => _explicitDir = string.IsNullOrWhiteSpace(dir) ? null : Path.GetFullPath(dir);

    public static void InstallResolver()
    {
        lock (Gate)
        {
            if (_resolverInstalled) return;
            NativeLibrary.SetDllImportResolver(typeof(CoreLibrary).Assembly, Resolve);
            _resolverInstalled = true;
        }
    }

    /// <summary>Tries to load the core now. Returns false (no exception) when it cannot be found.</summary>
    public static bool TryLoad()
    {
        InstallResolver();
        return Load() != 0;
    }

    private static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        => libraryName == NativeMethods.LibraryName ? Load() : 0;

    private static nint Load()
    {
        lock (Gate)
        {
            if (_handle != 0) return _handle;
            var errors = new List<string>();
            foreach (var candidate in Candidates())
            {
                if (!File.Exists(candidate)) continue;
                try
                {
                    _handle = NativeLibrary.Load(candidate);
                    LoadedPath = candidate;
                    LastLoadError = null;
                    return _handle;
                }
                catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
                {
                    errors.Add($"{candidate}: {ex.Message}");
                }
            }
            LastLoadError = errors.Count > 0
                ? string.Join(Environment.NewLine, errors)
                : $"{FileName} not found (use --core <dir>, place it next to the app, or build core/).";
            return 0;
        }
    }

    public static IEnumerable<string> Candidates()
    {
        var dir = _explicitDir ?? Environment.GetEnvironmentVariable("RHINOSCAPE_CORE_DIR");
        if (!string.IsNullOrWhiteSpace(dir))
            foreach (var name in FileNames) yield return Path.Combine(dir, name);

        foreach (var name in FileNames) yield return Path.Combine(AppContext.BaseDirectory, name);

        foreach (var dev in DevBuildCandidates()) yield return dev;
    }

    /// <summary>All core DLLs (either file name) under &lt;repo&gt;/core/build, newest first.</summary>
    public static IEnumerable<string> DevBuildCandidates()
    {
        var root = FindRepoRoot(AppContext.BaseDirectory);
        if (root is null) return [];
        var build = Path.Combine(root, "core", "build");
        if (!Directory.Exists(build)) return [];
        try
        {
            return FileNames
                .SelectMany(name => Directory.EnumerateFiles(build, name, SearchOption.AllDirectories))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    /// <summary>Walks up from <paramref name="start"/> to the folder holding rhinoscape.slnx.</summary>
    public static string? FindRepoRoot(string start)
    {
        for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "rhinoscape.slnx"))) return d.FullName;
        return null;
    }
}
