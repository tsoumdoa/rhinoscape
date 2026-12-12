using System.Collections;
using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin.Core;

/// <summary>
/// Immutable list with value equality, so records holding lists (MaterialSource,
/// MaterialRecord) still compare by content. SceneStore relies on that to skip
/// unchanged materials.
/// </summary>
public sealed class ValueList<T> : IReadOnlyList<T>, IEquatable<ValueList<T>>
{
    public static readonly ValueList<T> Empty = new(Array.Empty<T>());
    private readonly T[] _items;

    public ValueList(IEnumerable<T> items) => _items = items.ToArray();

    public int Count => _items.Length;
    public T this[int index] => _items[index];
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();

    public bool Equals(ValueList<T>? other) =>
        other is not null && (ReferenceEquals(this, other) || _items.SequenceEqual(other._items));
    public override bool Equals(object? obj) => Equals(obj as ValueList<T>);
    public override int GetHashCode()
    {
        int h = 17;
        foreach (var x in _items) h = unchecked(h * 31 + (x is null ? 0 : EqualityComparer<T>.Default.GetHashCode(x)));
        return h;
    }
    public T[] ToArray() => (T[])_items.Clone();
    public override string ToString() => $"[{_items.Length}]";
}

/// <summary>Rhino's standard material child slots (RenderMaterial.StandardChildSlots, matched by name).</summary>
public enum RhinoTextureSlot
{
    Diffuse,
    Transparency,
    Bump,
    Environment,
    PbrBaseColor,
    PbrSubsurface,
    PbrSubSurfaceScattering,
    PbrSubsurfaceScatteringRadius,
    PbrMetallic,
    PbrSpecular,
    PbrSpecularTint,
    PbrRoughness,
    PbrAnisotropic,
    PbrAnisotropicRotation,
    PbrSheen,
    PbrSheenTint,
    PbrClearcoat,
    PbrClearcoatRoughness,
    PbrOpacityIor,
    PbrOpacity,
    PbrOpacityRoughness,
    PbrEmission,
    PbrAmbientOcclusion,
    PbrDisplacement,
    PbrClearcoatBump,
    PbrAlpha,
}

/// <summary>Rhino.Render.TextureProjectionMode, same values.</summary>
public enum RhinoProjection
{
    MappingChannel = 0,
    View = 1,
    Wcs = 2,
    EnvironmentMap = 3,
    WcsBox = 4,
    Screen = 5,
}

/// <summary>One texture in a Rhino material child slot, copied out of RhinoCommon.</summary>
public sealed record TextureSource
{
    public RhinoTextureSlot Slot { get; init; }
    /// <summary>Image file on disk: the bitmap itself, or a baked simulation of a procedural.</summary>
    public string Path { get; init; } = "";
    /// <summary>RenderContent.ChildSlotAmount: a percentage, typically 0..100.</summary>
    public double Amount { get; init; } = 100;
    public bool IsNormalMap { get; init; }
    public bool IsLinear { get; init; }
    public RhinoProjection Projection { get; init; }
    public bool Repeating { get; init; } = true;
    public int MappingChannel { get; init; } = 1;
    /// <summary>RenderTexture.LocalMappingTransform, 4x4 row-major; null = identity.</summary>
    public ValueList<double>? LocalMapping { get; init; }
}

/// <summary>Maps to protocol MaterialTexture / rs_texture_desc.</summary>
public sealed record TextureRecord
{
    public TextureSlot Slot { get; init; }
    public string Path { get; init; } = "";
    public float Amount { get; init; } = 1f;
    public TextureFlags Flags { get; init; }
    public TextureProjection Projection { get; init; }
    /// <summary>Row-major 3x4 affine applied to (u, v, 0) or the world position in metres; null = identity.</summary>
    public ValueList<float>? Transform { get; init; }
    public float BoxBlend { get; init; }
}

/// <summary>Rhino child slots to core texture slots.</summary>
public static class TextureTranslator
{
    /// <summary>Displacement height in metres for a white texel at 100 % amount.</summary>
    public const float DisplacementMetresAt100 = 0.01f;
    /// <summary>Upper bound for bump, normal and displacement strength (Rhino allows more than 100 %).</summary>
    public const float MaxStrength = 10f;
    public const float WcsBoxBlend = 0.1f;

    /// <summary>Slots with no core equivalent; logged once by the plugin, not translated.</summary>
    public static bool IsSupported(RhinoTextureSlot s) => s is not (RhinoTextureSlot.Environment or
        RhinoTextureSlot.PbrOpacityIor or RhinoTextureSlot.PbrOpacityRoughness or
        RhinoTextureSlot.PbrAmbientOcclusion or RhinoTextureSlot.PbrSubsurfaceScatteringRadius);

    /// <summary>Rhino amount (percent) to the 0..1 blend weight the core expects.</summary>
    public static float NormaliseAmount(double percent, bool strength)
    {
        if (double.IsNaN(percent) || percent <= 0) return 0f;
        float v = (float)(percent / 100.0);
        return Math.Min(v, strength ? MaxStrength : 1f);
    }

    /// <summary>Heuristic for bump slots holding a tangent-space normal map Rhino did not flag.</summary>
    public static bool LooksLikeNormalMap(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        return name.Contains("normal") || name.EndsWith("_nrm") || name.EndsWith("_nor") ||
               name.EndsWith("_nor_gl") || name.EndsWith("_nor_dx") || name.EndsWith("_n") ||
               name.Contains("_nrm_") || name.Contains("_nor_");
    }

    /// <summary>DirectX (green-down) normal maps by common naming conventions.</summary>
    public static bool LooksLikeDirectX(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        return name.EndsWith("_dx") || name.Contains("normaldx") || name.Contains("_dx_") || name.Contains("directx");
    }

    /// <summary>
    /// Translates one Rhino slot texture. Returns null for unsupported slots, missing paths and
    /// zero amounts. Rhino stores WCS repeats per metre even in millimetre documents.
    /// </summary>
    public static TextureRecord? Translate(TextureSource t)
    {
        if (string.IsNullOrWhiteSpace(t.Path) || !IsSupported(t.Slot)) return null;
        var flags = TextureFlags.None;
        TextureSlot slot;
        bool strength = false;
        switch (t.Slot)
        {
            case RhinoTextureSlot.Diffuse:
            case RhinoTextureSlot.PbrBaseColor: slot = TextureSlot.BaseColor; break;
            case RhinoTextureSlot.PbrMetallic: slot = TextureSlot.Metallic; break;
            case RhinoTextureSlot.PbrRoughness: slot = TextureSlot.Roughness; break;
            case RhinoTextureSlot.PbrSpecular: slot = TextureSlot.Specular; break;
            case RhinoTextureSlot.PbrSpecularTint: slot = TextureSlot.SpecularTint; break;
            // PBR opacity: white = opaque, so it drives transmission inverted.
            case RhinoTextureSlot.PbrOpacity: slot = TextureSlot.Transmission; flags |= TextureFlags.Invert; break;
            // Legacy transparency and PBR alpha: white = opaque, black = cut out.
            case RhinoTextureSlot.Transparency:
            case RhinoTextureSlot.PbrAlpha: slot = TextureSlot.Alpha; break;
            case RhinoTextureSlot.PbrEmission: slot = TextureSlot.Emission; break;
            case RhinoTextureSlot.PbrClearcoat: slot = TextureSlot.Clearcoat; break;
            case RhinoTextureSlot.PbrClearcoatRoughness: slot = TextureSlot.ClearcoatRoughness; break;
            case RhinoTextureSlot.PbrSheen: slot = TextureSlot.Sheen; break;
            case RhinoTextureSlot.PbrSheenTint: slot = TextureSlot.SheenTint; break;
            case RhinoTextureSlot.PbrSubsurface: slot = TextureSlot.Subsurface; break;
            case RhinoTextureSlot.PbrSubSurfaceScattering: slot = TextureSlot.SubsurfaceColor; break;
            case RhinoTextureSlot.PbrAnisotropic: slot = TextureSlot.Anisotropic; break;
            case RhinoTextureSlot.PbrAnisotropicRotation: slot = TextureSlot.AnisotropicRotation; break;
            case RhinoTextureSlot.PbrDisplacement: slot = TextureSlot.Displacement; strength = true; break;
            case RhinoTextureSlot.Bump:
            case RhinoTextureSlot.PbrClearcoatBump:
                strength = true;
                bool normal = t.IsNormalMap || LooksLikeNormalMap(t.Path);
                if (normal)
                {
                    flags |= TextureFlags.NormalMap;
                    if (LooksLikeDirectX(t.Path)) flags |= TextureFlags.NormalDirectX;
                }
                slot = t.Slot == RhinoTextureSlot.PbrClearcoatBump ? TextureSlot.ClearcoatBump
                     : normal ? TextureSlot.Normal : TextureSlot.Bump;
                break;
            default: return null;
        }

        float amount = NormaliseAmount(t.Amount, strength);
        if (amount <= 0f) return null;
        // Displacement carries its strength in DisplacementScale so the midlevel stays in image units.
        if (slot == TextureSlot.Displacement) amount = 1f;

        if (t.IsLinear) flags |= TextureFlags.Linear;
        if (!t.Repeating) flags |= TextureFlags.Clamp;

        var projection = t.Projection switch
        {
            RhinoProjection.Wcs => TextureProjection.WorldPlanar,
            RhinoProjection.WcsBox => TextureProjection.WorldBox,
            _ => TextureProjection.Uv,
        };
        return new TextureRecord
        {
            Slot = slot,
            Path = t.Path,
            Amount = amount,
            Flags = flags,
            Projection = projection,
            Transform = MappingTransform(t.LocalMapping),
            BoxBlend = projection == TextureProjection.WorldBox ? WcsBoxBlend : 0f,
        };
    }

    /// <summary>
    /// Convert Rhino's local UVW or world transform to a 3x4 affine matrix.
    /// Both Rhino WCS and the core use metres. Identity returns null.
    /// </summary>
    public static ValueList<float>? MappingTransform(IReadOnlyList<double>? m)
    {
        var r = new float[12];
        bool valid = m is { Count: 16 } && m.All(v => !double.IsNaN(v) && !double.IsInfinity(v));
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 4; col++)
            {
                double v = valid ? m![row * 4 + col] : (row == col ? 1.0 : 0.0);
                r[row * 4 + col] = (float)v;
            }
        bool identity = true;
        for (int i = 0; i < 12; i++)
            if (Math.Abs(r[i] - (i % 5 == 0 ? 1f : 0f)) > 1e-7f) { identity = false; break; }
        return identity ? null : new ValueList<float>(r);
    }
}
