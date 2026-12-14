namespace Rhinoscape.App.Scene;

// Managed scene records, shaped like the protocol's upsert messages
// (docs/protocol.md) and the structs in core.h. Colours are linear Rec.709,
// transforms are 16 doubles row-major with column vectors (Rhino's Transform).

public sealed record MeshData(float[] Positions, uint[] Indices, float[]? Normals = null, float[]? Uvs = null)
{
    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => Indices.Length / 3;
}

public readonly record struct Rgb(float R, float G, float B)
{
    public static Rgb Gray(float v) => new(v, v, v);

    /// <summary>From an sRGB-encoded 0..255 colour (e.g. a Rhino layer colour) to linear.</summary>
    public static Rgb FromSrgb8(byte r, byte g, byte b) => new(ToLinear(r / 255f), ToLinear(g / 255f), ToLinear(b / 255f));

    private static float ToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
}

public sealed record InstanceData(
    ulong MeshId,
    double[] Transform,
    uint MaterialId,
    uint LayerId,
    uint ObjectIndex,
    bool Visible = true,
    bool CastShadows = true);

public sealed record MaterialData(
    Rgb BaseColor,
    float Metallic = 0f,
    float Roughness = 0.5f,
    float Specular = 0.5f,
    float Transmission = 0f,
    float Ior = 1.5f,
    float Alpha = 1f,
    Rgb EmissionColor = default,
    float EmissionStrength = 0f,
    bool ThinWalled = false,
    string? BaseColorTexture = null,
    string? Name = null,
    // API 0.5 (rs_material_desc, see docs/materials.md).
    float SpecularTint = 0f,
    float Anisotropic = 0f,
    float AnisotropicRotation = 0f,
    float Sheen = 0f,
    float SheenTint = 0f,
    float Clearcoat = 0f,
    float ClearcoatRoughness = 0f,
    float Subsurface = 0f,
    Rgb SubsurfaceColor = default,
    float SubsurfaceRadius = 0f,
    float DisplacementScale = 0f,
    float DisplacementMidlevel = 0f,
    uint DisplacementMethod = 0,
    IReadOnlyList<TextureData>? Textures = null);

/// <summary>One image on one material channel (rs_texture_desc). Slot, Flags and Projection use the core's values.</summary>
public sealed record TextureData(
    uint Slot,
    string Path,
    float Amount = 1f,
    uint Flags = 0,
    uint Projection = 0,
    float[]? Transform = null,
    float BoxBlend = 0f);

/// <summary><paramref name="Flags"/>: rs_layer_desc.flags as read from a scene file. When null the
/// flags follow <paramref name="FullPath"/> (glass) and <paramref name="Ghost"/>.</summary>
public sealed record LayerData(Rgb Color, bool Visible = true, string? FullPath = null, bool Ghost = false, uint? Flags = null);

public enum Projection { Perspective, Parallel, TwoPoint }

public sealed record CameraData(
    Vec3 Eye,
    Vec3 Target,
    Vec3 Up,
    Projection Projection = Projection.Perspective,
    double FovYDeg = 40,
    double OrthoHeight = 10,
    double LensShiftX = 0,
    double LensShiftY = 0,
    double NearClip = 0.01,
    double FarClip = 1e5);

public enum EnvironmentKind { Uniform, SunSky, Hdri }

public sealed record EnvironmentData(
    EnvironmentKind Kind,
    Rgb SkyColor,
    float Strength,
    Vec3 SunDirection,
    float SunStrength,
    float SunAngleDeg = 0.5f,
    string? HdriPath = null,
    float HdriRotationDeg = 0f,
    bool GroundShadowCatcher = false,
    uint GroundMode = 0,
    double GroundElevation = 0,
    Rhinoscape.Protocol.DocumentLight[]? Lights = null);

public readonly record struct Vec3(double X, double Y, double Z)
{
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Dot(Vec3 b) => X * b.X + Y * b.Y + Z * b.Z;
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public Vec3 Normalized() { var l = Length; return l > 0 ? this * (1 / l) : this; }
    public static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static readonly Vec3 UnitZ = new(0, 0, 1);
}

public static class Transforms
{
    public static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    /// <summary>Scale then translate (row-major, column vectors: translation in the 4th column).</summary>
    public static double[] ScaleTranslate(double sx, double sy, double sz, double tx, double ty, double tz)
        => [sx, 0, 0, tx, 0, sy, 0, ty, 0, 0, sz, tz, 0, 0, 0, 1];

    /// <summary>Rotation about Z by <paramref name="radians"/>, uniform scale, then translation.</summary>
    public static double[] RotateZScaleTranslate(double radians, double s, double tx, double ty, double tz)
    {
        double c = Math.Cos(radians) * s, n = Math.Sin(radians) * s;
        return [c, -n, 0, tx, n, c, 0, ty, 0, 0, s, tz, 0, 0, 0, 1];
    }
}
