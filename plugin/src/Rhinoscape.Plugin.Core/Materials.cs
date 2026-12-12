namespace Rhinoscape.Plugin.Core;

/// <summary>Which Rhino material type a material came from (RenderMaterial.TypeId).</summary>
public enum MaterialKind
{
    Custom,          // legacy "Custom" material or unknown type: use the legacy fields
    PhysicallyBased,
    Plaster,
    Plastic,
    Paint,
    Metal,
    Glass,
    Gem,
    Emission,
    Picture,
    Default,         // Rhino's default material (no material assigned)
}

/// <summary>
/// Material data copied out of RhinoCommon: RenderMaterial.ToMaterial() gives a legacy
/// DocObjects.Material whose PBR block is filled when the material is physically based.
/// Colours are sRGB-encoded 0..1 (PBR emission may exceed 1).
/// </summary>
public sealed record MaterialSource
{
    public string Name { get; init; } = "";
    public MaterialKind Kind { get; init; }

    // Physically based block (Material.PhysicallyBased), valid when IsPhysicallyBased.
    public bool IsPhysicallyBased { get; init; }
    public Rgb PbrBaseColor { get; init; } = new(0.8f, 0.8f, 0.8f);
    public double PbrMetallic { get; init; }
    public double PbrRoughness { get; init; } = 0.5;
    public double PbrSpecular { get; init; } = 0.5;
    public double PbrOpacity { get; init; } = 1;
    public double PbrOpacityIor { get; init; } = 1.5;
    public double PbrOpacityRoughness { get; init; }
    public double PbrAlpha { get; init; } = 1;
    public Rgb PbrEmission { get; init; }

    // Legacy block (DocObjects.Material).
    public Rgb Diffuse { get; init; } = new(0.8f, 0.8f, 0.8f);
    public Rgb Reflection { get; init; } = new(1, 1, 1);
    public Rgb TransparentColor { get; init; } = new(1, 1, 1);
    public Rgb Emission { get; init; }
    /// <summary>0..1.</summary>
    public double Reflectivity { get; init; }
    /// <summary>0..255 (Material.MaxShine).</summary>
    public double Shine { get; init; }
    /// <summary>0..1.</summary>
    public double Transparency { get; init; }
    public double Ior { get; init; } = 1.5;
    public string? DiffuseTexturePath { get; init; }
}

public static class MaterialTranslator
{
    public const float DefaultIor = 1.5f;

    /// <summary>Rhino's default (unassigned) material: a white plaster.</summary>
    public static MaterialRecord DefaultMaterial(uint id) => new()
    {
        MaterialId = id,
        Name = "Rhino default",
        BaseColor = ColorSpace.SrgbToLinear(new Rgb(0.9f, 0.9f, 0.9f)),
        Roughness = 0.9f,
        Specular = 0.3f,
    };

    /// <summary>Best-effort conversion to the core's PBR model.</summary>
    public static MaterialRecord Translate(uint id, MaterialSource s)
    {
        if (s.Kind == MaterialKind.Default) return DefaultMaterial(id) with { Name = s.Name.Length > 0 ? s.Name : "Rhino default" };
        if (s.IsPhysicallyBased || s.Kind == MaterialKind.PhysicallyBased) return FromPbr(id, s);

        var diffuse = ColorSpace.SrgbToLinear(s.Diffuse);
        var reflection = ColorSpace.SrgbToLinear(s.Reflection);
        var emission = ColorSpace.SrgbToLinear(s.Emission);
        float gloss = Clamp01((float)(s.Shine / 255.0));
        float transparency = Clamp01((float)s.Transparency);
        float ior = s.Ior >= 1.0 ? (float)s.Ior : DefaultIor;

        var m = new MaterialRecord
        {
            MaterialId = id,
            Name = s.Name,
            BaseColor = diffuse,
            Roughness = Clamp(1f - gloss, 0.05f, 1f),
            Specular = 0.5f,
            Ior = ior,
            BaseColorTexture = s.DiffuseTexturePath,
        };

        switch (s.Kind)
        {
            case MaterialKind.Plaster:
                m = m with { Roughness = 0.95f, Specular = 0.25f, Transmission = 0 };
                break;
            case MaterialKind.Plastic:
            case MaterialKind.Paint:
                m = m with { Roughness = Clamp(1f - gloss, 0.05f, 0.7f), Specular = 0.5f };
                break;
            case MaterialKind.Metal:
                // Rhino's metal stores its tint as the reflection colour; fall back to diffuse.
                var tint = IsBlack(reflection) || IsWhite(reflection) ? diffuse : reflection;
                m = m with { BaseColor = tint, Metallic = 1f, Roughness = Clamp(1f - gloss, 0.02f, 1f) };
                break;
            case MaterialKind.Glass:
            case MaterialKind.Gem:
                // RDK glass converts to a legacy material with a transparent colour and IOR.
                var glassTint = ColorSpace.SrgbToLinear(s.TransparentColor);
                m = m with
                {
                    BaseColor = IsBlack(glassTint) ? new Rgb(1, 1, 1) : glassTint,
                    Transmission = 1f,
                    Roughness = 0f,
                    Ior = s.Ior >= 1.0 ? ior : (s.Kind == MaterialKind.Gem ? 2.42f : DefaultIor),
                };
                break;
            case MaterialKind.Emission:
                var e = IsBlack(emission) ? diffuse : emission;
                m = m with { EmissionColor = e, EmissionStrength = 1f };
                break;
            default: // Custom, Picture
                m = m with
                {
                    Transmission = transparency,
                    Metallic = 0f,
                    // A reflective legacy material with a low-shine lobe is still mostly diffuse.
                    Specular = Clamp(0.5f + 0.5f * (float)s.Reflectivity, 0f, 1f),
                };
                if (transparency > 0)
                {
                    var tc = ColorSpace.SrgbToLinear(s.TransparentColor);
                    m = m with { BaseColor = Lerp(diffuse, tc, transparency) };
                }
                break;
        }

        if (!IsBlack(emission) && s.Kind != MaterialKind.Emission)
            m = m with { EmissionColor = emission, EmissionStrength = 1f };
        return m;
    }

    private static MaterialRecord FromPbr(uint id, MaterialSource s)
    {
        var emission = ColorSpace.SrgbToLinear(s.PbrEmission);
        float opacity = Clamp01((float)s.PbrOpacity);
        return new MaterialRecord
        {
            MaterialId = id,
            Name = s.Name,
            BaseColor = ColorSpace.SrgbToLinear(s.PbrBaseColor),
            Metallic = Clamp01((float)s.PbrMetallic),
            Roughness = Clamp01((float)(opacity < 1 && s.PbrOpacityRoughness > 0 ? Math.Max(s.PbrRoughness, s.PbrOpacityRoughness) : s.PbrRoughness)),
            Specular = Clamp01((float)s.PbrSpecular),
            Transmission = 1f - opacity,
            Ior = s.PbrOpacityIor >= 1.0 ? (float)s.PbrOpacityIor : DefaultIor,
            Alpha = Clamp01((float)s.PbrAlpha),
            EmissionColor = emission,
            EmissionStrength = IsBlack(emission) ? 0f : 1f,
            BaseColorTexture = s.DiffuseTexturePath,
        };
    }

    private static bool IsBlack(Rgb c) => c.R <= 1e-6f && c.G <= 1e-6f && c.B <= 1e-6f;
    private static bool IsWhite(Rgb c) => c.R >= 0.999f && c.G >= 0.999f && c.B >= 0.999f;
    private static float Clamp01(float v) => Clamp(v, 0f, 1f);
    private static float Clamp(float v, float lo, float hi) => float.IsNaN(v) ? lo : v < lo ? lo : v > hi ? hi : v;
    private static Rgb Lerp(Rgb a, Rgb b, float t) => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);
}
