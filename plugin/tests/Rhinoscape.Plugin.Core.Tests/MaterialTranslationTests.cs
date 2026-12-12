using Rhinoscape.Plugin.Core;
using Rhinoscape.Protocol;
using Xunit;

namespace Rhinoscape.Plugin.Core.Tests;

/// <summary>F6: PBR extras and child-slot textures, Rhino sources to records to protocol.</summary>
public class MaterialTranslationTests
{
    private static TextureSource Tex(RhinoTextureSlot slot, string path, double amount = 100) =>
        new() { Slot = slot, Path = path, Amount = amount };

    private static MaterialSource Pbr(params TextureSource[] textures) => new()
    {
        Kind = MaterialKind.PhysicallyBased,
        IsPhysicallyBased = true,
        Name = "pbr",
        Textures = new ValueList<TextureSource>(textures),
    };

    [Fact]
    public void Pbr_extras_are_copied_and_clamped()
    {
        var m = MaterialTranslator.Translate(3, Pbr() with
        {
            PbrSpecularTint = 0.25, PbrAnisotropic = 2, PbrAnisotropicRotation = 1.25, PbrSheen = 0.5, PbrSheenTint = -1,
            PbrClearcoat = 1, PbrClearcoatRoughness = 0.1, PbrSubsurface = 0.3, PbrSubsurfaceColor = new Rgb(1, 0.5f, 0),
            PbrSubsurfaceRadius = 20, MetresPerUnit = 0.001,
        });
        Assert.Equal(0.25f, m.SpecularTint);
        Assert.Equal(1f, m.Anisotropic);
        Assert.Equal(0.25f, m.AnisotropicRotation, 5);
        Assert.Equal(0.5f, m.Sheen);
        Assert.Equal(0f, m.SheenTint);
        Assert.Equal(1f, m.Clearcoat);
        Assert.Equal(0.1f, m.ClearcoatRoughness);
        Assert.Equal(0.3f, m.Subsurface);
        Assert.Equal(1f, m.SubsurfaceColor.R, 5);
        Assert.Equal(ColorSpace.SrgbToLinear(new Rgb(1, 0.5f, 0)).G, m.SubsurfaceColor.G, 5);
        Assert.Equal(0.02f, m.SubsurfaceRadius, 5); // 20 mm
        Assert.Empty(m.Textures);
    }

    [Fact]
    public void Plain_pbr_material_needs_no_protocol_extension()
    {
        var m = MaterialTranslator.Translate(2, Pbr() with { PbrSubsurfaceColor = new Rgb(1, 1, 1), PbrSubsurfaceRadius = 1 });
        Assert.False(ProtocolMapping.ToMessage(m).HasExtension);
    }

    [Fact]
    public void Pbr_slots_map_to_core_slots_with_normalised_amounts()
    {
        var m = MaterialTranslator.Translate(1, Pbr(
            Tex(RhinoTextureSlot.PbrBaseColor, @"C:\t\wood_albedo.png", 50),
            Tex(RhinoTextureSlot.PbrRoughness, @"C:\t\wood_rough.png"),
            Tex(RhinoTextureSlot.PbrMetallic, @"C:\t\m.png"),
            Tex(RhinoTextureSlot.PbrOpacity, @"C:\t\o.png"),
            Tex(RhinoTextureSlot.PbrAlpha, @"C:\t\a.png"),
            Tex(RhinoTextureSlot.PbrClearcoatBump, @"C:\t\cc_normal.png"),
            Tex(RhinoTextureSlot.PbrSubSurfaceScattering, @"C:\t\sss.png"),
            Tex(RhinoTextureSlot.PbrAmbientOcclusion, @"C:\t\ao.png"),       // unsupported
            Tex(RhinoTextureSlot.Diffuse, @"C:\t\legacy.png")));              // legacy slot on PBR: ignored
        var slots = m.Textures.Select(t => t.Slot).ToArray();
        Assert.Equal(new[]
        {
            TextureSlot.BaseColor, TextureSlot.Roughness, TextureSlot.Metallic, TextureSlot.Transmission,
            TextureSlot.Alpha, TextureSlot.ClearcoatBump, TextureSlot.SubsurfaceColor,
        }, slots);
        Assert.Equal(0.5f, m.Textures[0].Amount);
        Assert.Equal(@"C:\t\wood_albedo.png", m.BaseColorTexture);
        Assert.Equal(TextureFlags.Invert, m.Textures[3].Flags);
        Assert.Equal(TextureFlags.NormalMap, m.Textures[5].Flags);
    }

    [Fact]
    public void Legacy_materials_use_diffuse_transparency_and_bump()
    {
        var m = MaterialTranslator.Translate(1, new MaterialSource
        {
            Kind = MaterialKind.Custom,
            Textures = new ValueList<TextureSource>(new[]
            {
                Tex(RhinoTextureSlot.Diffuse, "d.jpg"),
                Tex(RhinoTextureSlot.Transparency, "t.png"),
                Tex(RhinoTextureSlot.Bump, "b.png", 30),
                Tex(RhinoTextureSlot.PbrRoughness, "r.png"), // PBR slot on a legacy material: ignored
            }),
        });
        Assert.Equal(new[] { TextureSlot.BaseColor, TextureSlot.Alpha, TextureSlot.Bump }, m.Textures.Select(t => t.Slot));
        Assert.Equal(0.3f, m.Textures[2].Amount, 5);
        Assert.Equal("d.jpg", m.BaseColorTexture);
    }

    [Fact]
    public void Diffuse_path_alone_still_reaches_the_m0_field()
    {
        var m = MaterialTranslator.Translate(1, new MaterialSource { Kind = MaterialKind.Plastic, DiffuseTexturePath = "x.png" });
        Assert.Equal("x.png", m.BaseColorTexture);
        Assert.Empty(m.Textures);
        Assert.False(ProtocolMapping.ToMessage(m).HasExtension);
    }

    [Theory]
    [InlineData("brick_normal.png", true, false)]
    [InlineData("brick_Normal_DX.png", true, true)]
    [InlineData("brick_nor_gl.jpg", true, false)]
    [InlineData("brick_nor_dx.jpg", true, true)]
    [InlineData("brick_nrm.png", true, false)]
    [InlineData("brick_bump.png", false, false)]
    [InlineData("brick_height.png", false, false)]
    public void Bump_slot_detects_normal_maps(string file, bool normal, bool directX)
    {
        var r = TextureTranslator.Translate(Tex(RhinoTextureSlot.Bump, file))!;
        Assert.Equal(normal ? TextureSlot.Normal : TextureSlot.Bump, r.Slot);
        Assert.Equal(normal, r.Flags.HasFlag(TextureFlags.NormalMap));
        Assert.Equal(directX, r.Flags.HasFlag(TextureFlags.NormalDirectX));
    }

    [Fact]
    public void Rhino_normal_map_flag_wins_over_the_name()
    {
        var r = TextureTranslator.Translate(Tex(RhinoTextureSlot.Bump, "detail.png") with { IsNormalMap = true })!;
        Assert.Equal(TextureSlot.Normal, r.Slot);
    }

    [Fact]
    public void Amounts_are_percentages_and_zero_drops_the_texture()
    {
        Assert.Equal(1f, TextureTranslator.NormaliseAmount(100, false));
        Assert.Equal(1f, TextureTranslator.NormaliseAmount(250, false));
        Assert.Equal(2.5f, TextureTranslator.NormaliseAmount(250, true));
        Assert.Equal(TextureTranslator.MaxStrength, TextureTranslator.NormaliseAmount(1e6, true));
        Assert.Equal(0f, TextureTranslator.NormaliseAmount(double.NaN, false));
        Assert.Null(TextureTranslator.Translate(Tex(RhinoTextureSlot.PbrBaseColor, "a.png", 0)));
        Assert.Null(TextureTranslator.Translate(Tex(RhinoTextureSlot.PbrBaseColor, " ", 100)));
    }

    [Fact]
    public void Flags_follow_linear_and_wrap()
    {
        var r = TextureTranslator.Translate(Tex(RhinoTextureSlot.PbrEmission, "e.exr") with { IsLinear = true, Repeating = false })!;
        Assert.Equal(TextureFlags.Linear | TextureFlags.Clamp, r.Flags);
    }

    [Fact]
    public void Uv_mapping_keeps_rhino_local_transform()
    {
        // Repeat 2x horizontally, offset 0.5 vertically.
        var lm = new double[] { 2, 0, 0, 0, 0, 1, 0, 0.5, 0, 0, 1, 0, 0, 0, 0, 1 };
        var r = TextureTranslator.Translate(Tex(RhinoTextureSlot.PbrBaseColor, "a.png") with { LocalMapping = new ValueList<double>(lm) })!;
        Assert.Equal(TextureProjection.Uv, r.Projection);
        Assert.Equal(new float[] { 2, 0, 0, 0, 0, 1, 0, 0.5f, 0, 0, 1, 0 }, r.Transform!.ToArray());
    }

    [Fact]
    public void World_mapping_preserves_repeats_per_metre()
    {
        var lm = new double[] { 0.01, 0, 0, 0, 0, 0.01, 0, 0, 0, 0, 0.01, 0, 0, 0, 0, 1 }; // 100 metres per tile
        var r = TextureTranslator.Translate(Tex(RhinoTextureSlot.PbrBaseColor, "a.png") with
        {
            Projection = RhinoProjection.WcsBox,
            LocalMapping = new ValueList<double>(lm),
        })!;
        Assert.Equal(TextureProjection.WorldBox, r.Projection);
        Assert.Equal(TextureTranslator.WcsBoxBlend, r.BoxBlend);
        var t = r.Transform!;
        Assert.Equal(0.01f, t[0], 4);
        Assert.Equal(0.01f, t[5], 4);
        Assert.Equal(0.01f, t[10], 4);

        var planar = TextureTranslator.Translate(Tex(RhinoTextureSlot.PbrBaseColor, "a.png") with { Projection = RhinoProjection.Wcs })!;
        Assert.Equal(TextureProjection.WorldPlanar, planar.Projection);
        Assert.Null(planar.Transform); // identity at 1 m/unit
        Assert.Equal(TextureProjection.Uv, TextureTranslator.Translate(Tex(RhinoTextureSlot.PbrBaseColor, "a.png") with { Projection = RhinoProjection.Screen })!.Projection);
    }

    [Fact]
    public void Mapping_transform_ignores_bad_matrices()
    {
        Assert.Null(TextureTranslator.MappingTransform(null));
        Assert.Null(TextureTranslator.MappingTransform(new double[] { 1, 2, 3 }));
        Assert.Null(TextureTranslator.MappingTransform(Enumerable.Repeat(double.NaN, 16).ToArray()));
    }

    [Fact]
    public void Displacement_strength_goes_to_the_scale()
    {
        var m = MaterialTranslator.Translate(1, Pbr(Tex(RhinoTextureSlot.PbrDisplacement, "h.png", 50)));
        var d = Assert.Single(m.Textures);
        Assert.Equal(TextureSlot.Displacement, d.Slot);
        Assert.Equal(1f, d.Amount);
        Assert.Equal(0.005f, m.DisplacementScale, 6);
        Assert.Equal(0f, m.DisplacementMidlevel);
        Assert.Equal(DisplacementMethod.Bump, m.DisplacementMethod);
    }

    [Fact]
    public void Base_colour_alpha_becomes_an_alpha_cutout()
    {
        var m = MaterialTranslator.Translate(1, Pbr(Tex(RhinoTextureSlot.PbrBaseColor, "leaf.png") with { Repeating = false }) with { PbrUseBaseColorAlpha = true });
        var a = m.Textures.Single(t => t.Slot == TextureSlot.Alpha);
        Assert.Equal("leaf.png", a.Path);
        Assert.Equal(TextureFlags.AlphaChannel | TextureFlags.Clamp, a.Flags);

        // An explicit alpha texture wins.
        var m2 = MaterialTranslator.Translate(1, Pbr(Tex(RhinoTextureSlot.PbrBaseColor, "leaf.png"), Tex(RhinoTextureSlot.PbrAlpha, "mask.png")) with { PbrUseBaseColorAlpha = true });
        Assert.Equal("mask.png", m2.Textures.Single(t => t.Slot == TextureSlot.Alpha).Path);
    }

    [Fact]
    public void Emission_texture_turns_emission_on()
    {
        var m = MaterialTranslator.Translate(1, Pbr(Tex(RhinoTextureSlot.PbrEmission, "screen.png")));
        Assert.Equal(1f, m.EmissionStrength);
    }

    [Fact]
    public void Equal_sources_and_records_compare_equal()
    {
        MaterialSource Make() => Pbr(Tex(RhinoTextureSlot.PbrBaseColor, "a.png") with
        {
            LocalMapping = new ValueList<double>(new double[] { 2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 }),
        });
        Assert.Equal(Make(), Make());
        Assert.Equal(MaterialTranslator.Translate(1, Make()), MaterialTranslator.Translate(1, Make()));
        Assert.NotEqual(Make(), Pbr(Tex(RhinoTextureSlot.PbrBaseColor, "b.png")));
    }

    [Fact]
    public void Unchanged_textured_material_is_not_resent()
    {
        var store = new SceneStore(1.0);
        store.SetLayers(new[] { new LayerSource { Id = Layer, FullPath = "Default" } });
        store.SetMesh(Mesh, 0, MeshBuilder.FromRhinoFaces(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, null, null, new[] { 0, 1, 2, 2 })!);
        store.SetMaterial(5, Pbr(Tex(RhinoTextureSlot.PbrBaseColor, "a.png")));
        store.UpsertInstance(1, new InstanceSource { ObjectId = Mesh, Transform = Identity, MaterialKey = 5, LayerId = Layer });
        var sink = new ModelSink();
        Assert.True(store.Commit(sink));
        Assert.Equal("a.png", Assert.Single(sink.Materials).Value.Textures[0].Path);

        store.SetMaterial(5, Pbr(Tex(RhinoTextureSlot.PbrBaseColor, "a.png")));
        Assert.False(store.Commit(sink)); // equal by value: nothing to send

        store.SetMaterial(5, Pbr(Tex(RhinoTextureSlot.PbrBaseColor, "b.png")));
        sink.Calls.Clear();
        Assert.True(store.Commit(sink));
        Assert.Contains("material", sink.Calls);
        Assert.Equal("b.png", sink.Materials.Single().Value.Textures[0].Path);
    }

    private static readonly Guid Layer = new("6a1f0e5e-0000-4000-8000-000000000001");
    private static readonly Guid Mesh = new("6a1f0e5e-0000-4000-8000-000000000002");
    private static readonly double[] Identity = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

    [Fact]
    public void Protocol_mapping_carries_every_field()
    {
        var m = MaterialTranslator.Translate(4, Pbr(
            Tex(RhinoTextureSlot.PbrBaseColor, "a.png") with { Projection = RhinoProjection.Wcs, IsLinear = true,
                LocalMapping = new ValueList<double>(new double[] { 2, 0, 0, 1, 0, 2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 1 }) },
            Tex(RhinoTextureSlot.PbrDisplacement, "h.png")) with
        {
            PbrClearcoat = 0.5, PbrSheen = 0.25, PbrSubsurface = 0.1, PbrSubsurfaceRadius = 0.05, PbrAnisotropicRotation = 0.5,
        });
        var msg = ProtocolMapping.ToMessage(m);
        Assert.True(msg.HasExtension);
        Assert.Equal(0.5f, msg.Clearcoat);
        Assert.Equal(0.25f, msg.Sheen);
        Assert.Equal(0.1f, msg.Subsurface);
        Assert.Equal(0.05f, msg.SubsurfaceRadius, 6);
        Assert.Equal(0.5f, msg.AnisotropicRotation);
        Assert.Equal(0.01f, msg.DisplacementScale, 6);
        Assert.Equal(2, msg.Textures.Count);
        var t = msg.Textures[0];
        Assert.Equal(TextureSlot.BaseColor, t.Slot);
        Assert.Equal(TextureProjection.WorldPlanar, t.Projection);
        Assert.Equal(TextureFlags.Linear, t.Flags);
        Assert.Equal(new float[] { 2, 0, 0, 1, 0, 2, 0, 0, 0, 0, 2, 0 }, t.Transform);

        // Round trip through the wire codec.
        var back = (MaterialUpsert)MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(msg));
        Assert.Equal(msg.Textures[1].Slot, back.Textures[1].Slot);
        Assert.Equal(msg.Clearcoat, back.Clearcoat);
    }
}
