namespace Rhinoscape.Protocol;

// Per-named-view app settings (design doc F10), message types 70-74.
//
// These messages are control messages: they are never part of a snapshot or delta batch, may
// arrive between any two frames (also inside a batch) and do not affect revisions. They belong
// to the session they were sent in; a reply only ever goes back to the session that asked.

/// <summary>
/// The app's look settings for one Rhino named view. Mode, preset and lighting are the app's
/// stable string ids (e.g. "Photo", "overcast", "rhino"), so the protocol does not depend on the
/// app's enums; the app ignores ids it does not know.
/// </summary>
/// <remarks>
/// <see cref="Style"/> holds the mode's own settings (surface, outlines, background, ...) as
/// <c>key=value</c> pairs joined with <c>&amp;</c>. On the wire it follows the mode in the same
/// string, <c>Mode?Style</c>, so the payload layout and the protocol version are unchanged: a
/// peer built before it existed reads and stores the combined string as the mode, and an app
/// that does not know the mode skips just that setting.
/// </remarks>
public sealed class ViewSettings : IEquatable<ViewSettings>
{
    /// <summary>Separates <see cref="Mode"/> and <see cref="Style"/> on the wire.</summary>
    public const char StyleSeparator = '?';

    public string Mode { get; set; } = "";
    /// <summary>The mode's settings as <c>key=value&amp;key=value</c>; empty for the defaults.</summary>
    public string Style { get; set; } = "";
    public string PresetId { get; set; } = "";
    /// <summary>Lighting source id: "preset" (local preset lighting), "rhino" (the Rhino sun) or a bundled panorama id.</summary>
    public string Lighting { get; set; } = "";
    /// <summary>Panorama rotation in degrees.</summary>
    public double RotationDeg { get; set; }
    /// <summary>Preset time of day in hours.</summary>
    public double TimeOfDay { get; set; }
    public double ExposureEv { get; set; }
    public bool Shadows { get; set; } = true;
    public bool TransparentBackground { get; set; }
    /// <summary>0 = no limit.</summary>
    public uint MaxSamples { get; set; }
    public double ResolutionScale { get; set; } = 1;

    internal void Write(PayloadWriter w)
    {
        w.Str(WireMode); w.Str(PresetId); w.Str(Lighting); w.F64(RotationDeg); w.F64(TimeOfDay); w.F64(ExposureEv);
        w.Bool(Shadows); w.Bool(TransparentBackground); w.U32(MaxSamples); w.F64(ResolutionScale);
    }

    internal static ViewSettings Read(PayloadReader r)
    {
        var s = new ViewSettings
        {
            WireMode = r.Str(), PresetId = r.Str(), Lighting = r.Str(), RotationDeg = r.F64(), TimeOfDay = r.F64(), ExposureEv = r.F64(),
            Shadows = r.Bool(), TransparentBackground = r.Bool(), MaxSamples = r.U32(), ResolutionScale = r.F64(),
        };
        if (!IsFinite(s.RotationDeg) || !IsFinite(s.TimeOfDay) || !IsFinite(s.ExposureEv) || !IsFinite(s.ResolutionScale))
            throw new ProtocolDecodeException("ViewSettings contains a non-finite number.");
        return s;
    }

    /// <summary>Mode and style as one string, <c>Mode?Style</c> (just the mode when the style is empty).</summary>
    public string WireMode
    {
        get => string.IsNullOrEmpty(Style) ? Mode : Mode + StyleSeparator + Style;
        set
        {
            value ??= "";
            int at = value.IndexOf(StyleSeparator);
            Mode = at < 0 ? value : value.Substring(0, at);
            Style = at < 0 ? "" : value.Substring(at + 1);
        }
    }

    /// <summary>
    /// The style's pairs in order. A pair without '=' has an empty value; empty pairs are dropped.
    /// Values are not escaped: keys and values never contain '&amp;' or '='.
    /// </summary>
    public static List<KeyValuePair<string, string>> SplitStyle(string? style)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrEmpty(style)) return pairs;
        foreach (var part in style!.Split('&'))
        {
            if (part.Length == 0) continue;
            int eq = part.IndexOf('=');
            pairs.Add(eq < 0 ? new KeyValuePair<string, string>(part, "")
                             : new KeyValuePair<string, string>(part.Substring(0, eq), part.Substring(eq + 1)));
        }
        return pairs;
    }

    /// <summary>The inverse of <see cref="SplitStyle"/>.</summary>
    public static string JoinStyle(IEnumerable<KeyValuePair<string, string>> pairs) =>
        string.Join("&", pairs.Select(p => p.Key + "=" + p.Value));

    private static bool IsFinite(double d) => !double.IsNaN(d) && !double.IsInfinity(d);

    public ViewSettings Clone() => (ViewSettings)MemberwiseClone();

    public bool Equals(ViewSettings? o) => o is not null &&
        Mode == o.Mode && Style == o.Style && PresetId == o.PresetId && Lighting == o.Lighting && RotationDeg.Equals(o.RotationDeg) &&
        TimeOfDay.Equals(o.TimeOfDay) && ExposureEv.Equals(o.ExposureEv) && Shadows == o.Shadows &&
        TransparentBackground == o.TransparentBackground && MaxSamples == o.MaxSamples && ResolutionScale.Equals(o.ResolutionScale);
    public override bool Equals(object? obj) => obj is ViewSettings s && Equals(s);
    public override int GetHashCode() => (Mode, PresetId, Lighting, RotationDeg, TimeOfDay, ExposureEv).GetHashCode();
    public override string ToString() =>
        $"{Mode}/{(Lighting == "preset" ? PresetId : Lighting)} ev={ExposureEv:0.##} hour={TimeOfDay:0.##} rot={RotationDeg:0}" +
        (Style.Length > 0 ? " " + Style : "");
}

/// <summary>One named view of the document, as listed to the app.</summary>
public sealed class NamedViewEntry : IEquatable<NamedViewEntry>
{
    public string Name { get; set; } = "";
    /// <summary>The document holds app settings for this view.</summary>
    public bool HasSettings { get; set; }
    public bool Equals(NamedViewEntry? o) => o is not null && Name == o.Name && HasSettings == o.HasSettings;
    public override bool Equals(object? obj) => obj is NamedViewEntry e && Equals(e);
    public override int GetHashCode() => (Name, HasSettings).GetHashCode();
    public override string ToString() => HasSettings ? Name + " (saved)" : Name;
}

/// <summary>
/// plugin → app (70). The document's named views, sent once per session and again whenever the
/// list, a view's saved state or the matched view changes. Replaces any previous list.
/// </summary>
public sealed class NamedViewList : Message
{
    /// <summary>Decode guard; Rhino documents rarely hold more than a few dozen named views.</summary>
    public const int MaxEntries = 4096;

    public override MessageType Type => MessageType.NamedViewList;
    public List<NamedViewEntry> Views { get; set; } = new();
    /// <summary>The named view the active Rhino viewport currently shows (camera matches), or null.</summary>
    public string? ActiveView { get; set; }

    internal override void Write(PayloadWriter w)
    {
        if (Views.Count > MaxEntries) throw new InvalidOperationException($"NamedViewList holds more than {MaxEntries} views.");
        w.U32((uint)Views.Count);
        foreach (var v in Views) { w.Str(v.Name); w.Bool(v.HasSettings); }
        w.NStr(ActiveView);
    }

    internal static NamedViewList Read(PayloadReader r)
    {
        uint n = r.U32();
        if (n > MaxEntries) throw new ProtocolDecodeException($"NamedViewList count {n} exceeds {MaxEntries}.");
        var m = new NamedViewList { Views = new List<NamedViewEntry>((int)n) };
        for (int i = 0; i < n; i++) m.Views.Add(new NamedViewEntry { Name = r.Str(), HasSettings = r.Bool() });
        m.ActiveView = r.NStr();
        return m;
    }

    public override string ToString() => $"NamedViewList {Views.Count} views, active='{ActiveView}'";
}

/// <summary>app → plugin (71). Store (or with <see cref="Remove"/>, forget) the settings of one named view in the document.</summary>
public sealed class ViewSettingsSave : Message
{
    public override MessageType Type => MessageType.ViewSettingsSave;
    /// <summary>Echoed in the <see cref="ViewSettingsResult"/>. Non-zero.</summary>
    public uint RequestId { get; set; }
    public string ViewName { get; set; } = "";
    public bool Remove { get; set; }
    public ViewSettings Settings { get; set; } = new();

    internal override void Write(PayloadWriter w) { w.U32(RequestId); w.Str(ViewName); w.Bool(Remove); Settings.Write(w); }
    internal static ViewSettingsSave Read(PayloadReader r) => new()
    {
        RequestId = r.U32(), ViewName = r.Str(), Remove = r.Bool(), Settings = ViewSettings.Read(r),
    };
    public override string ToString() => $"ViewSettingsSave #{RequestId} '{ViewName}'" + (Remove ? " remove" : $" {Settings}");
}

/// <summary>app → plugin (72). Asks for the stored settings of one named view; answered by Apply or by Result(NotFound).</summary>
public sealed class ViewSettingsRequest : Message
{
    public override MessageType Type => MessageType.ViewSettingsRequest;
    public uint RequestId { get; set; }
    public string ViewName { get; set; } = "";
    internal override void Write(PayloadWriter w) { w.U32(RequestId); w.Str(ViewName); }
    internal static ViewSettingsRequest Read(PayloadReader r) => new() { RequestId = r.U32(), ViewName = r.Str() };
    public override string ToString() => $"ViewSettingsRequest #{RequestId} '{ViewName}'";
}

/// <summary>Why the plugin sent <see cref="ViewSettingsApply"/>.</summary>
public enum ViewSettingsReason : byte
{
    /// <summary>Answer to a <see cref="ViewSettingsRequest"/> (RequestId set).</summary>
    Requested = 0,
    /// <summary>The active Rhino viewport changed to show a named view that has settings.</summary>
    ViewRestored = 1,
    /// <summary>A new session started while the active viewport shows a named view that has settings.</summary>
    SessionStart = 2,
}

/// <summary>plugin → app (73). Settings for the app to apply. The app never answers it, so it cannot loop.</summary>
public sealed class ViewSettingsApply : Message
{
    public override MessageType Type => MessageType.ViewSettingsApply;
    /// <summary>The request answered, or 0 when unsolicited.</summary>
    public uint RequestId { get; set; }
    public ViewSettingsReason Reason { get; set; }
    public string ViewName { get; set; } = "";
    public ViewSettings Settings { get; set; } = new();

    internal override void Write(PayloadWriter w) { w.U32(RequestId); w.U8((byte)Reason); w.Str(ViewName); Settings.Write(w); }
    internal static ViewSettingsApply Read(PayloadReader r)
    {
        uint id = r.U32();
        byte reason = r.U8();
        if (reason > (byte)ViewSettingsReason.SessionStart) throw new ProtocolDecodeException($"Unknown ViewSettingsReason {reason}.");
        return new ViewSettingsApply { RequestId = id, Reason = (ViewSettingsReason)reason, ViewName = r.Str(), Settings = ViewSettings.Read(r) };
    }
    public override string ToString() => $"ViewSettingsApply #{RequestId} {Reason} '{ViewName}' {Settings}";
}

public enum ViewSettingsStatus : byte
{
    Saved = 0,
    Removed = 1,
    /// <summary>The document already held exactly these settings; nothing was written.</summary>
    Unchanged = 2,
    /// <summary>No named view of that name, or (for a request) no settings stored for it.</summary>
    NotFound = 3,
    Failed = 4,
}

/// <summary>plugin → app (74). Outcome of a save, or a request that could not be answered with Apply.</summary>
public sealed class ViewSettingsResult : Message
{
    public override MessageType Type => MessageType.ViewSettingsResult;
    public uint RequestId { get; set; }
    public ViewSettingsStatus Status { get; set; }
    public string ViewName { get; set; } = "";
    public string Message { get; set; } = "";

    internal override void Write(PayloadWriter w) { w.U32(RequestId); w.U8((byte)Status); w.Str(ViewName); w.Str(Message); }
    internal static ViewSettingsResult Read(PayloadReader r)
    {
        uint id = r.U32();
        byte status = r.U8();
        if (status > (byte)ViewSettingsStatus.Failed) throw new ProtocolDecodeException($"Unknown ViewSettingsStatus {status}.");
        return new ViewSettingsResult { RequestId = id, Status = (ViewSettingsStatus)status, ViewName = r.Str(), Message = r.Str() };
    }
    public override string ToString() => $"ViewSettingsResult #{RequestId} {Status} '{ViewName}' {Message}";
}

/// <summary>Classification and decoding of the named-view settings messages (70-74).</summary>
public static class ViewSettingsProtocol
{
    public static bool IsViewSettings(MessageType t) => t is >= MessageType.NamedViewList and <= MessageType.ViewSettingsResult;

    /// <summary>Messages the plugin sends (list, apply, result).</summary>
    public static bool IsPluginToApp(Message m) => m is NamedViewList or ViewSettingsApply or ViewSettingsResult;

    /// <summary>Messages the app sends (save, request).</summary>
    public static bool IsAppToPlugin(Message m) => m is ViewSettingsSave or ViewSettingsRequest;

    internal static Message Read(MessageType type, PayloadReader r) => type switch
    {
        MessageType.NamedViewList => NamedViewList.Read(r),
        MessageType.ViewSettingsSave => ViewSettingsSave.Read(r),
        MessageType.ViewSettingsRequest => ViewSettingsRequest.Read(r),
        MessageType.ViewSettingsApply => ViewSettingsApply.Read(r),
        MessageType.ViewSettingsResult => ViewSettingsResult.Read(r),
        _ => throw new ProtocolDecodeException($"{type} is not a view-settings message."),
    };
}
