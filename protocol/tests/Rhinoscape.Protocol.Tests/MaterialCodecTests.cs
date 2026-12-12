using Rhinoscape.Protocol;

namespace Rhinoscape.Protocol.Tests;

/// <summary>MaterialUpsert's optional trailing extension (F6): compatibility in both directions.</summary>
public class MaterialCodecTests
{
    public static MaterialUpsert Rich() => new()
    {
        MaterialId = 9, Name = "Lacquered walnut", BaseColor = new Color3(0.3f, 0.15f, 0.08f), Roughness = 0.4f,
        SpecularTint = 0.2f, Anisotropic = 0.3f, AnisotropicRotation = 0.25f, Sheen = 0.1f, SheenTint = 0.5f,
        Clearcoat = 1, ClearcoatRoughness = 0.05f, Subsurface = 0.2f, SubsurfaceColor = new Color3(0.9f, 0.5f, 0.3f),
        SubsurfaceRadius = 0.004f, DisplacementScale = 0.01f, DisplacementMidlevel = 0.5f, DisplacementMethod = DisplacementMethod.True,
        Textures =
        {
            new MaterialTexture { Slot = TextureSlot.BaseColor, Path = @"C:\tex\walnut ünï.jpg", Amount = 0.8f,
                Transform = new float[] { 2, 0, 0, 0.5f, 0, 2, 0, 0, 0, 0, 1, 0 } },
            new MaterialTexture { Slot = TextureSlot.Bump, Path = @"C:\tex\walnut_n.png", Amount = 0.6f,
                Flags = TextureFlags.NormalMap | TextureFlags.NormalDirectX, Transform = MaterialTexture.Identity() },
            new MaterialTexture { Slot = TextureSlot.Alpha, Path = @"C:\tex\walnut ünï.jpg", Flags = TextureFlags.AlphaChannel | TextureFlags.Clamp,
                Projection = TextureProjection.WorldBox, BoxBlend = 0.2f, Transform = MaterialTexture.Identity() },
        },
    };

    public static IEnumerable<object[]> Samples()
    {
        yield return new object[] { Rich() };
        yield return new object[] { new MaterialUpsert { MaterialId = 10, Name = "coat only", Clearcoat = 0.5f } };
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Extended_materials_round_trip(MaterialUpsert original)
    {
        var frame = MessageCodec.EncodeFrame(original);
        var decoded = Assert.IsType<MaterialUpsert>(MessageCodec.DecodeFrame(frame));
        Assert.Equivalent(original, decoded, strict: true);
        Assert.Equal(frame, MessageCodec.EncodeFrame(decoded));
    }

    /// <summary>The M0 payload: every field up to BaseColorTexture, nothing after it.</summary>
    private static byte[] LegacyPayload(MaterialUpsert m)
    {
        var w = new PayloadWriter();
        w.U32(m.MaterialId); w.Str(m.Name); w.Color(m.BaseColor); w.F32(m.Metallic); w.F32(m.Roughness); w.F32(m.Specular); w.F32(m.Transmission);
        w.F32(m.Ior); w.F32(m.Alpha); w.Color(m.EmissionColor); w.F32(m.EmissionStrength); w.Bool(m.ThinWalled); w.NStr(m.BaseColorTexture);
        return w.Buffer.AsSpan(0, w.Length).ToArray();
    }

    [Fact]
    public void Materials_without_extension_fields_keep_the_M0_bytes()
    {
        var plain = new MaterialUpsert { MaterialId = 3, Name = "Oak", BaseColor = new Color3(0.4f, 0.25f, 0.1f), Roughness = 0.6f, BaseColorTexture = @"C:\tex\oak.png" };
        Assert.False(plain.HasExtension);
        Assert.Equal(LegacyPayload(plain), MessageCodec.EncodePayload(plain));
        Assert.True(Rich().HasExtension);
        Assert.True(MessageCodec.EncodePayload(Rich()).Length > LegacyPayload(Rich()).Length);
    }

    [Fact]
    public void An_M0_payload_decodes_with_extension_defaults()
    {
        var legacy = LegacyPayload(new MaterialUpsert { MaterialId = 5, Name = "Glass", Transmission = 1, ThinWalled = true });
        var m = Assert.IsType<MaterialUpsert>(MessageCodec.DecodePayload(MessageType.MaterialUpsert, legacy, 0, legacy.Length));
        Assert.Equal(5u, m.MaterialId);
        Assert.Equal(1f, m.Transmission);
        Assert.Equal(0f, m.Clearcoat);
        Assert.Equal(DisplacementMethod.Bump, m.DisplacementMethod);
        Assert.Empty(m.Textures);
        Assert.False(m.HasExtension);
    }

    /// <summary>A newer writer appends fields to the block and to each texture record; this reader skips them.</summary>
    [Fact]
    public void Unknown_trailing_fields_inside_the_block_and_records_are_skipped()
    {
        var m = Rich();
        var payload = MessageCodec.EncodePayload(m);
        int legacy = LegacyPayload(m).Length;
        // Rebuild the block with 4 extra bytes at the end of each texture record and 8 at the end of the block.
        var w = new PayloadWriter();
        foreach (var b in payload.AsSpan(0, legacy).ToArray()) w.U8(b);
        int blockAt = w.Length;
        w.U32(0);
        w.F32(m.SpecularTint); w.F32(m.Anisotropic); w.F32(m.AnisotropicRotation); w.F32(m.Sheen); w.F32(m.SheenTint);
        w.F32(m.Clearcoat); w.F32(m.ClearcoatRoughness); w.F32(m.Subsurface); w.Color(m.SubsurfaceColor); w.F32(m.SubsurfaceRadius);
        w.F32(m.DisplacementScale); w.F32(m.DisplacementMidlevel); w.U32((uint)m.DisplacementMethod);
        w.U32((uint)m.Textures.Count);
        foreach (var t in m.Textures)
        {
            int recAt = w.Length;
            w.U32(0);
            w.U32((uint)t.Slot); w.Str(t.Path); w.F32(t.Amount); w.U32((uint)t.Flags); w.U32((uint)t.Projection);
            foreach (var v in t.Transform!) w.F32(v);
            w.F32(t.BoxBlend);
            w.U32(0xFEEDBEEF); // future texture field
            LittleEndian.WriteU32(w.Buffer, recAt, (uint)(w.Length - recAt - 4));
        }
        w.U64(0x0123456789ABCDEF); // future material field
        LittleEndian.WriteU32(w.Buffer, blockAt, (uint)(w.Length - blockAt - 4));
        var extended = w.Buffer.AsSpan(0, w.Length).ToArray();

        var decoded = Assert.IsType<MaterialUpsert>(MessageCodec.DecodePayload(MessageType.MaterialUpsert, extended, 0, extended.Length));
        Assert.Equivalent(m, decoded, strict: true);
    }

    [Fact]
    public void Malformed_extensions_throw_decode_exceptions()
    {
        var payload = MessageCodec.EncodePayload(Rich());
        int legacy = LegacyPayload(Rich()).Length;

        // Block length larger than the payload.
        var bad = (byte[])payload.Clone();
        LittleEndian.WriteU32(bad, legacy, (uint)(bad.Length));
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.MaterialUpsert, bad, 0, bad.Length));

        // Truncated block.
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.MaterialUpsert, payload, 0, payload.Length - 3));

        // Too many textures.
        var many = new MaterialUpsert { MaterialId = 1 };
        for (int i = 0; i < MaterialUpsert.MaxTextures + 1; i++) many.Textures.Add(new MaterialTexture { Path = "a.png" });
        Assert.Throws<InvalidOperationException>(() => MessageCodec.EncodePayload(many));
        var countAt = legacy + 4 + 13 * 4 + 8; // block length, 13 scalars (one is a 3-float colour = 12 bytes)
        bad = (byte[])payload.Clone();
        LittleEndian.WriteU32(bad, countAt, 1000);
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.MaterialUpsert, bad, 0, bad.Length));

        // Bytes after the block are still trailing garbage.
        var trailing = payload.Concat(new byte[] { 0 }).ToArray();
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.MaterialUpsert, trailing, 0, trailing.Length));

        // Bad transform length is a writer error.
        var badTransform = new MaterialUpsert { Textures = { new MaterialTexture { Path = "a.png", Transform = new float[3] } } };
        Assert.Throws<InvalidOperationException>(() => MessageCodec.EncodePayload(badTransform));
    }

    [Fact]
    public void Null_transform_is_sent_as_identity_and_clone_is_deep()
    {
        var m = new MaterialUpsert { Textures = { new MaterialTexture { Slot = TextureSlot.Roughness, Path = "r.png" } } };
        var decoded = (MaterialUpsert)MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(m));
        Assert.Equal(MaterialTexture.Identity(), decoded.Textures[0].Transform);

        var rich = Rich();
        var copy = rich.Clone();
        copy.Textures[0].Transform![0] = 99;
        copy.Textures.Add(new MaterialTexture { Path = "x" });
        Assert.Equal(2f, rich.Textures[0].Transform![0]);
        Assert.Equal(3, rich.Textures.Count);
        Assert.Same(rich.Textures[1], rich.TextureFor(TextureSlot.Bump));
        Assert.Null(rich.TextureFor(TextureSlot.Sheen));
    }

    [Fact]
    public void Enum_values_match_core_h()
    {
        // rs_texture_slot, RS_TEXF_*, rs_texture_projection, rs_displacement_method.
        Assert.Equal(0u, (uint)TextureSlot.BaseColor);
        Assert.Equal(6u, (uint)TextureSlot.Alpha);
        Assert.Equal(8u, (uint)TextureSlot.Bump);
        Assert.Equal(9u, (uint)TextureSlot.Normal);
        Assert.Equal(13u, (uint)TextureSlot.ClearcoatBump);
        Assert.Equal(19u, (uint)TextureSlot.AnisotropicRotation);
        Assert.Equal(20, Enum.GetValues(typeof(TextureSlot)).Length);
        Assert.Equal(64u, (uint)TextureFlags.Closest);
        Assert.Equal(16u, (uint)TextureFlags.NormalMap);
        Assert.Equal(2u, (uint)TextureProjection.WorldBox);
        Assert.Equal(1u, (uint)DisplacementMethod.True);
    }
}
