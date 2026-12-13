using System.Globalization;

namespace Rhinoscape.Protocol;

/// <summary>Wire type ids (u16). Never renumber; add new ids for new messages.</summary>
public enum MessageType : ushort
{
    Hello = 1,
    Welcome = 2,
    Error = 3,
    Goodbye = 4,
    Ping = 5,
    Pong = 6,

    SnapshotBegin = 10,
    SnapshotEnd = 11,
    DeltaBegin = 12,
    DeltaEnd = 13,

    MeshDefine = 20,
    MeshRelease = 21,
    InstanceUpsert = 22,
    InstanceRemove = 23,
    MaterialUpsert = 24,
    LayerUpsert = 25,
    Camera = 26,
    Environment = 27,
    MaterialRemove = 28,
    LayerRemove = 29,

    RequestSnapshot = 40,
    Applied = 41,
    MeshesReceived = 42,

    // Material library (F8), see MaterialLibraryMessages.cs. 63-64 reserved.
    MaterialAssign = 60,
    MaterialAssignResult = 61,
    SelectionCount = 62,

    // Named-view settings (F10), see ViewSettingsMessages.cs.
    NamedViewList = 70,
    ViewSettingsSave = 71,
    ViewSettingsRequest = 72,
    ViewSettingsApply = 73,
    ViewSettingsResult = 74,
}

public enum ErrorCode : ushort
{
    VersionMismatch = 1,
    DecodeFailure = 2,
    MissingMesh = 3,
    Internal = 4,
}

/// <summary>TwoPoint uses a shifted perspective frustum in the render core.</summary>
public enum Projection : uint
{
    Perspective = 0,
    Parallel = 1,
    TwoPoint = 2,
}

/// <summary>Mirrors rs_env_kind.</summary>
public enum EnvironmentKind : uint
{
    Uniform = 0,
    SunSky = 1,
    Hdri = 2,
}

/// <summary>Linear RGB colour (floats), as used by the core API.</summary>
public readonly struct Color3 : IEquatable<Color3>
{
    public Color3(float r, float g, float b) { R = r; G = g; B = b; }
    public float R { get; }
    public float G { get; }
    public float B { get; }
    public bool Equals(Color3 o) => R.Equals(o.R) && G.Equals(o.G) && B.Equals(o.B);
    public override bool Equals(object? obj) => obj is Color3 c && Equals(c);
    public override int GetHashCode() => (R, G, B).GetHashCode();
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###}, {2:0.###})", R, G, B);
}

/// <summary>Double-precision 3-vector (camera, sun direction).</summary>
public readonly struct Vector3d : IEquatable<Vector3d>
{
    public Vector3d(double x, double y, double z) { X = x; Y = y; Z = z; }
    public double X { get; }
    public double Y { get; }
    public double Z { get; }
    public bool Equals(Vector3d o) => X.Equals(o.X) && Y.Equals(o.Y) && Z.Equals(o.Z);
    public override bool Equals(object? obj) => obj is Vector3d v && Equals(v);
    public override int GetHashCode() => (X, Y, Z).GetHashCode();
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###}, {2:0.###})", X, Y, Z);
}

/// <summary>Base class of every protocol message. Encode/decode with <see cref="MessageCodec"/>.</summary>
public abstract class Message
{
    public abstract MessageType Type { get; }
    internal abstract void Write(PayloadWriter w);
    /// <summary>Short human-readable summary, for logs.</summary>
    public override string ToString() => Type.ToString();
}

// ---------------------------------------------------------------- handshake / control

public sealed class Hello : Message
{
    public override MessageType Type => MessageType.Hello;
    public uint ProtocolVersion { get; set; } = ProtocolConstants.Version;
    public string AppVersion { get; set; } = "";
    internal override void Write(PayloadWriter w) { w.U32(ProtocolVersion); w.Str(AppVersion); }
    internal static Hello Read(PayloadReader r) => new() { ProtocolVersion = r.U32(), AppVersion = r.Str() };
    public override string ToString() => $"Hello v{ProtocolVersion} app={AppVersion}";
}

public sealed class Welcome : Message
{
    public override MessageType Type => MessageType.Welcome;
    public uint ProtocolVersion { get; set; } = ProtocolConstants.Version;
    public Guid SessionId { get; set; }
    public Guid DocumentId { get; set; }
    public string DocumentName { get; set; } = "";
    public string RhinoVersion { get; set; } = "";
    public double UnitScaleToMetres { get; set; } = 1.0;
    internal override void Write(PayloadWriter w)
    {
        w.U32(ProtocolVersion); w.Guid(SessionId); w.Guid(DocumentId); w.Str(DocumentName); w.Str(RhinoVersion); w.F64(UnitScaleToMetres);
    }
    internal static Welcome Read(PayloadReader r) => new()
    {
        ProtocolVersion = r.U32(), SessionId = r.Guid(), DocumentId = r.Guid(), DocumentName = r.Str(), RhinoVersion = r.Str(), UnitScaleToMetres = r.F64(),
    };
    public override string ToString() => $"Welcome v{ProtocolVersion} session={SessionId:N} doc='{DocumentName}'";
}

public sealed class ErrorMessage : Message
{
    public override MessageType Type => MessageType.Error;
    public ErrorCode Code { get; set; }
    public string Message { get; set; } = "";
    internal override void Write(PayloadWriter w) { w.U16((ushort)Code); w.Str(Message); }
    internal static ErrorMessage Read(PayloadReader r) => new() { Code = (ErrorCode)r.U16(), Message = r.Str() };
    public override string ToString() => $"Error {Code}: {Message}";
}

public sealed class Goodbye : Message
{
    public override MessageType Type => MessageType.Goodbye;
    public string Reason { get; set; } = "";
    internal override void Write(PayloadWriter w) => w.Str(Reason);
    internal static Goodbye Read(PayloadReader r) => new() { Reason = r.Str() };
    public override string ToString() => $"Goodbye '{Reason}'";
}

public sealed class Ping : Message
{
    public override MessageType Type => MessageType.Ping;
    public ulong Nonce { get; set; }
    internal override void Write(PayloadWriter w) => w.U64(Nonce);
    internal static Ping Read(PayloadReader r) => new() { Nonce = r.U64() };
    public override string ToString() => $"Ping {Nonce}";
}

public sealed class Pong : Message
{
    public override MessageType Type => MessageType.Pong;
    public ulong Nonce { get; set; }
    internal override void Write(PayloadWriter w) => w.U64(Nonce);
    internal static Pong Read(PayloadReader r) => new() { Nonce = r.U64() };
    public override string ToString() => $"Pong {Nonce}";
}

// ---------------------------------------------------------------- batches

public sealed class SnapshotBegin : Message
{
    public override MessageType Type => MessageType.SnapshotBegin;
    public ulong Revision { get; set; }
    internal override void Write(PayloadWriter w) => w.U64(Revision);
    internal static SnapshotBegin Read(PayloadReader r) => new() { Revision = r.U64() };
    public override string ToString() => $"SnapshotBegin r{Revision}";
}

/// <summary>
/// Ends a snapshot. The counts are the number of messages of each kind between
/// SnapshotBegin and SnapshotEnd; the app swaps the snapshot in only if they match.
/// </summary>
public sealed class SnapshotEnd : Message
{
    public override MessageType Type => MessageType.SnapshotEnd;
    public ulong Revision { get; set; }
    public uint MeshCount { get; set; }
    public uint InstanceCount { get; set; }
    public uint MaterialCount { get; set; }
    public uint LayerCount { get; set; }
    public uint CameraCount { get; set; }
    public uint EnvironmentCount { get; set; }
    internal override void Write(PayloadWriter w)
    {
        w.U64(Revision); w.U32(MeshCount); w.U32(InstanceCount); w.U32(MaterialCount); w.U32(LayerCount); w.U32(CameraCount); w.U32(EnvironmentCount);
    }
    internal static SnapshotEnd Read(PayloadReader r) => new()
    {
        Revision = r.U64(), MeshCount = r.U32(), InstanceCount = r.U32(), MaterialCount = r.U32(), LayerCount = r.U32(), CameraCount = r.U32(), EnvironmentCount = r.U32(),
    };
    public override string ToString() =>
        $"SnapshotEnd r{Revision} meshes={MeshCount} instances={InstanceCount} materials={MaterialCount} layers={LayerCount} camera={CameraCount} env={EnvironmentCount}";
}

public sealed class DeltaBegin : Message
{
    public override MessageType Type => MessageType.DeltaBegin;
    public ulong Revision { get; set; }
    internal override void Write(PayloadWriter w) => w.U64(Revision);
    internal static DeltaBegin Read(PayloadReader r) => new() { Revision = r.U64() };
    public override string ToString() => $"DeltaBegin r{Revision}";
}

public sealed class DeltaEnd : Message
{
    public override MessageType Type => MessageType.DeltaEnd;
    public ulong Revision { get; set; }
    internal override void Write(PayloadWriter w) => w.U64(Revision);
    internal static DeltaEnd Read(PayloadReader r) => new() { Revision = r.U64() };
    public override string ToString() => $"DeltaEnd r{Revision}";
}

// ---------------------------------------------------------------- scene content

/// <summary>
/// Locates one mesh in a memory-mapped buffer. Layout at <see cref="Offset"/>:
/// positions f32x3 · normals f32x3 (if HasNormals) · uvs f32x2 (if HasUvs) · indices u32x3.
/// </summary>
public sealed class MeshDefine : Message
{
    public override MessageType Type => MessageType.MeshDefine;
    public ulong MeshId { get; set; }
    public uint VertexCount { get; set; }
    public uint TriangleCount { get; set; }
    public bool HasNormals { get; set; }
    public bool HasUvs { get; set; }
    public string MapName { get; set; } = "";
    public ulong Offset { get; set; }
    public ulong Length { get; set; }
    internal override void Write(PayloadWriter w)
    {
        w.U64(MeshId); w.U32(VertexCount); w.U32(TriangleCount); w.Bool(HasNormals); w.Bool(HasUvs); w.Str(MapName); w.U64(Offset); w.U64(Length);
    }
    internal static MeshDefine Read(PayloadReader r) => new()
    {
        MeshId = r.U64(), VertexCount = r.U32(), TriangleCount = r.U32(), HasNormals = r.Bool(), HasUvs = r.Bool(), MapName = r.Str(), Offset = r.U64(), Length = r.U64(),
    };
    public override string ToString() => $"MeshDefine {MeshId:x16} v={VertexCount} t={TriangleCount} map={MapName}@{Offset}+{Length}";
}

public sealed class MeshRelease : Message
{
    public override MessageType Type => MessageType.MeshRelease;
    public ulong MeshId { get; set; }
    internal override void Write(PayloadWriter w) => w.U64(MeshId);
    internal static MeshRelease Read(PayloadReader r) => new() { MeshId = r.U64() };
    public override string ToString() => $"MeshRelease {MeshId:x16}";
}

/// <summary>Mirrors rs_instance_desc plus the instance id.</summary>
public sealed class InstanceUpsert : Message
{
    public override MessageType Type => MessageType.InstanceUpsert;
    public ulong InstanceId { get; set; }
    public ulong MeshId { get; set; }
    /// <summary>16 doubles, row-major, column-vector convention, includes unit scale.</summary>
    public double[] Transform { get; set; } = Identity();
    public uint MaterialId { get; set; }
    public uint LayerId { get; set; }
    public uint ObjectIndex { get; set; }
    /// <summary>Effectively always true: Rhino's ChangeQueue already drops hidden objects (they arrive as removes).</summary>
    public bool Visible { get; set; } = true;
    public bool CastShadows { get; set; } = true;

    public static double[] Identity() => new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

    internal override void Write(PayloadWriter w)
    {
        if (Transform is null || Transform.Length != 16) throw new InvalidOperationException("InstanceUpsert.Transform must have 16 elements.");
        w.U64(InstanceId); w.U64(MeshId);
        for (int i = 0; i < 16; i++) w.F64(Transform[i]);
        w.U32(MaterialId); w.U32(LayerId); w.U32(ObjectIndex); w.Bool(Visible); w.Bool(CastShadows);
    }
    internal static InstanceUpsert Read(PayloadReader r)
    {
        var m = new InstanceUpsert { InstanceId = r.U64(), MeshId = r.U64() };
        var t = new double[16];
        for (int i = 0; i < 16; i++) t[i] = r.F64();
        m.Transform = t;
        m.MaterialId = r.U32(); m.LayerId = r.U32(); m.ObjectIndex = r.U32(); m.Visible = r.Bool(); m.CastShadows = r.Bool();
        return m;
    }
    public InstanceUpsert Clone()
    {
        var c = (InstanceUpsert)MemberwiseClone();
        c.Transform = (double[])Transform.Clone();
        return c;
    }
    public override string ToString() => $"InstanceUpsert {InstanceId:x16} mesh={MeshId:x16} mat={MaterialId} layer={LayerId} visible={Visible}";
}

public sealed class InstanceRemove : Message
{
    public override MessageType Type => MessageType.InstanceRemove;
    public ulong InstanceId { get; set; }
    internal override void Write(PayloadWriter w) => w.U64(InstanceId);
    internal static InstanceRemove Read(PayloadReader r) => new() { InstanceId = r.U64() };
    public override string ToString() => $"InstanceRemove {InstanceId:x16}";
}

/// <summary>
/// Mirrors rs_material_desc plus id and name. The API 0.5 fields (coat, sheen, subsurface,
/// textures, ...) travel in an optional trailing block, see MaterialUpsert.Extension.cs.
/// </summary>
public sealed partial class MaterialUpsert : Message
{
    public override MessageType Type => MessageType.MaterialUpsert;
    public uint MaterialId { get; set; }
    public string Name { get; set; } = "";
    public Color3 BaseColor { get; set; } = new(0.8f, 0.8f, 0.8f);
    public float Metallic { get; set; }
    public float Roughness { get; set; } = 0.5f;
    public float Specular { get; set; } = 0.5f;
    public float Transmission { get; set; }
    public float Ior { get; set; } = 1.5f;
    public float Alpha { get; set; } = 1f;
    public Color3 EmissionColor { get; set; }
    public float EmissionStrength { get; set; }
    public bool ThinWalled { get; set; }
    public string? BaseColorTexture { get; set; }
    internal override void Write(PayloadWriter w)
    {
        w.U32(MaterialId); w.Str(Name); w.Color(BaseColor); w.F32(Metallic); w.F32(Roughness); w.F32(Specular); w.F32(Transmission);
        w.F32(Ior); w.F32(Alpha); w.Color(EmissionColor); w.F32(EmissionStrength); w.Bool(ThinWalled); w.NStr(BaseColorTexture);
        WriteExtension(w);
    }
    internal static MaterialUpsert Read(PayloadReader r)
    {
        var m = new MaterialUpsert
        {
            MaterialId = r.U32(), Name = r.Str(), BaseColor = r.Color(), Metallic = r.F32(), Roughness = r.F32(), Specular = r.F32(), Transmission = r.F32(),
            Ior = r.F32(), Alpha = r.F32(), EmissionColor = r.Color(), EmissionStrength = r.F32(), ThinWalled = r.Bool(), BaseColorTexture = r.NStr(),
        };
        m.ReadExtension(r);
        return m;
    }
    public override string ToString() =>
        $"MaterialUpsert {MaterialId} '{Name}' base={BaseColor}" + (Textures.Count > 0 ? $" textures={Textures.Count}" : "");
}

/// <summary>
/// Mirrors rs_layer_desc plus id and path. Colour is linear. Visible is the effective
/// (parent-inherited) visibility and is informational only: the plugin already omits instances
/// of hidden layers, so the app must not additionally hide instances by layer.
/// </summary>
public sealed class LayerUpsert : Message
{
    public override MessageType Type => MessageType.LayerUpsert;
    public uint LayerId { get; set; }
    public string FullPath { get; set; } = "";
    public Color3 Color { get; set; }
    public bool Visible { get; set; } = true;
    internal override void Write(PayloadWriter w) { w.U32(LayerId); w.Str(FullPath); w.Color(Color); w.Bool(Visible); }
    internal static LayerUpsert Read(PayloadReader r) => new() { LayerId = r.U32(), FullPath = r.Str(), Color = r.Color(), Visible = r.Bool() };
    public override string ToString() => $"LayerUpsert {LayerId} '{FullPath}' visible={Visible}";
}

/// <summary>Mirrors rs_camera_desc plus viewport info. Message type <see cref="MessageType.Camera"/>.</summary>
public sealed class CameraMessage : Message
{
    public override MessageType Type => MessageType.Camera;
    public Projection Projection { get; set; }
    public Vector3d Eye { get; set; }
    public Vector3d Target { get; set; }
    public Vector3d Up { get; set; } = new(0, 0, 1);
    public double FovYDeg { get; set; } = 40;
    public double OrthoHeight { get; set; } = 10;
    public double LensShiftX { get; set; }
    public double LensShiftY { get; set; }
    public double NearClip { get; set; } = 0.01;
    public double FarClip { get; set; } = 10000;
    public string ViewportName { get; set; } = "";
    public string NamedView { get; set; } = "";
    /// <summary>Width / height of the Rhino viewport, so the app can match framing. 0 = unknown (use the app's own aspect).</summary>
    public double FrustumAspect { get; set; }
    internal override void Write(PayloadWriter w)
    {
        w.U32((uint)Projection); w.Vec(Eye); w.Vec(Target); w.Vec(Up); w.F64(FovYDeg); w.F64(OrthoHeight); w.F64(LensShiftX); w.F64(LensShiftY);
        w.F64(NearClip); w.F64(FarClip); w.Str(ViewportName); w.Str(NamedView); w.F64(FrustumAspect);
    }
    internal static CameraMessage Read(PayloadReader r) => new()
    {
        Projection = (Projection)r.U32(), Eye = r.Vec(), Target = r.Vec(), Up = r.Vec(), FovYDeg = r.F64(), OrthoHeight = r.F64(), LensShiftX = r.F64(), LensShiftY = r.F64(),
        NearClip = r.F64(), FarClip = r.F64(), ViewportName = r.Str(), NamedView = r.Str(), FrustumAspect = r.F64(),
    };
    public override string ToString() => $"Camera {Projection} eye={Eye} target={Target} viewport='{ViewportName}'";
}

/// <summary>Mirrors rs_environment_desc. Message type <see cref="MessageType.Environment"/>.</summary>
public sealed class EnvironmentMessage : Message
{
    public override MessageType Type => MessageType.Environment;
    public EnvironmentKind Kind { get; set; }
    public Color3 SkyColor { get; set; } = new(0.5f, 0.6f, 0.8f);
    public float Strength { get; set; } = 1f;
    public Vector3d SunDirection { get; set; } = new(0, 0, 1);
    public float SunStrength { get; set; } = 3f;
    public float SunAngleDeg { get; set; } = 0.53f;
    public string? HdriPath { get; set; }
    public float HdriRotationDeg { get; set; }
    public bool GroundShadowCatcher { get; set; }
    public DocumentLight[] Lights { get; set; } = Array.Empty<DocumentLight>();
    public uint GroundMode { get; set; }
    public double GroundElevation { get; set; }
    internal override void Write(PayloadWriter w)
    {
        w.U32((uint)Kind); w.Color(SkyColor); w.F32(Strength); w.Vec(SunDirection); w.F32(SunStrength); w.F32(SunAngleDeg); w.NStr(HdriPath);
        w.F32(HdriRotationDeg); w.Bool(GroundShadowCatcher);
        w.U32(GroundMode); w.F64(GroundElevation);
        if (Lights.Length > DocumentLight.Limit) throw new InvalidOperationException("Too many document lights.");
        w.U32((uint)Lights.Length);
        foreach (var light in Lights) light.Write(w);
    }
    internal static EnvironmentMessage Read(PayloadReader r)
    {
        var message = new EnvironmentMessage
        {
            Kind = (EnvironmentKind)r.U32(), SkyColor = r.Color(), Strength = r.F32(), SunDirection = r.Vec(),
            SunStrength = r.F32(), SunAngleDeg = r.F32(), HdriPath = r.NStr(),
            HdriRotationDeg = r.F32(), GroundShadowCatcher = r.Bool(),
            GroundMode = r.U32(), GroundElevation = r.F64(), Lights = DocumentLight.ReadAll(r),
        };
        if (message.GroundMode > 2 || !(Math.Abs(message.GroundElevation) < 1e15))
            throw new ProtocolDecodeException("Invalid document ground plane.");
        return message;
    }
    public override string ToString() => $"Environment {Kind} sun={SunDirection}";
}

/// <summary>The material is no longer used by any instance. Not allowed inside a snapshot.</summary>
public sealed class MaterialRemove : Message
{
    public override MessageType Type => MessageType.MaterialRemove;
    public uint MaterialId { get; set; }
    internal override void Write(PayloadWriter w) => w.U32(MaterialId);
    internal static MaterialRemove Read(PayloadReader r) => new() { MaterialId = r.U32() };
    public override string ToString() => $"MaterialRemove {MaterialId}";
}

/// <summary>The layer was deleted. Not allowed inside a snapshot.</summary>
public sealed class LayerRemove : Message
{
    public override MessageType Type => MessageType.LayerRemove;
    public uint LayerId { get; set; }
    internal override void Write(PayloadWriter w) => w.U32(LayerId);
    internal static LayerRemove Read(PayloadReader r) => new() { LayerId = r.U32() };
    public override string ToString() => $"LayerRemove {LayerId}";
}

// ---------------------------------------------------------------- app -> plugin

public sealed class RequestSnapshot : Message
{
    public override MessageType Type => MessageType.RequestSnapshot;
    public string Reason { get; set; } = "";
    internal override void Write(PayloadWriter w) => w.Str(Reason);
    internal static RequestSnapshot Read(PayloadReader r) => new() { Reason = r.Str() };
    public override string ToString() => $"RequestSnapshot '{Reason}'";
}

public sealed class Applied : Message
{
    public override MessageType Type => MessageType.Applied;
    public ulong Revision { get; set; }
    internal override void Write(PayloadWriter w) => w.U64(Revision);
    internal static Applied Read(PayloadReader r) => new() { Revision = r.U64() };
    public override string ToString() => $"Applied r{Revision}";
}

public sealed class MeshesReceived : Message
{
    public override MessageType Type => MessageType.MeshesReceived;
    public string MapName { get; set; } = "";
    internal override void Write(PayloadWriter w) => w.Str(MapName);
    internal static MeshesReceived Read(PayloadReader r) => new() { MapName = r.Str() };
    public override string ToString() => $"MeshesReceived {MapName}";
}

public static class ProtocolConstants
{
    public const uint Version = 2;
    /// <summary>Maximum frame size (bytes after the length field).</summary>
    public const int MaxFrameLength = 16 * 1024 * 1024;
}
