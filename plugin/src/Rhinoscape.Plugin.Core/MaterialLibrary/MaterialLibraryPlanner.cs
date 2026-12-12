using System.Globalization;
using System.Text;
using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin.Core.MaterialLibrary;

public enum LibraryTextureSlot { BaseColor, Roughness, Normal }

/// <summary>
/// One bitmap of a library material. Rhino maps it with WCS box projection; the repeat is per
/// metre of model (RenderTexture.SetRepeat semantics for WCS projections), so the texture keeps its
/// real-world size in every unit system.
/// </summary>
public sealed record LibraryTexture(LibraryTextureSlot Slot, string Path, double RepeatPerMetreX, double RepeatPerMetreY);

/// <summary>Everything the Rhino side needs to create the PBR material; no RhinoCommon types.</summary>
public sealed record LibraryMaterialPlan
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>First line of the material's notes; identifies a material created from this exact library entry.</summary>
    public string Marker { get; init; } = "";
    public string Notes { get; init; } = "";
    /// <summary>sRGB 0..1 (Rhino PBR colours are display-referred).</summary>
    public Color3 BaseColor { get; init; }
    public double Metallic { get; init; }
    public double Roughness { get; init; }
    public double Specular { get; init; }
    public double Opacity { get; init; } = 1;
    public double OpacityIor { get; init; } = 1.5;
    public double OpacityRoughness { get; init; }
    public IReadOnlyList<LibraryTexture> Textures { get; init; } = Array.Empty<LibraryTexture>();
}

/// <summary>A request that failed validation: the status and message to send back.</summary>
public sealed record AssignRejection(MaterialAssignStatus Status, string Message);

/// <summary>
/// Validation and planning for <see cref="MaterialAssign"/> requests. Pure functions over the
/// catalogue and the file system; the Rhino side only executes a validated plan.
/// </summary>
public static class MaterialLibraryPlanner
{
    public const string MarkerPrefix = "rhinoscape-library:";
    /// <summary>Folder of the library next to the app executable.</summary>
    public const string FolderName = "Materials";

    /// <summary>Library folder for an app executable path, or null if it holds no library.json.</summary>
    public static string? LibraryRootForApp(string? appExePath)
    {
        if (string.IsNullOrEmpty(appExePath)) return null;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(appExePath));
            if (dir is null) return null;
            var root = Path.Combine(dir, FolderName);
            return File.Exists(Path.Combine(root, MaterialCatalog.FileName)) ? root : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Checks a request against the live session and the plugin's catalogue. Returns null when the
    /// request may proceed (target-specific checks happen on the Rhino side).
    /// </summary>
    public static AssignRejection? Validate(MaterialAssign request, Guid liveSessionId, MaterialCatalog? catalog)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (request.SessionId == Guid.Empty || request.SessionId != liveSessionId)
            return new(MaterialAssignStatus.StaleSession, "The request was made in an earlier session; nothing changed.");
        if (!MaterialCatalog.IsValidKey(request.MaterialKey))
            return new(MaterialAssignStatus.Invalid, "Invalid material key.");
        if (request.Target == MaterialTargetKind.Ray &&
            !ScenePicker.IsValidRay(ToVec(request.RayOrigin), ToVec(request.RayDirection)))
            return new(MaterialAssignStatus.Invalid, "Invalid drop position.");
        if (catalog is null)
            return new(MaterialAssignStatus.LibraryUnavailable, "Rhino cannot find the material library. Check the rhinoscape app installation.");
        if (!string.Equals(request.CatalogDigest, catalog.Digest, StringComparison.Ordinal))
            return new(MaterialAssignStatus.CatalogMismatch, "The app and the Rhino plugin come from different builds; update both.");
        if (catalog.Find(request.MaterialKey) is null)
            return new(MaterialAssignStatus.UnknownMaterial, $"'{request.MaterialKey}' is not in the material library.");
        return null;
    }

    /// <summary>
    /// Resolves and verifies the material's files (listed name, inside the library folder, SHA-256
    /// matches) and builds the plan. Never touches a path that is not in the catalogue.
    /// </summary>
    public static LibraryMaterialPlan? TryPlan(string libraryRoot, LibraryMaterial m, out AssignRejection? rejection)
    {
        rejection = null;
        var textures = new List<LibraryTexture>();
        foreach (var (slot, file) in new[]
                 {
                     (LibraryTextureSlot.BaseColor, m.ColorMap),
                     (LibraryTextureSlot.Roughness, m.RoughnessMap),
                     (LibraryTextureSlot.Normal, m.NormalMap),
                 })
        {
            if (file is null) continue;
            var path = MaterialCatalog.ResolveFile(libraryRoot, m, file);
            if (path is null || !MaterialCatalog.VerifyFile(path, m.Files[file]))
            {
                rejection = new(MaterialAssignStatus.LibraryUnavailable, $"The files of '{m.Name}' are missing or changed. Reinstall the rhinoscape app.");
                return null;
            }
            textures.Add(new LibraryTexture(slot, path, 1.0 / m.SizeX, 1.0 / m.SizeY));
        }
        var marker = Marker(m);
        return new LibraryMaterialPlan
        {
            Key = m.Key,
            Name = m.Name,
            Marker = marker,
            Notes = BuildNotes(m, marker),
            BaseColor = m.BaseColor,
            Metallic = m.Metallic,
            Roughness = m.Roughness,
            Specular = m.Specular,
            Opacity = m.Opacity,
            OpacityIor = m.Ior,
            OpacityRoughness = m.OpacityRoughness,
            Textures = textures,
        };
    }

    /// <summary>
    /// "rhinoscape-library:&lt;key&gt;:&lt;fingerprint&gt;" — the fingerprint covers the parameters and
    /// file digests, so a changed library entry creates a new material instead of reusing an old one.
    /// </summary>
    public static string Marker(LibraryMaterial m)
    {
        var sb = new StringBuilder();
        sb.Append(m.Key).Append('|');
        foreach (var v in new double[] { m.BaseColor.R, m.BaseColor.G, m.BaseColor.B, m.Metallic, m.Roughness, m.Specular, m.Opacity, m.Ior, m.OpacityRoughness, m.SizeX, m.SizeY })
            sb.Append(v.ToString("R", CultureInfo.InvariantCulture)).Append('|');
        foreach (var kv in m.Files.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('|');
        sb.Append(m.ColorMap).Append('|').Append(m.RoughnessMap).Append('|').Append(m.NormalMap);
        var fp = MaterialCatalog.Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString())).Substring(0, 16);
        return MarkerPrefix + m.Key + ":" + fp;
    }

    /// <summary>True if a material's notes start with this marker (the material came from this library entry).</summary>
    public static bool NotesMatch(string? notes, string marker)
    {
        if (string.IsNullOrEmpty(notes)) return false;
        int end = notes!.IndexOfAny(new[] { '\r', '\n' });
        var first = (end < 0 ? notes : notes.Substring(0, end)).Trim();
        return string.Equals(first, marker, StringComparison.Ordinal);
    }

    private static string BuildNotes(LibraryMaterial m, string marker)
    {
        var sb = new StringBuilder();
        sb.AppendLine(marker);
        sb.Append("From the rhinoscape material library");
        if (m.Source.Url != null)
            sb.Append($": {m.Source.Title ?? m.Source.Asset} by {m.Source.Authors} ({m.Source.Name}, {m.Source.Url})");
        sb.AppendLine($", licence {m.Source.License}.");
        sb.Append(string.Format(CultureInfo.InvariantCulture, "Real-world tile {0:0.###} x {1:0.###} m, WCS box mapping.", m.SizeX, m.SizeY));
        if (m.Source.ScaleNote != null) sb.Append(" Size estimated.");
        return sb.ToString();
    }

    private static Vec3 ToVec(Vector3d v) => new(v.X, v.Y, v.Z);
}

/// <summary>
/// Caches the catalogue of one library folder; reloads when library.json changes. Thread-safe.
/// </summary>
public sealed class MaterialCatalogCache
{
    private readonly object _gate = new();
    private string? _root;
    private DateTime _stamp;
    private long _length;
    private MaterialCatalog? _catalog;

    /// <summary>Last load error, for logs.</summary>
    public string? LastError { get; private set; }

    public MaterialCatalog? Get(string? libraryRoot)
    {
        lock (_gate)
        {
            if (libraryRoot is null) { LastError = "no library folder"; return null; }
            try
            {
                var info = new FileInfo(Path.Combine(libraryRoot, MaterialCatalog.FileName));
                if (!info.Exists) { LastError = info.FullName + " not found"; _catalog = null; return null; }
                if (_catalog != null && _root == libraryRoot && info.LastWriteTimeUtc == _stamp && info.Length == _length) return _catalog;
                _catalog = MaterialCatalog.Load(libraryRoot);
                (_root, _stamp, _length, LastError) = (libraryRoot, info.LastWriteTimeUtc, info.Length, null);
                return _catalog;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
            {
                LastError = e.Message;
                _catalog = null;
                return null;
            }
        }
    }
}
