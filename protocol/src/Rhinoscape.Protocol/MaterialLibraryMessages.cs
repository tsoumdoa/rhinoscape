namespace Rhinoscape.Protocol;

// Material library assignment (design doc F8), message types 60-64 (63 and 64 reserved).
//
// Control messages: never part of a snapshot or delta, may arrive between any two frames (also
// inside a batch) and do not affect revisions. A request names a library material by key, never
// by path: the plugin resolves keys against its own copy of the catalogue, so the app cannot make
// the plugin open an arbitrary file. Every request carries the session it was made in; the plugin
// refuses requests from any other session, and a reply only goes back to the session that asked.

/// <summary>What a <see cref="MaterialAssign"/> applies the material to.</summary>
public enum MaterialTargetKind : byte
{
    /// <summary>The objects currently selected in Rhino.</summary>
    Selection = 0,
    /// <summary>A layer, by the session's <see cref="LayerUpsert.LayerId"/>.</summary>
    Layer = 1,
    /// <summary>The first object hit by a ray in scene space (metres, as in Camera), e.g. a drop on the viewport.</summary>
    Ray = 2,
}

/// <summary>Outcome of a <see cref="MaterialAssign"/>.</summary>
public enum MaterialAssignStatus : byte
{
    Applied = 0,
    NothingSelected = 1,
    NothingHit = 2,
    UnknownMaterial = 3,
    UnknownLayer = 4,
    /// <summary>The app's catalogue differs from the plugin's (different builds); nothing changed.</summary>
    CatalogMismatch = 5,
    /// <summary>The request was made in a session that is no longer the live one.</summary>
    StaleSession = 6,
    /// <summary>Rhino is busy (a command is running); try again.</summary>
    Busy = 7,
    /// <summary>The target object or layer is locked.</summary>
    Locked = 8,
    /// <summary>The plugin could not find or verify the material library files.</summary>
    LibraryUnavailable = 9,
    Failed = 10,
    /// <summary>The request was malformed (bad key, non-finite ray, ...).</summary>
    Invalid = 11,
}

/// <summary>App → plugin: assign a library material (as a Rhino PBR material) to a target. Undoable in Rhino.</summary>
public sealed class MaterialAssign : Message
{
    public const int MaxKeyBytes = 64;
    public const int MaxDigestBytes = 64;
    public const int MaxLayerPathBytes = 4096;

    public override MessageType Type => MessageType.MaterialAssign;
    /// <summary>Chosen by the app; echoed in the result.</summary>
    public uint RequestId { get; set; }
    /// <summary>The session the request was made in (Welcome.SessionId).</summary>
    public Guid SessionId { get; set; }
    /// <summary>Lower-case hex SHA-256 of the app's library.json.</summary>
    public string CatalogDigest { get; set; } = "";
    /// <summary>Library key, e.g. "oak": lower-case letters, digits and '-'.</summary>
    public string MaterialKey { get; set; } = "";
    public MaterialTargetKind Target { get; set; }
    /// <summary>For <see cref="MaterialTargetKind.Layer"/>.</summary>
    public uint LayerId { get; set; }
    /// <summary>
    /// For <see cref="MaterialTargetKind.Layer"/>: the layer's FullPath as the app knows it. The plugin
    /// refuses the request if the layer behind <see cref="LayerId"/> has a different path (stale list).
    /// </summary>
    public string LayerPath { get; set; } = "";
    /// <summary>For <see cref="MaterialTargetKind.Ray"/>: origin in metres.</summary>
    public Vector3d RayOrigin { get; set; }
    /// <summary>For <see cref="MaterialTargetKind.Ray"/>: direction (any non-zero length).</summary>
    public Vector3d RayDirection { get; set; }

    internal override void Write(PayloadWriter w)
    {
        w.U32(RequestId); w.Guid(SessionId); w.Str(CatalogDigest); w.Str(MaterialKey); w.U8((byte)Target);
        w.U32(LayerId); w.Str(LayerPath); w.Vec(RayOrigin); w.Vec(RayDirection);
    }

    internal static MaterialAssign Read(PayloadReader r)
    {
        var m = new MaterialAssign { RequestId = r.U32(), SessionId = r.Guid(), CatalogDigest = r.Str(), MaterialKey = r.Str() };
        byte t = r.U8();
        if (t > (byte)MaterialTargetKind.Ray) throw new ProtocolDecodeException($"Unknown material target {t}.");
        m.Target = (MaterialTargetKind)t;
        m.LayerId = r.U32();
        m.LayerPath = r.Str();
        m.RayOrigin = r.Vec();
        m.RayDirection = r.Vec();
        if (System.Text.Encoding.UTF8.GetByteCount(m.MaterialKey) > MaxKeyBytes || System.Text.Encoding.UTF8.GetByteCount(m.CatalogDigest) > MaxDigestBytes ||
            System.Text.Encoding.UTF8.GetByteCount(m.LayerPath) > MaxLayerPathBytes)
            throw new ProtocolDecodeException("MaterialAssign key, digest or layer path too long.");
        return m;
    }

    public override string ToString() => Target switch
    {
        MaterialTargetKind.Layer => $"MaterialAssign #{RequestId} '{MaterialKey}' -> layer {LayerId} '{LayerPath}'",
        MaterialTargetKind.Ray => $"MaterialAssign #{RequestId} '{MaterialKey}' -> ray {RayOrigin} {RayDirection}",
        _ => $"MaterialAssign #{RequestId} '{MaterialKey}' -> selection",
    };
}

/// <summary>Plugin → app: the outcome of a <see cref="MaterialAssign"/>.</summary>
public sealed class MaterialAssignResult : Message
{
    public override MessageType Type => MessageType.MaterialAssignResult;
    public uint RequestId { get; set; }
    public MaterialAssignStatus Status { get; set; }
    /// <summary>Name of the Rhino material that was assigned (empty if none).</summary>
    public string MaterialName { get; set; } = "";
    /// <summary>Objects whose material changed (for a layer: objects on it that use the layer's material).</summary>
    public uint ObjectCount { get; set; }
    /// <summary>Short user-facing explanation.</summary>
    public string Message { get; set; } = "";

    internal override void Write(PayloadWriter w)
    {
        w.U32(RequestId); w.U8((byte)Status); w.Str(MaterialName); w.U32(ObjectCount); w.Str(Message);
    }

    internal static MaterialAssignResult Read(PayloadReader r)
    {
        var m = new MaterialAssignResult { RequestId = r.U32() };
        byte s = r.U8();
        if (s > (byte)MaterialAssignStatus.Invalid) throw new ProtocolDecodeException($"Unknown material assign status {s}.");
        m.Status = (MaterialAssignStatus)s;
        m.MaterialName = r.Str();
        m.ObjectCount = r.U32();
        m.Message = r.Str();
        return m;
    }

    public override string ToString() => $"MaterialAssignResult #{RequestId} {Status} '{MaterialName}' objects={ObjectCount}";
}

/// <summary>Plugin → app: how many objects are selected in Rhino (sent on connect and when it changes).</summary>
public sealed class SelectionCount : Message
{
    public override MessageType Type => MessageType.SelectionCount;
    public uint Count { get; set; }
    internal override void Write(PayloadWriter w) => w.U32(Count);
    internal static SelectionCount Read(PayloadReader r) => new() { Count = r.U32() };
    public override string ToString() => $"SelectionCount {Count}";
}

public static class MaterialLibraryProtocol
{
    /// <summary>60-64, including the reserved 63 and 64 (which do not decode yet).</summary>
    public static bool IsMaterialLibrary(MessageType t) => (ushort)t is >= 60 and <= 64;

    public static bool IsAppToPlugin(Message m) => m is MaterialAssign;

    public static bool IsPluginToApp(Message m) => m is MaterialAssignResult or SelectionCount;

    internal static Message Read(MessageType type, PayloadReader r) => type switch
    {
        MessageType.MaterialAssign => MaterialAssign.Read(r),
        MessageType.MaterialAssignResult => MaterialAssignResult.Read(r),
        MessageType.SelectionCount => SelectionCount.Read(r),
        _ => throw new ProtocolDecodeException($"Unknown message type {(ushort)type} (reserved for the material library)."),
    };
}
