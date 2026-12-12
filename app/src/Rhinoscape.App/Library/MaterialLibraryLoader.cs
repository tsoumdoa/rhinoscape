using Rhinoscape.Protocol;

namespace Rhinoscape.App.Library;

/// <summary>The app's installed copy of the material library: the Materials folder next to the executable.</summary>
public sealed record LoadedLibrary(MaterialCatalog? Catalog, string? Root, string? Error)
{
    public const string FolderName = "Materials";

    public static LoadedLibrary Load(string? baseDirectory = null)
    {
        var root = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, FolderName);
        try
        {
            return new LoadedLibrary(MaterialCatalog.Load(root), root, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            return new LoadedLibrary(null, root, e is FileNotFoundException ? "The material library is not installed with this build." : "The material library could not be read: " + e.Message);
        }
    }
}
