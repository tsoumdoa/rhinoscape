namespace Rhinoscape.Protocol;

// MaterialUpsert API 0.5 extension (design doc F6): Principled BSDF fields beyond the M0 set and
// image textures per channel. Mirrors rs_material_desc / rs_texture_desc in core.h; see
// docs/materials.md for the meaning of each field and docs/protocol.md for the wire layout.
//
// Wire format: the extension is an optional trailing block after BaseColorTexture,
//   u32 byteLength, then SpecularTint, Anisotropic, AnisotropicRotation, Sheen, SheenTint,
//   Clearcoat, ClearcoatRoughness, Subsurface (f32 each), SubsurfaceColor (colour),
//   SubsurfaceRadius, DisplacementScale, DisplacementMidlevel (f32), DisplacementMethod (u32),
//   u32 texture count, then per texture: u32 byteLength, Slot (u32), Path (string), Amount (f32),
//   Flags (u32), Projection (u32), Transform (12 x f32), BoxBlend (f32).
// A material whose extension fields all have their defaults is written without the block, byte
// for byte as before. Readers accept payloads without the block, and skip bytes a newer writer
// appends after the known fields of the block or of a texture record.

/// <summary>Material channel a texture drives. Mirrors rs_texture_slot.</summary>
public enum TextureSlot : uint
{
    BaseColor = 0,
    Metallic = 1,
    Roughness = 2,
    Specular = 3,
    SpecularTint = 4,
    Transmission = 5,
    Alpha = 6,
    Emission = 7,
    Bump = 8,
    Normal = 9,
    Displacement = 10,
    Clearcoat = 11,
    ClearcoatRoughness = 12,
    ClearcoatBump = 13,
    Sheen = 14,
    SheenTint = 15,
    Subsurface = 16,
    SubsurfaceColor = 17,
    Anisotropic = 18,
    AnisotropicRotation = 19,
}

/// <summary>Mirrors the RS_TEXF_* flags.</summary>
[Flags]
public enum TextureFlags : uint
{
    None = 0,
    /// <summary>Value slots use 1 - value.</summary>
    Invert = 1,
    /// <summary>Value slots read the image's alpha channel instead of its luminance.</summary>
    AlphaChannel = 2,
    /// <summary>Colour slots: the pixels are scene-linear (default: integer images are sRGB).</summary>
    Linear = 4,
    /// <summary>No tiling: outside 0..1 the texture has no effect.</summary>
    Clamp = 8,
    /// <summary>Bump / ClearcoatBump hold a tangent-space normal map.</summary>
    NormalMap = 16,
    /// <summary>Normal map with green pointing down.</summary>
    NormalDirectX = 32,
    /// <summary>Nearest-pixel filtering.</summary>
    Closest = 64,
}

/// <summary>Mirrors rs_texture_projection.</summary>
public enum TextureProjection : uint
{
    /// <summary>The mesh UVs.</summary>
    Uv = 0,
    /// <summary>World position in metres, image x and y after the transform.</summary>
    WorldPlanar = 1,
    /// <summary>World position in metres, projected along the dominant normal axis.</summary>
    WorldBox = 2,
}

/// <summary>Mirrors rs_displacement_method.</summary>
public enum DisplacementMethod : uint
{
    Bump = 0,
    True = 1,
}

/// <summary>One image bound to one material channel. Mirrors rs_texture_desc.</summary>
public sealed class MaterialTexture
{
    public const int TransformLength = 12;

    public TextureSlot Slot { get; set; }
    /// <summary>Local image path on the plugin's machine.</summary>
    public string Path { get; set; } = "";
    /// <summary>0..1 blend weight; strength for bump, normal and coat bump maps.</summary>
    public float Amount { get; set; } = 1f;
    public TextureFlags Flags { get; set; }
    public TextureProjection Projection { get; set; }
    /// <summary>
    /// Row-major 3x4 affine from (u, v, 0, 1), or from the world position in metres, to image
    /// coordinates. 12 floats; null or all zero means identity.
    /// </summary>
    public float[]? Transform { get; set; }
    /// <summary>WorldBox: 0 hard seams .. 1 soft.</summary>
    public float BoxBlend { get; set; }

    public static float[] Identity() => new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0 };

    public MaterialTexture Clone()
    {
        var c = (MaterialTexture)MemberwiseClone();
        c.Transform = (float[]?)Transform?.Clone();
        return c;
    }

    internal void Write(PayloadWriter w)
    {
        if (Transform is not null && Transform.Length != TransformLength)
            throw new InvalidOperationException("MaterialTexture.Transform must have 12 elements.");
        if (Path is null) throw new InvalidOperationException("MaterialTexture.Path is null.");
        int at = w.Length;
        w.U32(0); // record length, patched below
        w.U32((uint)Slot); w.Str(Path); w.F32(Amount); w.U32((uint)Flags); w.U32((uint)Projection);
        var t = Transform ?? Identity();
        for (int i = 0; i < TransformLength; i++) w.F32(t[i]);
        w.F32(BoxBlend);
        LittleEndian.WriteU32(w.Buffer, at, (uint)(w.Length - at - 4));
    }

    internal static MaterialTexture Read(PayloadReader r)
    {
        var rec = r.Slice(ReadLength(r, "texture record"));
        var t = new MaterialTexture
        {
            Slot = (TextureSlot)rec.U32(), Path = rec.Str(), Amount = rec.F32(), Flags = (TextureFlags)rec.U32(),
            Projection = (TextureProjection)rec.U32(),
        };
        var m = new float[TransformLength];
        for (int i = 0; i < TransformLength; i++) m[i] = rec.F32();
        t.Transform = m;
        t.BoxBlend = rec.F32();
        return t; // bytes left in rec come from a newer writer: skipped
    }

    internal static int ReadLength(PayloadReader r, string what)
    {
        uint n = r.U32();
        if (n > (uint)r.Remaining) throw new ProtocolDecodeException($"MaterialUpsert {what} length {n} exceeds payload.");
        return (int)n;
    }

    public override string ToString() => $"{Slot} '{Path}' x{Amount:0.###} {Flags} {Projection}";
}

public sealed partial class MaterialUpsert
{
    /// <summary>Upper bound on <see cref="Textures"/> (rs_material_desc allows 64).</summary>
    public const int MaxTextures = 64;

    /// <summary>0..1, tints the dielectric reflection towards the base colour.</summary>
    public float SpecularTint { get; set; }
    public float Anisotropic { get; set; }
    /// <summary>0..1 of a full turn.</summary>
    public float AnisotropicRotation { get; set; }
    public float Sheen { get; set; }
    /// <summary>0..1, white .. base colour.</summary>
    public float SheenTint { get; set; }
    /// <summary>0..1 lacquer layer (IOR 1.5).</summary>
    public float Clearcoat { get; set; }
    public float ClearcoatRoughness { get; set; }
    public float Subsurface { get; set; }
    /// <summary>Linear scattering colour; black = the base colour.</summary>
    public Color3 SubsurfaceColor { get; set; }
    /// <summary>Mean free path in metres; 0 = core default (0.01).</summary>
    public float SubsurfaceRadius { get; set; }
    /// <summary>Metres for a displacement image value of 1 above the midlevel; 0 = off.</summary>
    public float DisplacementScale { get; set; }
    public float DisplacementMidlevel { get; set; }
    public DisplacementMethod DisplacementMethod { get; set; }
    /// <summary>Image textures, at most <see cref="MaxTextures"/>. Never null.</summary>
    public List<MaterialTexture> Textures { get; set; } = new();

    /// <summary>True when any extension field differs from its default (the trailing block is written).</summary>
    public bool HasExtension =>
        SpecularTint != 0 || Anisotropic != 0 || AnisotropicRotation != 0 || Sheen != 0 || SheenTint != 0 || Clearcoat != 0 ||
        ClearcoatRoughness != 0 || Subsurface != 0 || !SubsurfaceColor.Equals(default) || SubsurfaceRadius != 0 ||
        DisplacementScale != 0 || DisplacementMidlevel != 0 || DisplacementMethod != DisplacementMethod.Bump || Textures is { Count: > 0 };

    /// <summary>
    /// The texture of a slot, or null. With several textures in one slot (allowed, blended in order) returns the first.
    /// </summary>
    public MaterialTexture? TextureFor(TextureSlot slot) => Textures?.Find(t => t.Slot == slot);

    /// <summary>Deep copy (textures and their transforms included).</summary>
    public MaterialUpsert Clone()
    {
        var c = (MaterialUpsert)MemberwiseClone();
        c.Textures = Textures?.Select(t => t.Clone()).ToList() ?? new();
        return c;
    }

    private void WriteExtension(PayloadWriter w)
    {
        if (!HasExtension) return;
        var textures = Textures ?? new List<MaterialTexture>();
        if (textures.Count > MaxTextures) throw new InvalidOperationException($"MaterialUpsert has more than {MaxTextures} textures.");
        int at = w.Length;
        w.U32(0); // block length, patched below
        w.F32(SpecularTint); w.F32(Anisotropic); w.F32(AnisotropicRotation); w.F32(Sheen); w.F32(SheenTint);
        w.F32(Clearcoat); w.F32(ClearcoatRoughness); w.F32(Subsurface); w.Color(SubsurfaceColor); w.F32(SubsurfaceRadius);
        w.F32(DisplacementScale); w.F32(DisplacementMidlevel); w.U32((uint)DisplacementMethod);
        w.U32((uint)textures.Count);
        foreach (var t in textures) (t ?? throw new InvalidOperationException("Null MaterialTexture.")).Write(w);
        LittleEndian.WriteU32(w.Buffer, at, (uint)(w.Length - at - 4));
    }

    private void ReadExtension(PayloadReader r)
    {
        if (r.Remaining == 0) return; // M0 writer, or nothing to extend
        var b = r.Slice(MaterialTexture.ReadLength(r, "extension"));
        SpecularTint = b.F32(); Anisotropic = b.F32(); AnisotropicRotation = b.F32(); Sheen = b.F32(); SheenTint = b.F32();
        Clearcoat = b.F32(); ClearcoatRoughness = b.F32(); Subsurface = b.F32(); SubsurfaceColor = b.Color(); SubsurfaceRadius = b.F32();
        DisplacementScale = b.F32(); DisplacementMidlevel = b.F32(); DisplacementMethod = (DisplacementMethod)b.U32();
        uint n = b.U32();
        if (n > MaxTextures) throw new ProtocolDecodeException($"MaterialUpsert texture count {n} exceeds {MaxTextures}.");
        var list = new List<MaterialTexture>((int)n);
        for (uint i = 0; i < n; i++) list.Add(MaterialTexture.Read(b));
        Textures = list;
        // Bytes left in b come from a newer writer: skipped.
    }
}
