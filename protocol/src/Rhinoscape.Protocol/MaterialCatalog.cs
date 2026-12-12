using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Rhinoscape.Protocol;

/// <summary>Provenance of a library material (from library.json).</summary>
public sealed class LibrarySource
{
    public string Name { get; internal set; } = "";
    public string? Asset { get; internal set; }
    public string? Title { get; internal set; }
    public string? Url { get; internal set; }
    public string? Authors { get; internal set; }
    public string License { get; internal set; } = "";
    /// <summary>Set when the real-world size is an estimate.</summary>
    public string? ScaleNote { get; internal set; }
}

/// <summary>One curated material. Colours are sRGB 0..1; sizes are metres.</summary>
public sealed class LibraryMaterial
{
    public string Key { get; internal set; } = "";
    public string Name { get; internal set; } = "";
    public string Category { get; internal set; } = "";
    /// <summary>sRGB 0..1; for scanned materials, the mean colour of the colour map.</summary>
    public Color3 BaseColor { get; internal set; }
    public double Metallic { get; internal set; }
    public double Roughness { get; internal set; }
    public double Specular { get; internal set; }
    /// <summary>1 = opaque; 0 = fully transmissive (glass, water).</summary>
    public double Opacity { get; internal set; }
    public double Ior { get; internal set; }
    public double OpacityRoughness { get; internal set; }
    /// <summary>Real-world width of one texture tile, metres.</summary>
    public double SizeX { get; internal set; }
    /// <summary>Real-world height of one texture tile, metres.</summary>
    public double SizeY { get; internal set; }
    public string? ColorMap { get; internal set; }
    public string? RoughnessMap { get; internal set; }
    public string? NormalMap { get; internal set; }
    public string Swatch { get; internal set; } = "";
    /// <summary>File name → lower-case hex SHA-256, for every file of this material.</summary>
    public IReadOnlyDictionary<string, string> Files { get; internal set; } = new Dictionary<string, string>();
    public LibrarySource Source { get; internal set; } = new();
    public string Notes { get; internal set; } = "";

    public bool IsTextured => ColorMap != null || RoughnessMap != null || NormalMap != null;
    public override string ToString() => $"{Key} ({Name})";
}

/// <summary>
/// The curated material library (assets/materials/library.json). Parsed strictly: anything
/// unexpected — unknown format or version, a key or file name outside the allowed alphabet, a
/// map without a digest, a non-finite or out-of-range number — rejects the whole catalogue.
/// The app and the plugin each read their own installed copy; <see cref="Digest"/> lets them
/// confirm they read the same one.
/// </summary>
public sealed class MaterialCatalog
{
    public const string FileName = "library.json";
    public const string Format = "rhinoscape-material-library";
    public const int SupportedVersion = 1;
    private const int MaxMaterials = 256;
    private const int MaxFileBytes = 4 * 1024 * 1024;

    private readonly Dictionary<string, LibraryMaterial> _byKey;

    private MaterialCatalog(int version, string digest, List<LibraryMaterial> materials)
    {
        Version = version;
        Digest = digest;
        Materials = materials;
        _byKey = materials.ToDictionary(m => m.Key, StringComparer.Ordinal);
    }

    public int Version { get; }
    /// <summary>Lower-case hex SHA-256 of the library.json bytes.</summary>
    public string Digest { get; }
    public IReadOnlyList<LibraryMaterial> Materials { get; }

    public LibraryMaterial? Find(string key) => key != null && _byKey.TryGetValue(key, out var m) ? m : null;

    /// <summary>Reads &lt;directory&gt;/library.json. Throws <see cref="FormatException"/> or an IO exception.</summary>
    public static MaterialCatalog Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The material library is missing.", path);
        if (info.Length > MaxFileBytes) throw new FormatException("library.json is too large.");
        return Parse(File.ReadAllBytes(path));
    }

    public static MaterialCatalog Parse(byte[] json)
    {
        if (json is null) throw new ArgumentNullException(nameof(json));
        if (json.Length > MaxFileBytes) throw new FormatException("library.json is too large.");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(json); }
        catch (DecoderFallbackException e) { throw new FormatException("library.json is not valid UTF-8.", e); }
        if (text.Length > 0 && text[0] == '﻿') text = text.Substring(1);
        var root = Obj(MiniJson.Parse(text), "root");
        if (Str(root, "format") != Format) throw new FormatException("Not a rhinoscape material library.");
        int version = (int)Num(root, "version", 1, 1000);
        if (version != SupportedVersion) throw new FormatException($"Unsupported material library version {version}.");
        var list = Arr(root, "materials");
        if (list.Count == 0 || list.Count > MaxMaterials) throw new FormatException("The library must hold 1 to 256 materials.");
        var materials = new List<LibraryMaterial>(list.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            var m = ParseMaterial(Obj(item, "material"));
            if (!keys.Add(m.Key)) throw new FormatException($"Duplicate material key '{m.Key}'.");
            materials.Add(m);
        }
        return new MaterialCatalog(version, Sha256Hex(json), materials);
    }

    /// <summary>Library keys: 1-64 of a-z, 0-9 and '-', starting with a letter or digit.</summary>
    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key!.Length > 64 || key[0] == '-') return false;
        foreach (char c in key) if (!(c is >= 'a' and <= 'z' || c is >= '0' and <= '9' || c == '-')) return false;
        return true;
    }

    /// <summary>File names inside a material folder: 1-64 of a-z, 0-9, '-', '_' and '.', no "..", no path separators.</summary>
    public static bool IsValidFileName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name!.Length > 64 || name[0] == '.' || name.Contains("..")) return false;
        foreach (char c in name) if (!(c is >= 'a' and <= 'z' || c is >= '0' and <= '9' || c is '-' or '_' or '.')) return false;
        return true;
    }

    /// <summary>
    /// Full path of one of <paramref name="material"/>'s files under <paramref name="libraryRoot"/>,
    /// or null if the name is not one of its listed files or would leave the material's folder.
    /// </summary>
    public static string? ResolveFile(string libraryRoot, LibraryMaterial material, string? fileName)
    {
        if (fileName is null || !IsValidKey(material.Key) || !IsValidFileName(fileName) || !material.Files.ContainsKey(fileName)) return null;
        var root = Path.GetFullPath(libraryRoot);
        var folder = Path.GetFullPath(Path.Combine(root, material.Key));
        var full = Path.GetFullPath(Path.Combine(folder, fileName));
        string prefix = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(full) is { } dir &&
               string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar), folder.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            ? full : null;
    }

    /// <summary>True if the file exists and its SHA-256 is the one the catalogue lists.</summary>
    public static bool VerifyFile(string path, string expectedSha256)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 64L * 1024 * 1024) return false;
            using var s = info.OpenRead();
            using var sha = SHA256.Create();
            return string.Equals(Hex(sha.ComputeHash(s)), expectedSha256, StringComparison.Ordinal);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static string Sha256Hex(byte[] data)
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(data));
    }

    private static string Hex(byte[] b)
    {
        var sb = new StringBuilder(b.Length * 2);
        foreach (var x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    // ------------------------------------------------------------ parsing helpers

    private static LibraryMaterial ParseMaterial(Dictionary<string, object?> o)
    {
        var m = new LibraryMaterial { Key = Str(o, "key") };
        if (!IsValidKey(m.Key)) throw new FormatException($"Invalid material key '{m.Key}'.");
        m.Name = Text(o, "name", 80);
        m.Category = Text(o, "category", 40);
        var c = Arr(o, "baseColor");
        if (c.Count != 3) throw new FormatException($"{m.Key}: baseColor needs 3 components.");
        m.BaseColor = new Color3((float)Unit(c[0], m.Key), (float)Unit(c[1], m.Key), (float)Unit(c[2], m.Key));
        m.Metallic = Num(o, "metallic", 0, 1);
        m.Roughness = Num(o, "roughness", 0, 1);
        m.Specular = Num(o, "specular", 0, 1);
        m.Opacity = Num(o, "opacity", 0, 1);
        m.Ior = Num(o, "ior", 1, 3);
        m.OpacityRoughness = Num(o, "opacityRoughness", 0, 1);
        var size = Arr(o, "size");
        if (size.Count != 2) throw new FormatException($"{m.Key}: size needs width and height.");
        m.SizeX = Range(size[0], 0.001, 100, m.Key + ".size");
        m.SizeY = Range(size[1], 0.001, 100, m.Key + ".size");

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in Obj(Get(o, "files"), m.Key + ".files"))
        {
            if (!IsValidFileName(kv.Key)) throw new FormatException($"{m.Key}: invalid file name '{kv.Key}'.");
            var digest = kv.Value as string ?? throw new FormatException($"{m.Key}: digest of {kv.Key} must be a string.");
            if (digest.Length != 64 || digest.Any(ch => !(ch is >= '0' and <= '9' || ch is >= 'a' and <= 'f')))
                throw new FormatException($"{m.Key}: {kv.Key} needs a lower-case hex SHA-256.");
            files[kv.Key] = digest;
        }
        m.Files = files;
        string Listed(string? name, string what)
        {
            if (name is null || !IsValidFileName(name) || !files.ContainsKey(name))
                throw new FormatException($"{m.Key}: {what} '{name}' is not a listed file.");
            return name;
        }
        foreach (var kv in Obj(Get(o, "maps"), m.Key + ".maps"))
        {
            var name = Listed(kv.Value as string, kv.Key + " map");
            switch (kv.Key)
            {
                case "color": m.ColorMap = name; break;
                case "roughness": m.RoughnessMap = name; break;
                case "normal": m.NormalMap = name; break;
                default: throw new FormatException($"{m.Key}: unknown map '{kv.Key}'.");
            }
        }
        m.Swatch = Listed(Str(o, "swatch"), "swatch");

        var src = Obj(Get(o, "source"), m.Key + ".source");
        m.Source = new LibrarySource
        {
            Name = Text(src, "name", 80),
            License = Text(src, "license", 40),
            Asset = OptText(src, "asset"),
            Title = OptText(src, "title"),
            Url = OptText(src, "url"),
            Authors = OptText(src, "authors"),
            ScaleNote = OptText(src, "scaleNote"),
        };
        if (m.Source.License != "CC0-1.0") throw new FormatException($"{m.Key}: only CC0-1.0 material sources are allowed.");
        m.Notes = OptText(o, "notes") ?? "";
        return m;
    }

    private static object? Get(Dictionary<string, object?> o, string name) =>
        o.TryGetValue(name, out var v) ? v : throw new FormatException($"Missing '{name}'.");

    private static Dictionary<string, object?> Obj(object? v, string what) =>
        v as Dictionary<string, object?> ?? throw new FormatException($"{what} must be an object.");

    private static List<object?> Arr(Dictionary<string, object?> o, string name) =>
        Get(o, name) as List<object?> ?? throw new FormatException($"'{name}' must be an array.");

    private static string Str(Dictionary<string, object?> o, string name) =>
        Get(o, name) as string ?? throw new FormatException($"'{name}' must be a string.");

    private static string Text(Dictionary<string, object?> o, string name, int max)
    {
        var s = Str(o, name);
        if (s.Length == 0 || s.Length > max || s.Any(char.IsControl)) throw new FormatException($"'{name}' must be 1-{max} printable characters.");
        return s;
    }

    private static string? OptText(Dictionary<string, object?> o, string name)
    {
        if (!o.TryGetValue(name, out var v) || v is null) return null;
        if (v is not string s || s.Length > 400 || s.Any(char.IsControl)) throw new FormatException($"'{name}' must be printable text.");
        return s;
    }

    private static double Num(Dictionary<string, object?> o, string name, double lo, double hi) => Range(Get(o, name), lo, hi, name);

    private static double Unit(object? v, string what) => Range(v, 0, 1, what + ".baseColor");

    private static double Range(object? v, double lo, double hi, string what)
    {
        if (v is not double d || double.IsNaN(d) || d < lo || d > hi) throw new FormatException($"'{what}' must be a number in [{lo}, {hi}].");
        return d;
    }
}

/// <summary>
/// Minimal strict JSON reader (objects, arrays, strings, numbers, true/false/null) for the
/// material catalogue. Avoids a System.Text.Json dependency, which the plugin cannot load on
/// Rhino's .NET Framework runtime. Duplicate keys and trailing content are errors.
/// </summary>
internal sealed class MiniJson
{
    private const int MaxDepth = 32;
    private readonly string _s;
    private int _i;

    private MiniJson(string s) { _s = s; }

    public static object? Parse(string s)
    {
        var p = new MiniJson(s);
        p.Ws();
        var v = p.Value(0);
        p.Ws();
        if (p._i != s.Length) throw p.Error("trailing content");
        return v;
    }

    private FormatException Error(string what) => new($"Invalid JSON at offset {_i}: {what}.");

    private void Ws()
    {
        while (_i < _s.Length && _s[_i] is ' ' or '\t' or '\r' or '\n') _i++;
    }

    private object? Value(int depth)
    {
        if (depth > MaxDepth) throw Error("nesting too deep");
        if (_i >= _s.Length) throw Error("unexpected end");
        char c = _s[_i];
        switch (c)
        {
            case '{': return Object(depth);
            case '[': return Array(depth);
            case '"': return String();
            case 't': Literal("true"); return true;
            case 'f': Literal("false"); return false;
            case 'n': Literal("null"); return null;
            default:
                if (c == '-' || c is >= '0' and <= '9') return Number();
                throw Error($"unexpected '{c}'");
        }
    }

    private void Literal(string word)
    {
        if (string.CompareOrdinal(_s, _i, word, 0, word.Length) != 0) throw Error("bad literal");
        _i += word.Length;
    }

    private Dictionary<string, object?> Object(int depth)
    {
        var o = new Dictionary<string, object?>(StringComparer.Ordinal);
        _i++;
        Ws();
        if (_i < _s.Length && _s[_i] == '}') { _i++; return o; }
        while (true)
        {
            Ws();
            if (_i >= _s.Length || _s[_i] != '"') throw Error("expected a key");
            var key = String();
            Ws();
            if (_i >= _s.Length || _s[_i] != ':') throw Error("expected ':'");
            _i++;
            Ws();
            if (o.ContainsKey(key)) throw Error($"duplicate key '{key}'");
            o[key] = Value(depth + 1);
            Ws();
            if (_i >= _s.Length) throw Error("unexpected end");
            if (_s[_i] == ',') { _i++; continue; }
            if (_s[_i] == '}') { _i++; return o; }
            throw Error("expected ',' or '}'");
        }
    }

    private List<object?> Array(int depth)
    {
        var a = new List<object?>();
        _i++;
        Ws();
        if (_i < _s.Length && _s[_i] == ']') { _i++; return a; }
        while (true)
        {
            Ws();
            a.Add(Value(depth + 1));
            Ws();
            if (_i >= _s.Length) throw Error("unexpected end");
            if (_s[_i] == ',') { _i++; continue; }
            if (_s[_i] == ']') { _i++; return a; }
            throw Error("expected ',' or ']'");
        }
    }

    private string String()
    {
        _i++; // opening quote
        var sb = new StringBuilder();
        while (true)
        {
            if (_i >= _s.Length) throw Error("unterminated string");
            char c = _s[_i++];
            if (c == '"') return sb.ToString();
            if (c < 0x20) throw Error("control character in string");
            if (c != '\\') { sb.Append(c); continue; }
            if (_i >= _s.Length) throw Error("bad escape");
            char e = _s[_i++];
            switch (e)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (_i + 4 > _s.Length || !ushort.TryParse(_s.Substring(_i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var u))
                        throw Error("bad \\u escape");
                    sb.Append((char)u);
                    _i += 4;
                    break;
                default: throw Error("bad escape");
            }
        }
    }

    private double Number()
    {
        int start = _i;
        if (_s[_i] == '-') _i++;
        if (_i >= _s.Length || !char.IsDigit(_s[_i])) throw Error("bad number");
        if (_s[_i] == '0') _i++;
        else while (_i < _s.Length && _s[_i] is >= '0' and <= '9') _i++;
        if (_i < _s.Length && _s[_i] == '.')
        {
            _i++;
            if (_i >= _s.Length || !(_s[_i] is >= '0' and <= '9')) throw Error("bad fraction");
            while (_i < _s.Length && _s[_i] is >= '0' and <= '9') _i++;
        }
        if (_i < _s.Length && _s[_i] is 'e' or 'E')
        {
            _i++;
            if (_i < _s.Length && _s[_i] is '+' or '-') _i++;
            if (_i >= _s.Length || !(_s[_i] is >= '0' and <= '9')) throw Error("bad exponent");
            while (_i < _s.Length && _s[_i] is >= '0' and <= '9') _i++;
        }
        var d = double.Parse(_s.Substring(start, _i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (double.IsInfinity(d)) throw Error("number out of range");
        return d;
    }
}
