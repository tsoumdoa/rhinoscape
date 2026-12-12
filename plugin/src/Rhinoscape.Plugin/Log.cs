using System.Globalization;
using System.IO;
using Rhino;

namespace Rhinoscape.Plugin;

/// <summary>
/// Writes to Rhino's command line and appends to %LOCALAPPDATA%\rhinoscape\logs\plugin.log
/// (the file is what automated load tests read).
/// </summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhinoscape", "logs", "plugin.log");

    public static void Info(string message, bool commandLine = true)
    {
        if (commandLine) RhinoApp.WriteLine("rhinoscape: " + message);
        WriteFile("INFO ", message);
    }

    public static void Error(string message, Exception? ex = null)
    {
        RhinoApp.WriteLine("rhinoscape error: " + message + (ex != null ? " (" + ex.Message + ")" : ""));
        WriteFile("ERROR", message + (ex != null ? Environment.NewLine + ex : ""));
    }

    private static void WriteFile(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + level + " " + message + Environment.NewLine);
            }
        }
        catch
        {
            // logging must never take Rhino down
        }
    }
}
