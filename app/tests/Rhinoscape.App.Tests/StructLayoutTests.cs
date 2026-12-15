using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Rhinoscape.App.Interop;

namespace Rhinoscape.App.Tests;

/// <summary>
/// Sizes and offsets of the C structs in core/include/rhinoscape/core.h under
/// the Windows x64 ABI (MSVC natural alignment: pointers/u64/double 8-aligned,
/// enums 4 bytes, fixed arrays inline). Computed by hand from the header; if the
/// header changes, update the expectations here and the mirror in NativeTypes.cs.
/// </summary>
public class StructLayoutTests
{
    public static TheoryData<Type, int> Sizes => new()
    {
        { typeof(rs_device_info), 272 },     // 4+4 + 128 + 128 + u64@264
        { typeof(rs_session_desc), 32 },     // 4+4+4 +pad4 + ptr@16 + 4@24 + 4@28
        { typeof(rs_session_info), 144 },    // 4+4+4 + 128@12 + 4@140
        { typeof(rs_mesh_desc), 56 },        // 4+pad + 3 ptr@8 + u32@32 +pad + ptr@40 + u32@48 +pad
        { typeof(rs_instance_desc), 168 },   // 4+pad + u64@8 + 16 doubles@16 + 5 x 4@144 + pad
        { typeof(rs_material_desc), 144 },   // 0.4: ...ptr@64 (72); 0.5: 8f@72 + 3f@104 + 3f@116 + 2u@128 + ptr@136
        { typeof(rs_texture_desc), 80 },     // 4+4 + ptr@8 + f@16 + u@20 + u@24 + 12f@28 + f@76
        { typeof(rs_layer_desc), 24 },
        { typeof(rs_camera_desc), 128 },     // 4+4 + 3 x 3d@8 + 2d@80 + 2d@96 + 2d@112
        { typeof(rs_environment_desc), 96 },
        { typeof(rs_light_desc), 128 },
        { typeof(rs_look_desc), 96 },       // 0.6 line_weight@60; 0.7 outline@64, backdrop@68, 2 x 3f@72/84
        { typeof(rs_render_settings), 72 }, // 0.4: 8 x 4; 0.7 surface@32, 3f@36, f@48, u@52, u@56, f@60, f@64, f@68
        { typeof(rs_render_status), 520 },
        { typeof(rs_frame_info), 40 },       // 6 x 4 + u64@24 + double@32
    };

    [Theory]
    [MemberData(nameof(Sizes))]
    public void Size_matches_C_header(Type type, int expected)
    {
        Assert.Equal(expected, Marshal.SizeOf(type));
        // Blittable: managed and native sizes agree, so no marshalling copies.
        var unsafeSize = (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!.MakeGenericMethod(type).Invoke(null, null)!;
        Assert.Equal(expected, unsafeSize);
    }

    public static TheoryData<Type, string, int> Offsets => new()
    {
        { typeof(rs_device_info), "name", 8 },
        { typeof(rs_device_info), "id", 136 },
        { typeof(rs_device_info), "memory_bytes", 264 },
        { typeof(rs_session_desc), "device_id", 16 },
        { typeof(rs_session_desc), "denoiser", 24 },
        { typeof(rs_session_desc), "threads", 28 },
        { typeof(rs_session_info), "device_name", 12 },
        { typeof(rs_session_info), "denoiser", 140 },
        { typeof(rs_mesh_desc), "positions", 8 },
        { typeof(rs_mesh_desc), "uvs", 24 },
        { typeof(rs_mesh_desc), "vertex_count", 32 },
        { typeof(rs_mesh_desc), "indices", 40 },
        { typeof(rs_mesh_desc), "triangle_count", 48 },
        { typeof(rs_instance_desc), "mesh_id", 8 },
        { typeof(rs_instance_desc), "transform", 16 },
        { typeof(rs_instance_desc), "material_id", 144 },
        { typeof(rs_instance_desc), "cast_shadows", 160 },
        { typeof(rs_material_desc), "base_color", 4 },
        { typeof(rs_material_desc), "metallic", 16 },
        { typeof(rs_material_desc), "emission_color", 40 },
        { typeof(rs_material_desc), "emission_strength", 52 },
        { typeof(rs_material_desc), "thin_walled", 56 },
        { typeof(rs_material_desc), "base_color_texture", 64 },
        { typeof(rs_material_desc), "specular_tint", 72 },
        { typeof(rs_material_desc), "subsurface", 100 },
        { typeof(rs_material_desc), "subsurface_color", 104 },
        { typeof(rs_material_desc), "subsurface_radius", 116 },
        { typeof(rs_material_desc), "displacement_method", 128 },
        { typeof(rs_material_desc), "texture_count", 132 },
        { typeof(rs_material_desc), "textures", 136 },
        { typeof(rs_texture_desc), "slot", 4 },
        { typeof(rs_texture_desc), "path", 8 },
        { typeof(rs_texture_desc), "amount", 16 },
        { typeof(rs_texture_desc), "projection", 24 },
        { typeof(rs_texture_desc), "transform", 28 },
        { typeof(rs_texture_desc), "box_blend", 76 },
        { typeof(rs_layer_desc), "visible", 16 },
        { typeof(rs_camera_desc), "eye", 8 },
        { typeof(rs_camera_desc), "target", 32 },
        { typeof(rs_camera_desc), "up", 56 },
        { typeof(rs_camera_desc), "fov_y_deg", 80 },
        { typeof(rs_camera_desc), "ortho_height", 88 },
        { typeof(rs_camera_desc), "lens_shift", 96 },
        { typeof(rs_camera_desc), "near_clip", 112 },
        { typeof(rs_camera_desc), "far_clip", 120 },
        { typeof(rs_environment_desc), "sky_color", 8 },
        { typeof(rs_environment_desc), "strength", 20 },
        { typeof(rs_environment_desc), "sun_direction", 24 },
        { typeof(rs_environment_desc), "sun_strength", 48 },
        { typeof(rs_environment_desc), "sun_angle_deg", 52 },
        { typeof(rs_environment_desc), "hdri_path", 56 },
        { typeof(rs_environment_desc), "hdri_rotation_deg", 64 },
        { typeof(rs_environment_desc), "ground_shadow_catcher", 68 },
        { typeof(rs_environment_desc), "lights", 72 },
        { typeof(rs_environment_desc), "light_count", 80 },
        { typeof(rs_environment_desc), "ground_elevation", 88 },
        { typeof(rs_light_desc), "power", 112 },
        { typeof(rs_look_desc), "exposure_ev", 12 },
        { typeof(rs_look_desc), "vignette", 32 },
        { typeof(rs_look_desc), "haze", 36 },
        { typeof(rs_look_desc), "haze_color", 44 },
        { typeof(rs_look_desc), "glare", 56 },
        { typeof(rs_look_desc), "line_weight", 60 },
        { typeof(rs_look_desc), "outline", 64 },
        { typeof(rs_look_desc), "backdrop", 68 },
        { typeof(rs_look_desc), "backdrop_color", 72 },
        { typeof(rs_look_desc), "backdrop_color2", 84 },
        { typeof(rs_render_settings), "mode", 12 },
        { typeof(rs_render_settings), "ao_distance", 24 },
        { typeof(rs_render_settings), "flags", 28 },
        { typeof(rs_render_settings), "surface", 32 },
        { typeof(rs_render_settings), "clay_color", 36 },
        { typeof(rs_render_settings), "ao_strength", 48 },
        { typeof(rs_render_settings), "toon_bands", 52 },
        { typeof(rs_render_settings), "toon_light", 56 },
        { typeof(rs_render_settings), "edge_radius", 60 },
        { typeof(rs_render_settings), "color_amount", 64 },
        { typeof(rs_render_settings), "resin_opacity", 68 },
        { typeof(rs_render_status), "message", 8 },
        { typeof(rs_frame_info), "converged", 20 },
        { typeof(rs_frame_info), "scene_revision", 24 },
        { typeof(rs_frame_info), "elapsed_ms", 32 },
    };

    [Theory]
    [MemberData(nameof(Offsets))]
    public void Offset_matches_C_header(Type type, string field, int expected)
        => Assert.Equal(expected, (int)Marshal.OffsetOf(type, field));

    [Fact]
    public void Create_sets_struct_size()
    {
        Assert.Equal(272u, rs_device_info.Create().struct_size);
        Assert.Equal(32u, rs_session_desc.Create().struct_size);
        Assert.Equal(144u, rs_session_info.Create().struct_size);
        Assert.Equal(56u, rs_mesh_desc.Create().struct_size);
        Assert.Equal(168u, rs_instance_desc.Create().struct_size);
        Assert.Equal(144u, rs_material_desc.Create().struct_size);
        Assert.Equal(80u, rs_texture_desc.Create().struct_size);
        Assert.Equal(24u, rs_layer_desc.Create().struct_size);
        Assert.Equal(128u, rs_camera_desc.Create().struct_size);
        Assert.Equal(96u, rs_environment_desc.Create().struct_size);
        Assert.Equal(96u, rs_look_desc.Create().struct_size);
        Assert.Equal(72u, rs_render_settings.Create().struct_size);
        Assert.Equal(520u, rs_render_status.Create().struct_size);
        Assert.Equal(40u, rs_frame_info.Create().struct_size);
    }

    [Fact]
    public void Enums_are_32_bit_with_header_values()
    {
        foreach (var t in new[] { typeof(RsStatus), typeof(RsBackendKind), typeof(RsDeviceKind), typeof(RsDenoiserDevice), typeof(RsMode), typeof(RsProjection), typeof(RsEnvKind), typeof(RsViewTransform), typeof(RsPass),
                               typeof(RsSurface), typeof(RsToonLight), typeof(RsBackdrop) })
            Assert.Equal(typeof(int), Enum.GetUnderlyingType(t));
        Assert.Equal(99, (int)RsStatus.Internal);
        Assert.Equal(7, (int)RsStatus.FrameSize); // API 0.2
        Assert.Equal(7, (int)RsDeviceKind.Metal);
        Assert.Equal(4, (int)RsMode.Muted);
        // API 0.7
        Assert.Equal([5, 6, 7, 8, 9], new[] { RsMode.Ao, RsMode.Toon, RsMode.Sketch, RsMode.Blueprint, RsMode.XRay }.Select(m => (int)m));
        Assert.Equal(2, (int)RsSurface.Layer);
        Assert.Equal(1, (int)RsToonLight.Camera);
        Assert.Equal(2, (int)RsBackdrop.Gradient);
        Assert.Equal(128u, (uint)RenderFlags.SoftEdges);
        // The app's enums are cast straight to the core's.
        foreach (var mode in Rhinoscape.App.Look.ViewModes.All)
            Assert.Equal(mode.ToString(), ((RsMode)(int)mode).ToString());
        Assert.Equal((int)RsSurface.Clay, (int)Rhinoscape.App.Look.SurfaceKind.Clay);
        Assert.Equal((int)RsToonLight.Camera, (int)Rhinoscape.App.Look.KeyLight.Camera);
        Assert.Equal(4, (int)RsPass.ObjectId);
    }

    [Fact]
    public unsafe void Render_error_is_only_reported_for_failed_renders()
    {
        var status = rs_render_status.Create();
        ReadOnlySpan<byte> bytes = "GPU failure µ"u8;
        for (int i = 0; i < bytes.Length; i++) status.message[i] = bytes[i];
        Assert.Null(status.Error);
        status.failed = 1;
        Assert.Equal("GPU failure µ", status.Error);
    }

    [Fact]
    public unsafe void Fixed_strings_decode_utf8_up_to_nul()
    {
        var info = rs_session_info.Create();
        var bytes = "Radeon 8060S µ"u8;
        for (int i = 0; i < bytes.Length; i++) info.device_name[i] = bytes[i];
        Assert.Equal("Radeon 8060S µ", info.DeviceName);
    }
}
