using Rhinoscape.App.Interop;
using Rhinoscape.App.Scene;
using Rhinoscape.App.Sync;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Tests;

/// <summary>F6: MaterialUpsert (with its extension) → MaterialData → rs_material_desc / rs_texture_desc.</summary>
public class MaterialMappingTests
{
    private static P.MaterialUpsert Rich() => new()
    {
        MaterialId = 4, Name = "Car paint", BaseColor = new P.Color3(0.5f, 0.05f, 0.05f), Metallic = 0.2f, Roughness = 0.35f,
        SpecularTint = 0.1f, Anisotropic = 0.2f, AnisotropicRotation = 0.3f, Sheen = 0.4f, SheenTint = 0.5f, Clearcoat = 1,
        ClearcoatRoughness = 0.02f, Subsurface = 0.25f, SubsurfaceColor = new P.Color3(0.9f, 0.4f, 0.3f), SubsurfaceRadius = 0.003f,
        DisplacementScale = 0.01f, DisplacementMidlevel = 0.5f, DisplacementMethod = P.DisplacementMethod.True,
        Textures =
        {
            new P.MaterialTexture { Slot = P.TextureSlot.BaseColor, Path = @"C:\tex\flakes.png", Amount = 0.6f,
                Transform = new float[] { 3, 0, 0, 0.25f, 0, 3, 0, 0, 0, 0, 1, 0 } },
            new P.MaterialTexture { Slot = P.TextureSlot.ClearcoatBump, Path = @"C:\tex\orange_peel.png", Amount = 0.2f,
                Flags = P.TextureFlags.NormalMap, Projection = P.TextureProjection.WorldBox, BoxBlend = 0.3f },
            new P.MaterialTexture { Slot = P.TextureSlot.Roughness, Path = "", Amount = 1 }, // no file: dropped natively
        },
    };

    [Fact]
    public void Protocol_extension_maps_to_material_data()
    {
        var d = ProtocolSceneSink.Map(Rich());
        Assert.Equal(0.1f, d.SpecularTint);
        Assert.Equal(0.2f, d.Anisotropic);
        Assert.Equal(0.3f, d.AnisotropicRotation);
        Assert.Equal(0.4f, d.Sheen);
        Assert.Equal(0.5f, d.SheenTint);
        Assert.Equal(1f, d.Clearcoat);
        Assert.Equal(0.02f, d.ClearcoatRoughness);
        Assert.Equal(0.25f, d.Subsurface);
        Assert.Equal(new Rgb(0.9f, 0.4f, 0.3f), d.SubsurfaceColor);
        Assert.Equal(0.003f, d.SubsurfaceRadius);
        Assert.Equal(0.01f, d.DisplacementScale);
        Assert.Equal(0.5f, d.DisplacementMidlevel);
        Assert.Equal(1u, d.DisplacementMethod);
        Assert.NotNull(d.Textures);
        Assert.Equal(3, d.Textures!.Count);
        var coat = d.Textures[1];
        Assert.Equal((uint)P.TextureSlot.ClearcoatBump, coat.Slot);
        Assert.Equal((uint)P.TextureFlags.NormalMap, coat.Flags);
        Assert.Equal((uint)P.TextureProjection.WorldBox, coat.Projection);
        Assert.Equal(0.3f, coat.BoxBlend);
        Assert.Null(coat.Transform);
        Assert.Equal(3f, d.Textures[0].Transform![0]);

        // Plain materials carry no textures.
        Assert.Null(ProtocolSceneSink.Map(new P.MaterialUpsert { MaterialId = 1 }).Textures);
    }

    [Fact]
    public void Material_data_maps_to_native_structs()
    {
        var d = ProtocolSceneSink.Map(Rich());
        var n = CoreSceneSink.ToNative(d);
        Assert.Equal(144u, n.struct_size);
        Assert.Equal(0.1f, n.specular_tint);
        Assert.Equal(0.4f, n.sheen);
        Assert.Equal(1f, n.clearcoat);
        Assert.Equal(0.02f, n.clearcoat_roughness);
        Assert.Equal(0.25f, n.subsurface);
        unsafe { Assert.Equal(0.4f, n.subsurface_color[1]); }
        Assert.Equal(0.003f, n.subsurface_radius);
        Assert.Equal(1u, n.displacement_method);
        Assert.Equal(0u, n.texture_count); // textures are marshalled by CoreSession.SetMaterial

        var (tex, paths) = CoreSceneSink.ToNativeTextures(d);
        Assert.NotNull(tex);
        Assert.Equal(2, tex!.Length); // empty path dropped
        Assert.Equal(new[] { @"C:\tex\flakes.png", @"C:\tex\orange_peel.png" }, paths);
        Assert.Equal(80u, tex[0].struct_size);
        Assert.Equal((uint)P.TextureSlot.BaseColor, tex[0].slot);
        Assert.Equal(0.6f, tex[0].amount);
        unsafe
        {
            Assert.Equal(3f, tex[0].transform[0]);
            Assert.Equal(0.25f, tex[0].transform[3]);
            Assert.Equal(0f, tex[1].transform[0]); // no transform: all zero = identity in the core
        }
        Assert.Equal((uint)P.TextureFlags.NormalMap, tex[1].flags);
        Assert.Equal(0.3f, tex[1].box_blend);

        Assert.Equal((null, null), CoreSceneSink.ToNativeTextures(new MaterialData(Rgb.Gray(0.5f))));
    }

    [Fact]
    public void Textured_materials_pass_through_the_native_api()
    {
        if (!CoreLibrary.TryLoad()) Assert.Skip("rhinoscape_core.dll not found: " + CoreLibrary.LastLoadError);
        using var session = CoreSession.Create(new SessionOptions(RsBackendKind.Reference, RsDeviceKind.Cpu));
        var sink = new CoreSceneSink(session);
        sink.UpsertMaterial(1, ProtocolSceneSink.Map(Rich()));
        sink.UpsertMaterial(2, new MaterialData(Rgb.Gray(0.5f), BaseColorTexture: @"C:\tex\missing.png"));
        sink.Commit(1);
        Assert.Throws<ArgumentException>(() => session.SetMaterial(3, rs_material_desc.Create(), null,
            new[] { rs_texture_desc.Create() }, Array.Empty<string?>()));
    }
}
