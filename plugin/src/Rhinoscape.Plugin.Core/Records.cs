using System.Globalization;

namespace Rhinoscape.Plugin.Core;

// Plain scene records produced by the translator. Field names and semantics mirror
// protocol/ (Rhinoscape.Protocol messages) and core/include/rhinoscape/core.h so the
// phase-2 adapter is a field-by-field copy. Units are metres, colours are linear Rec.709,
// matrices are 4x4 row-major with column vectors (p' = M * p), like Rhino's Transform.

/// <summary>Double-precision 3-vector.</summary>
public readonly record struct Vec3(double X, double Y, double Z)
{
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static Vec3 operator -(Vec3 a) => new(-a.X, -a.Y, -a.Z);
    public double Dot(Vec3 b) => X * b.X + Y * b.Y + Z * b.Z;
    public Vec3 Cross(Vec3 b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double Length => Math.Sqrt(Dot(this));
    /// <summary>Unit vector, or <paramref name="fallback"/> if this is (near) zero.</summary>
    public Vec3 Normalized(Vec3 fallback)
    {
        double l = Length;
        return l > 1e-12 ? this * (1.0 / l) : fallback;
    }
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###}, {2:0.###})", X, Y, Z);
}

/// <summary>RGB colour, float components.</summary>
public readonly record struct Rgb(float R, float G, float B)
{
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###}, {2:0.###})", R, G, B);
}

/// <summary>
/// Triangle mesh in object space (model units) with its content-hash MeshId.
/// <see cref="Data"/> is the protocol's buffer type, so it goes on the wire without copying.
/// </summary>
public sealed class MeshRecord
{
    public MeshRecord(ulong meshId, Rhinoscape.Protocol.MeshData data)
    {
        MeshId = meshId;
        Data = data ?? throw new ArgumentNullException(nameof(data));
    }

    /// <summary>Rhinoscape.Protocol.MeshHasher.Compute(Data): the one MeshId hash shared with the app.</summary>
    public ulong MeshId { get; }
    public Rhinoscape.Protocol.MeshData Data { get; }
    public float[] Positions => Data.Positions;
    public float[]? Normals => Data.Normals;
    public float[]? Uvs => Data.Uvs;
    public uint[] Indices => Data.Indices;

    public uint VertexCount => (uint)Data.VertexCount;
    public uint TriangleCount => (uint)Data.TriangleCount;
    public bool HasNormals => Data.HasNormals;
    public bool HasUvs => Data.HasUvs;

    /// <summary>Size of the packed buffer layout from docs/protocol.md, in bytes.</summary>
    public long ByteLength => Data.ByteLength;

    public override string ToString() => $"Mesh {MeshId:x16} v={VertexCount} t={TriangleCount}";
}

/// <summary>Maps to InstanceUpsert / rs_instance_desc.</summary>
public sealed class InstanceRecord : IEquatable<InstanceRecord>
{
    public ulong InstanceId { get; init; }
    public ulong MeshId { get; init; }
    /// <summary>16 doubles, row-major, column-vector convention, model-unit to metre scale folded in.</summary>
    public double[] Transform { get; init; } = Matrix.Identity();
    public uint MaterialId { get; init; }
    public uint LayerId { get; init; }
    public uint ObjectIndex { get; init; }
    public bool Visible { get; init; } = true;
    public bool CastShadows { get; init; } = true;

    public bool Equals(InstanceRecord? o) =>
        o is not null && InstanceId == o.InstanceId && MeshId == o.MeshId && MaterialId == o.MaterialId &&
        LayerId == o.LayerId && ObjectIndex == o.ObjectIndex && Visible == o.Visible &&
        CastShadows == o.CastShadows && Matrix.Equal(Transform, o.Transform);

    public override bool Equals(object? obj) => Equals(obj as InstanceRecord);
    public override int GetHashCode() => InstanceId.GetHashCode();
    public override string ToString() => $"Instance {InstanceId:x16} mesh={MeshId:x16} mat={MaterialId} layer={LayerId}";
}

/// <summary>Maps to MaterialUpsert / rs_material_desc.</summary>
public sealed record MaterialRecord
{
    public uint MaterialId { get; init; }
    public string Name { get; init; } = "";
    public Rgb BaseColor { get; init; } = new(0.8f, 0.8f, 0.8f);
    public float Metallic { get; init; }
    public float Roughness { get; init; } = 0.5f;
    /// <summary>0.5 = IOR 1.5 dielectric (F0 = 4%).</summary>
    public float Specular { get; init; } = 0.5f;
    public float Transmission { get; init; }
    public float Ior { get; init; } = 1.5f;
    public float Alpha { get; init; } = 1f;
    public Rgb EmissionColor { get; init; }
    public float EmissionStrength { get; init; }
    public bool ThinWalled { get; init; }
    public string? BaseColorTexture { get; init; }

    // API 0.5 / MaterialUpsert extension (F6). Defaults leave the M0 wire layout unchanged.
    public float SpecularTint { get; init; }
    public float Anisotropic { get; init; }
    /// <summary>0..1 of a full turn.</summary>
    public float AnisotropicRotation { get; init; }
    public float Sheen { get; init; }
    public float SheenTint { get; init; }
    public float Clearcoat { get; init; }
    public float ClearcoatRoughness { get; init; }
    public float Subsurface { get; init; }
    /// <summary>Linear Rec.709.</summary>
    public Rgb SubsurfaceColor { get; init; }
    /// <summary>Metres; 0 = core default.</summary>
    public float SubsurfaceRadius { get; init; }
    /// <summary>Metres for a white texel above midlevel; 0 = no displacement.</summary>
    public float DisplacementScale { get; init; }
    public float DisplacementMidlevel { get; init; }
    public Rhinoscape.Protocol.DisplacementMethod DisplacementMethod { get; init; }
    public ValueList<TextureRecord> Textures { get; init; } = ValueList<TextureRecord>.Empty;
}

/// <summary>Maps to LayerUpsert / rs_layer_desc. Visible is the effective (parent-inherited) visibility.</summary>
public sealed record LayerRecord
{
    public uint LayerId { get; init; }
    public string FullPath { get; init; } = "";
    public Rgb Color { get; init; }
    public bool Visible { get; init; } = true;
}

public enum CameraProjection : uint
{
    Perspective = 0,
    Parallel = 1,
    TwoPoint = 2,
}

/// <summary>Maps to the Camera message / rs_camera_desc. Positions and lengths in metres.</summary>
public sealed record CameraRecord
{
    public CameraProjection Projection { get; init; }
    public Vec3 Eye { get; init; }
    public Vec3 Target { get; init; }
    public Vec3 Up { get; init; } = new(0, 0, 1);
    /// <summary>Full vertical field of view, perspective only.</summary>
    public double FovYDeg { get; init; } = 40;
    /// <summary>Full frame height in metres, parallel only.</summary>
    public double OrthoHeight { get; init; } = 10;
    /// <summary>Frustum centre offset in units of frame height (two-point perspective / shifted frusta).</summary>
    public double LensShiftX { get; init; }
    public double LensShiftY { get; init; }
    public double NearClip { get; init; } = 0.01;
    public double FarClip { get; init; } = 10000;
    /// <summary>Frustum width / height. Not in rs_camera_desc; the app needs it to match the viewport framing.</summary>
    public double FrustumAspect { get; init; } = 1.5;
    public string ViewportName { get; init; } = "";
    public string NamedView { get; init; } = "";
}

public enum EnvironmentKind : uint
{
    Uniform = 0,
    SunSky = 1,
    Hdri = 2,
}

/// <summary>Maps to the Environment message / rs_environment_desc.</summary>
public sealed record EnvironmentRecord
{
    public EnvironmentKind Kind { get; init; }
    public Rgb SkyColor { get; init; } = new(0.5f, 0.6f, 0.8f);
    public float Strength { get; init; } = 1f;
    /// <summary>Unit vector pointing towards the sun.</summary>
    public Vec3 SunDirection { get; init; } = new(0, 0, 1);
    public float SunStrength { get; init; } = 3f;
    public float SunAngleDeg { get; init; } = 0.53f;
    public string? HdriPath { get; init; }
    public float HdriRotationDeg { get; init; }
    public bool GroundShadowCatcher { get; init; }
    public uint GroundMode { get; init; }
    public double GroundElevation { get; init; }
    public Rhinoscape.Protocol.DocumentLight[] Lights { get; init; } = Array.Empty<Rhinoscape.Protocol.DocumentLight>();
}
