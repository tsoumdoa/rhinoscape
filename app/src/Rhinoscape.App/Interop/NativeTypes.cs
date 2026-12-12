// Blittable mirrors of the structs and enums in core/include/rhinoscape/core.h.
// Layout rules: LayoutKind.Sequential, natural C alignment on x64 (pointers and
// 64-bit values 8-aligned), C enums are 32-bit ints, fixed arrays inline.
// Every struct has a static Create() that fills struct_size, so callers never
// forget it. Field names follow the C header to make review against it easy.
// StructLayoutTests checks sizes and offsets against values computed from the header.
#pragma warning disable IDE1006 // C naming on purpose
using System.Runtime.InteropServices;
using System.Text;

namespace Rhinoscape.App.Interop;

public enum RsStatus : int
{
    Ok = 0,
    InvalidArg = 1,
    NotFound = 2,
    Unsupported = 3,
    Device = 4,
    OutOfMemory = 5,
    Busy = 6,
    FrameSize = 7, // API 0.2: frame larger than the destination capacity (*_into reads)
    Internal = 99,
}

public enum RsBackendKind : int { Auto = 0, Reference = 1, Cycles = 2 }

public enum RsDeviceKind : int { Auto = 0, Cpu = 1, Hip = 2, HipRt = 3, Cuda = 4, Optix = 5, OneApi = 6, Metal = 7 }

public enum RsDenoiserDevice : int { Auto = 0, Off = 1, Cpu = 2, Gpu = 3 }

public enum RsMode : int { Photo = 0, Clay = 1, Line = 2, Paper = 3, Muted = 4 }

public enum RsProjection : int { Perspective = 0, Parallel = 1 }

public enum RsEnvKind : int { Uniform = 0, SunSky = 1, Hdri = 2 }

public enum RsViewTransform : int { AgX = 0, Standard = 1 }

public enum RsPass : int { Depth = 0, Normal = 1, Albedo = 2, Ao = 3, ObjectId = 4 }

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_device_info
{
    public uint struct_size;
    public RsDeviceKind kind;
    public fixed byte name[128];
    public fixed byte id[128];
    public ulong memory_bytes;

    public static rs_device_info Create() => new() { struct_size = (uint)sizeof(rs_device_info) };

    public string Name { get { fixed (byte* p = name) return NativeString.FromFixed(p, 128); } }
    public string Id { get { fixed (byte* p = id) return NativeString.FromFixed(p, 128); } }
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_session_desc
{
    public uint struct_size;
    public RsBackendKind backend;
    public RsDeviceKind device;
    public byte* device_id;          // const char*, UTF-8, nullable
    public RsDenoiserDevice denoiser;
    public uint threads;

    public static rs_session_desc Create() => new() { struct_size = (uint)sizeof(rs_session_desc) };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_session_info
{
    public uint struct_size;
    public RsBackendKind backend;
    public RsDeviceKind device;
    public fixed byte device_name[128];
    public RsDenoiserDevice denoiser;

    public static rs_session_info Create() => new() { struct_size = (uint)sizeof(rs_session_info) };

    public string DeviceName { get { fixed (byte* p = device_name) return NativeString.FromFixed(p, 128); } }
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_mesh_desc
{
    public uint struct_size;
    public float* positions;
    public float* normals;
    public float* uvs;
    public uint vertex_count;
    public uint* indices;
    public uint triangle_count;

    public static rs_mesh_desc Create() => new() { struct_size = (uint)sizeof(rs_mesh_desc) };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_instance_desc
{
    public uint struct_size;
    public ulong mesh_id;
    public fixed double transform[16];
    public uint material_id;
    public uint layer_id;
    public uint object_index;
    public int visible;
    public int cast_shadows;

    public static rs_instance_desc Create() => new() { struct_size = (uint)sizeof(rs_instance_desc) };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_material_desc
{
    public uint struct_size;
    public fixed float base_color[3];
    public float metallic;
    public float roughness;
    public float specular;
    public float transmission;
    public float ior;
    public float alpha;
    public fixed float emission_color[3];
    public float emission_strength;
    public int thin_walled;
    public byte* base_color_texture;  // const char*, UTF-8, nullable

    public static rs_material_desc Create() => new() { struct_size = (uint)sizeof(rs_material_desc) };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_layer_desc
{
    public uint struct_size;
    public fixed float color[3];
    public int visible;

    public static rs_layer_desc Create() => new() { struct_size = (uint)sizeof(rs_layer_desc) };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_camera_desc
{
    public uint struct_size;
    public RsProjection projection;
    public fixed double eye[3];
    public fixed double target[3];
    public fixed double up[3];
    public double fov_y_deg;
    public double ortho_height;
    public fixed double lens_shift[2];
    public double near_clip;
    public double far_clip;

    public static rs_camera_desc Create() => new() { struct_size = (uint)sizeof(rs_camera_desc) };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_environment_desc
{
    public uint struct_size;
    public RsEnvKind kind;
    public fixed float sky_color[3];
    public float strength;
    public fixed double sun_direction[3];
    public float sun_strength;
    public float sun_angle_deg;
    public byte* hdri_path;           // const char*, UTF-8, nullable
    public float hdri_rotation_deg;
    public int ground_shadow_catcher;

    public static rs_environment_desc Create() => new() { struct_size = (uint)sizeof(rs_environment_desc) };
}

[StructLayout(LayoutKind.Sequential)]
public struct rs_look_desc
{
    public uint struct_size;
    public RsViewTransform view;
    public int auto_exposure;
    public float exposure_ev;
    public float white_balance_k;
    public float contrast;
    public float saturation;
    public float grain;
    public float vignette;

    public static unsafe rs_look_desc Create() => new() { struct_size = (uint)sizeof(rs_look_desc) };
}

[Flags]
public enum RenderFlags : uint { None = 0, Transparent = 1, NoShadows = 2 }

[StructLayout(LayoutKind.Sequential)]
public struct rs_render_settings
{
    public uint struct_size;
    public uint width;
    public uint height;
    public RsMode mode;
    public uint max_samples;
    public float preview_scale;
    public float ao_distance;
    public RenderFlags flags;

    public static unsafe rs_render_settings Create() => new() { struct_size = (uint)sizeof(rs_render_settings) };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct rs_render_status
{
    public uint struct_size;
    public int failed;
    public fixed byte message[512];

    public static rs_render_status Create() => new() { struct_size = (uint)sizeof(rs_render_status) };
    public string? Error
    {
        get
        {
            if (failed == 0) return null;
            fixed (byte* p = message) return message[0] == 0 ? "Unknown render failure" : NativeString.FromFixed(p, 512);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct rs_frame_info
{
    public uint struct_size;
    public uint width;
    public uint height;
    public uint samples;
    public int denoised;
    public int converged;
    public ulong scene_revision;
    public double elapsed_ms;

    public static unsafe rs_frame_info Create() => new() { struct_size = (uint)sizeof(rs_frame_info) };
}

internal static unsafe class NativeString
{
    public static string FromFixed(byte* p, int capacity)
    {
        int len = 0;
        while (len < capacity && p[len] != 0) len++;
        return Encoding.UTF8.GetString(p, len);
    }

    public static string FromPointer(byte* p) => p == null ? string.Empty : Marshal.PtrToStringUTF8((nint)p) ?? string.Empty;
}
