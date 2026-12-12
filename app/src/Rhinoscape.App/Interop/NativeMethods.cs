// Raw P/Invoke surface: one entry per function in core.h, nothing more.
// All structs are passed by pointer (core.h never passes structs by value).
// Strings: rs_last_error returns a borrowed thread-local pointer, so it is bound
// as byte* (a `string` return would make the marshaller free core memory).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rhinoscape.App.Interop;

internal static unsafe partial class NativeMethods
{
    public const string LibraryName = "rhinoscape_core";

    // ---- library ----
    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint rs_api_version();

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte* rs_last_error();

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint rs_backend_available(RsBackendKind backend);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_device_count(RsBackendKind backend, uint* out_count);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_device_get(RsBackendKind backend, uint index, rs_device_info* @out);

    // ---- session ----
    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_session_create(rs_session_desc* desc, nint* @out);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void rs_session_destroy(nint s);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_session_get_info(nint s, rs_session_info* @out);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_set_frame_callback(nint s, delegate* unmanaged[Cdecl]<void*, rs_frame_info*, void> cb, void* user);

    // ---- staged scene edits ----
    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_scene_clear(nint s);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_mesh_set(nint s, ulong mesh_id, rs_mesh_desc* mesh);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_mesh_remove(nint s, ulong mesh_id);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_instance_set(nint s, ulong instance_id, rs_instance_desc* inst);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_instance_remove(nint s, ulong instance_id);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_material_set(nint s, uint material_id, rs_material_desc* mat);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_layer_set(nint s, uint layer_id, rs_layer_desc* layer);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_camera_set(nint s, rs_camera_desc* cam);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_environment_set(nint s, rs_environment_desc* env);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_scene_commit(nint s, ulong revision);

    // ---- rendering ----
    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_render_start(nint s, rs_render_settings* settings);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_render_cancel(nint s);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_render_get_status(nint s, rs_render_status* status);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_look_set(nint s, rs_look_desc* look);

    // ---- frame readback ----
    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_frame_read_display(nint s, byte* rgba8, nuint stride, rs_frame_info* out_info);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_frame_read_linear(nint s, float* rgba32f, nuint stride, rs_frame_info* out_info);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_frame_read_pass(nint s, RsPass pass, float* dst, nuint stride, uint* out_channels);

    // ---- API 0.2: capacity-checked readback (RS_ERR_FRAME_SIZE when the frame does not fit) ----
    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_frame_read_display_into(nint s, byte* rgba8, nuint stride, uint capacity_width, uint capacity_height, rs_frame_info* out_info);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_frame_read_linear_into(nint s, float* rgba32f, nuint stride, uint capacity_width, uint capacity_height, rs_frame_info* out_info);

    [LibraryImport(LibraryName), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RsStatus rs_frame_read_pass_into(nint s, RsPass pass, float* dst, nuint stride, uint capacity_width, uint capacity_height, uint* out_channels, rs_frame_info* out_info);
}
