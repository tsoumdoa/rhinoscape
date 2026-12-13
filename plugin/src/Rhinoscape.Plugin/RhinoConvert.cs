using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Render;
using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin;

/// <summary>The only place RhinoCommon types are turned into Rhino-independent sources.</summary>
internal static class RhinoConvert
{
    /// <summary>Metres per model unit, including custom unit systems (scale stored in the document).</summary>
    public static double MetresPerUnit(RhinoDoc doc)
    {
        if (doc.ModelUnitSystem == UnitSystem.CustomUnits)
            return doc.GetCustomUnitSystem(true, out _, out double metresPerCustomUnit) && metresPerCustomUnit > 0 && !double.IsNaN(metresPerCustomUnit)
                ? metresPerCustomUnit
                : 1.0;
        var known = Units.MetresPerUnit((int)doc.ModelUnitSystem);
        if (known.HasValue) return known.Value;
        var s = RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Meters); // None and future systems
        return s > 0 && !double.IsNaN(s) ? s : 1.0;
    }

    public static double[] ToArray(Transform t) => new[]
    {
        t.M00, t.M01, t.M02, t.M03,
        t.M10, t.M11, t.M12, t.M13,
        t.M20, t.M21, t.M22, t.M23,
        t.M30, t.M31, t.M32, t.M33,
    };

    public static Vec3 ToVec(Point3d p) => new(p.X, p.Y, p.Z);
    public static Vec3 ToVec(Vector3d v) => new(v.X, v.Y, v.Z);

    /// <summary>
    /// Copies a Rhino render mesh out into a triangle mesh rebased to its bounding-box centre.
    /// Positions are read in double precision (Rhino may store double vertices) so geometry far
    /// from the world origin keeps its precision; the origin goes into the instance transform.
    /// </summary>
    public static RebasedMesh? ToMesh(Mesh m)
    {
        int vc = m.Vertices.Count;
        if (vc < 3 || m.Faces.Count == 0) return null;
        var pts = m.Vertices.ToPoint3dArray();
        var positions = new double[pts.Length * 3];
        for (int i = 0; i < pts.Length; i++)
        {
            positions[i * 3] = pts[i].X; positions[i * 3 + 1] = pts[i].Y; positions[i * 3 + 2] = pts[i].Z;
        }
        var normals = m.Normals.Count == vc ? m.Normals.ToFloatArray() : null;
        var uvs = m.TextureCoordinates.Count == vc ? m.TextureCoordinates.ToFloatArray() : null;
        var faces = m.Faces.ToIntArray(false);
        if (faces.Length != m.Faces.Count * 4)
        {
            // Defensive: the 4-per-face layout of ToIntArray(false) is assumed, not documented.
            faces = new int[m.Faces.Count * 4];
            for (int i = 0; i < m.Faces.Count; i++)
            {
                var f = m.Faces[i];
                faces[i * 4] = f.A; faces[i * 4 + 1] = f.B; faces[i * 4 + 2] = f.C; faces[i * 4 + 3] = f.D;
            }
        }
        return MeshBuilder.FromRhinoFacesRebased(positions, normals, uvs, faces);
    }

    public static IEnumerable<LayerSource> Layers(RhinoDoc doc)
    {
        foreach (var l in doc.Layers)
        {
            if (l == null) continue;
            yield return new LayerSource
            {
                Id = l.Id,
                ParentId = l.ParentLayerId,
                FullPath = l.FullPath ?? l.Name ?? "",
                Visible = l.IsVisible,
                IsDeleted = l.IsDeleted,
                R = l.Color.R,
                G = l.Color.G,
                B = l.Color.B,
            };
        }
    }

    public static CameraSource Camera(RhinoViewport vp)
    {
        var vi = new ViewportInfo(vp);
        vi.GetFrustum(out double l, out double r, out double b, out double t, out double n, out double f);
        return new CameraSource
        {
            IsTwoPoint = vi.IsTwoPointPerspectiveProjection,
            IsParallel = vi.IsParallelProjection,
            Location = ToVec(vi.CameraLocation),
            Direction = ToVec(vi.CameraDirection),
            Up = ToVec(vi.CameraUp),
            Target = ToVec(vi.TargetPoint),
            Left = l, Right = r, Bottom = b, Top = t, Near = n, Far = f,
            ViewportName = vp.Name ?? "",
        };
    }

    public static EnvironmentRecord Sun(Light? sun)
    {
        if (sun == null) return SunMath.FromSun(false, new Vec3(0, 0, -1), 0);
        return SunMath.FromSun(sun.IsEnabled, ToVec(sun.Direction), sun.Intensity);
    }

    public static MaterialSource Material(RenderMaterial? rm, double metresPerUnit = 1.0)
    {
        if (rm == null) return new MaterialSource { Kind = MaterialKind.Default, Name = "Rhino default" };
        var kind = KindOf(rm.TypeId);
        using var m = rm.ToMaterial(RenderTexture.TextureGeneration.Skip);
        // Skip avoids baking procedurals and can omit the bitmap from the
        // simulated material. Read the active file slot directly in that case.
        var slot = m.IsPhysicallyBased ? RenderMaterial.StandardChildSlots.PbrBaseColor
                                       : RenderMaterial.StandardChildSlots.Diffuse;
        var texture = rm.GetTextureOnFromUsage(slot) ? rm.GetTextureFromUsage(slot)?.Filename : null;
        var src = new MaterialSource
        {
            Name = rm.Name ?? "",
            Kind = kind,
            Diffuse = Rgb(m.DiffuseColor),
            Reflection = Rgb(m.ReflectionColor),
            TransparentColor = Rgb(m.TransparentColor),
            Emission = Rgb(m.EmissionColor),
            Reflectivity = m.Reflectivity,
            Shine = m.Shine,
            Transparency = m.Transparency,
            Ior = m.IndexOfRefraction,
            DiffuseTexturePath = string.IsNullOrEmpty(texture) ? m.GetBitmapTexture()?.FileReference?.FullPath : texture,
            MetresPerUnit = metresPerUnit > 0 && !double.IsNaN(metresPerUnit) ? metresPerUnit : 1.0,
            Textures = new ValueList<TextureSource>(Textures(rm, m.IsPhysicallyBased)),
        };
        if (m.IsPhysicallyBased && m.PhysicallyBased is { } pbr)
        {
            src = src with
            {
                IsPhysicallyBased = true,
                PbrBaseColor = Rgb(pbr.BaseColor),
                PbrMetallic = pbr.Metallic,
                PbrRoughness = pbr.Roughness,
                PbrSpecular = pbr.Specular,
                PbrOpacity = pbr.Opacity,
                PbrOpacityIor = pbr.OpacityIOR,
                PbrOpacityRoughness = pbr.OpacityRoughness,
                PbrAlpha = pbr.Alpha,
                PbrEmission = Rgb(pbr.Emission),
                PbrSpecularTint = pbr.SpecularTint,
                PbrAnisotropic = pbr.Anisotropic,
                PbrAnisotropicRotation = pbr.AnisotropicRotation,
                PbrSheen = pbr.Sheen,
                PbrSheenTint = pbr.SheenTint,
                PbrClearcoat = pbr.Clearcoat,
                PbrClearcoatRoughness = pbr.ClearcoatRoughness,
                PbrSubsurface = pbr.Subsurface,
                PbrSubsurfaceColor = Rgb(pbr.SubsurfaceScatteringColor),
                PbrSubsurfaceRadius = pbr.SubsurfaceScatteringRadius,
                PbrUseBaseColorAlpha = pbr.UseBaseColorTextureAlphaForObjectAlphaTransparencyTexture,
            };
        }
        if (Verbose && src.Textures.Count > 0)
            Log.Info($"  material '{src.Name}' textures: " + string.Join("; ", src.Textures.Select(t =>
                $"{t.Slot} amount {t.Amount} normal {t.IsNormalMap} linear {t.IsLinear} {t.Projection} repeat {t.Repeating} ch {t.MappingChannel} '{t.Path}'")), commandLine: false);
        return src;
    }

    private static readonly bool Verbose = System.Environment.GetEnvironmentVariable("RHINOSCAPE_VERBOSE") == "1";
    /// <summary>Bake size for procedural textures (and image textures Rhino can only simulate).</summary>
    private const int BakeSize = 1024;

    /// <summary>
    /// Every enabled child-slot texture the core can use. PBR materials are read from their Pbr*
    /// slots, legacy ones from Diffuse/Transparency; both share Bump. Image textures keep their
    /// file; procedurals are baked by Rhino's texture simulation.
    /// </summary>
    private static List<TextureSource> Textures(RenderMaterial rm, bool pbr)
    {
        var list = new List<TextureSource>();
        foreach (RhinoTextureSlot slot in Enum.GetValues(typeof(RhinoTextureSlot)))
        {
            bool pbrSlot = slot.ToString().StartsWith("Pbr", StringComparison.Ordinal);
            if (slot != RhinoTextureSlot.Bump && pbrSlot != pbr) continue;
            if (!Enum.TryParse(slot.ToString(), out RenderMaterial.StandardChildSlots std)) continue;
            try
            {
                var name = rm.TextureChildSlotName(std);
                if (string.IsNullOrEmpty(name) || !rm.ChildSlotOn(name)) continue;
                if (rm.FindChild(name) is not RenderTexture rt) continue;
                if (!TextureTranslator.IsSupported(slot))
                {
                    if (Verbose) Log.Info($"  material '{rm.Name}': {slot} texture is not supported, ignored", commandLine: false);
                    continue;
                }
                var path = TexturePath(rt);
                if (string.IsNullOrEmpty(path)) continue;
                list.Add(new TextureSource
                {
                    Slot = slot,
                    Path = path!,
                    Amount = rm.ChildSlotAmount(name),
                    IsNormalMap = rt.IsNormalMap(),
                    IsLinear = rt.IsLinear(),
                    Projection = (RhinoProjection)(int)rt.GetProjectionMode(),
                    Repeating = rt.GetWrapType() == TextureWrapType.Repeating,
                    MappingChannel = rt.GetMappingChannel(),
                    LocalMapping = new ValueList<double>(ToArray(rt.LocalMappingTransform)),
                });
            }
            catch (Exception ex)
            {
                Log.Error($"material '{rm.Name}': reading the {slot} texture failed", ex);
            }
        }
        return list;
    }

    private static string? TexturePath(RenderTexture rt)
    {
        using var sim = rt.SimulatedTexture(RenderTexture.TextureGeneration.Allow, BakeSize, null);
        if (sim == null) return null;
        var path = sim.Filename;
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) path = sim.OriginalFilename;
        return string.IsNullOrEmpty(path) ? null : path;
    }

    private static MaterialKind KindOf(Guid typeId)
    {
        if (typeId == ContentUuids.PhysicallyBasedMaterialType) return MaterialKind.PhysicallyBased;
        if (typeId == ContentUuids.PlasterMaterialType) return MaterialKind.Plaster;
        if (typeId == ContentUuids.PlasticMaterialType) return MaterialKind.Plastic;
        if (typeId == ContentUuids.PaintMaterialType) return MaterialKind.Paint;
        if (typeId == ContentUuids.MetalMaterialType) return MaterialKind.Metal;
        if (typeId == ContentUuids.GlassMaterialType) return MaterialKind.Glass;
        if (typeId == ContentUuids.GemMaterialType) return MaterialKind.Gem;
        if (typeId == ContentUuids.EmissionMaterialType) return MaterialKind.Emission;
        if (typeId == ContentUuids.PictureMaterialType) return MaterialKind.Picture;
        return MaterialKind.Custom;
    }

    private static Core.Rgb Rgb(System.Drawing.Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f);
    private static Core.Rgb Rgb(Color4f c) => new(c.R, c.G, c.B);
}
