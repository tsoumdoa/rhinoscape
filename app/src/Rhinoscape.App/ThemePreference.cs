using Avalonia.Styling;

namespace Rhinoscape.App;

// This preference belongs to the desktop, never to a Rhino file or a named view.
internal sealed class ThemePreference(string path)
{
    public static ThemePreference Local { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhinoscape", "theme.txt"));

    public ThemeVariant Read()
    {
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() == "Dark") return ThemeVariant.Dark;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return ThemeVariant.Light;
    }

    public bool Save(ThemeVariant theme)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, theme == ThemeVariant.Dark ? "Dark" : "Light");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
