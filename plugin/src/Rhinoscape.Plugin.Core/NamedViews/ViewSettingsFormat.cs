using System.Globalization;
using System.Text;
using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin.Core.NamedViews;

/// <summary>
/// How the app's per-named-view settings are stored in the .3dm: one document data string per
/// view (RhinoDoc.Strings, section <see cref="Section"/>; not Document User Text, so it does not
/// clutter that panel). The entry is keyed by the named view's id when it has a unique one (so a
/// renamed view keeps its settings), otherwise by its name. The value is a versioned,
/// percent-escaped key=value list, readable by a person and parseable without a JSON library
/// (the plugin also runs on .NET Framework 4.8).
/// The app's per-mode settings (<see cref="ViewSettings.Style"/>) are stored as further keys
/// after the known ones, e.g. <c>...;surface=clay;bg=ffffff</c>. Version 1 readers ignore
/// unknown keys, so an older plugin still reads the rest; this one passes every key it does not
/// know back to the app as style, in order.
/// </summary>
public static class ViewSettingsFormat
{
    public const string Section = "rhinoscape.views";
    public const int Version = 1;
    /// <summary>Caps a stored id string so a misbehaving client cannot bloat the document.</summary>
    public const int MaxIdLength = 128;
    /// <summary>Caps the style keys stored per view.</summary>
    public const int MaxStyleEntries = 32;

    private static readonly HashSet<string> KnownKeys = new(StringComparer.Ordinal)
    {
        "v", "view", "mode", "preset", "lighting", "rotation", "hour", "ev", "shadows", "transparent", "samples", "scale",
    };

    /// <summary>A style key that cannot be confused with the record's own keys or syntax.</summary>
    private static bool IsStyleKey(string key) =>
        key.Length is > 0 and <= 32 && !KnownKeys.Contains(key) &&
        key.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.');

    public static string EntryForId(Guid id) => "id:" + id.ToString("D");
    public static string EntryForName(string name) => "name:" + Uri.EscapeDataString(name);

    public static string Serialize(string viewName, ViewSettings s)
    {
        var b = new StringBuilder();
        void Add(string key, string value)
        {
            if (b.Length > 0) b.Append(';');
            b.Append(key).Append('=').Append(Uri.EscapeDataString(value));
        }
        string D(double d) => d.ToString("R", CultureInfo.InvariantCulture);
        Add("v", Version.ToString(CultureInfo.InvariantCulture));
        Add("view", viewName);
        Add("mode", Clip(s.Mode));
        Add("preset", Clip(s.PresetId));
        Add("lighting", Clip(s.Lighting));
        Add("rotation", D(s.RotationDeg));
        Add("hour", D(s.TimeOfDay));
        Add("ev", D(s.ExposureEv));
        Add("shadows", s.Shadows ? "1" : "0");
        Add("transparent", s.TransparentBackground ? "1" : "0");
        Add("samples", s.MaxSamples.ToString(CultureInfo.InvariantCulture));
        Add("scale", D(s.ResolutionScale));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in ViewSettings.SplitStyle(s.Style))
            if (seen.Count < MaxStyleEntries && IsStyleKey(pair.Key) && seen.Add(pair.Key))
                Add(pair.Key, Clip(pair.Value));
        return b.ToString();
    }

    /// <summary>
    /// Parses a stored value. Unknown keys are ignored (a newer plugin may add some); a value
    /// without a version, mode or lighting, or with a malformed number, is rejected.
    /// </summary>
    public static bool TryParse(string? text, out string viewName, out ViewSettings settings)
    {
        viewName = "";
        settings = new ViewSettings();
        if (string.IsNullOrEmpty(text)) return false;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var style = new List<KeyValuePair<string, string>>();
        foreach (var part in text!.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) return false;
            string value;
            try { value = Uri.UnescapeDataString(part.Substring(eq + 1)); }
            catch (Exception) { return false; }
            string key = part.Substring(0, eq);
            if (!KnownKeys.Contains(key) && IsStyleKey(key) && style.Count < MaxStyleEntries &&
                value.IndexOf('&') < 0 && value.IndexOf('=') < 0)
                style.Add(new KeyValuePair<string, string>(key, value));
            map[key] = value;
        }
        if (!map.TryGetValue("v", out var v) || !int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int version) || version != Version)
            return false;
        if (!map.TryGetValue("mode", out var mode) || !map.TryGetValue("lighting", out var lighting)) return false;

        // An older plugin stores whatever the app sent as the mode, style included ("Toon?bands=4").
        var s = new ViewSettings { WireMode = mode, Lighting = lighting };
        if (style.Count > 0) s.Style = ViewSettings.JoinStyle(ViewSettings.SplitStyle(s.Style).Concat(style));
        if (map.TryGetValue("preset", out var preset)) s.PresetId = preset;
        if (!Num("rotation", 0, out var rot) || !Num("hour", 0, out var hour) || !Num("ev", 0, out var ev) || !Num("scale", 1, out var scale))
            return false;
        s.RotationDeg = rot; s.TimeOfDay = hour; s.ExposureEv = ev; s.ResolutionScale = scale;
        if (!Flag("shadows", true, out var shadows) || !Flag("transparent", false, out var transparent)) return false;
        s.Shadows = shadows; s.TransparentBackground = transparent;
        if (map.TryGetValue("samples", out var samples))
        {
            if (!uint.TryParse(samples, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return false;
            s.MaxSamples = n;
        }
        viewName = map.TryGetValue("view", out var name) ? name : "";
        settings = s;
        return true;

        bool Num(string key, double fallback, out double d)
        {
            d = fallback;
            if (!map.TryGetValue(key, out var t)) return true;
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && !double.IsNaN(d) && !double.IsInfinity(d);
        }
        bool Flag(string key, bool fallback, out bool f)
        {
            f = fallback;
            if (!map.TryGetValue(key, out var t)) return true;
            if (t == "1") { f = true; return true; }
            if (t == "0") { f = false; return true; }
            return false;
        }
    }

    private static string Clip(string? s) => s is null ? "" : s.Length <= MaxIdLength ? s : s.Substring(0, MaxIdLength);
}
