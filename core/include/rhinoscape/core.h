/*
 * rhinoscape-core public C API.
 *
 * This header is the contract between the native render core and the C# app
 * (P/Invoke). Keep it plain C: fixed-width types, no C++ in the ABI, no
 * structs passed by value, every struct starts with a `struct_size` field so
 * the ABI can grow without breaking callers.
 *
 * Threading: every function may be called from any thread, but calls on one
 * session are serialised by the caller (the app owns one session per document).
 * Exception: rs_frame_read_*, rs_render_get_status (and rs_last_error) are
 * safe concurrently with any other call on the session except
 * rs_session_destroy, and must NOT be made under the caller's own session lock: rs_render_cancel, rs_render_start, rs_scene_commit, rs_look_set,
 * rs_set_frame_callback and rs_session_destroy block until the render thread
 * (and an in-flight frame callback) has finished, so a callback that reads a
 * frame while the caller holds its session lock across one of those calls
 * deadlocks. The callback itself must not call those blocking functions.
 * rs_session_destroy frees the session: the caller must make sure no read is
 * in flight and none starts once destroy has been called (e.g. clear the
 * callback and cancel the render, then wait for its own reader threads).
 * The frame callback is invoked from the core's render thread (or, after
 * rs_look_set, from the thread that called rs_look_set); it must not call back
 * into the session except rs_frame_read_* functions. The render thread is
 * blocked while the callback runs, so reads made inside the callback always see
 * exactly the frame the callback announced.
 *
 * Scene edits are staged and only take effect on rs_scene_commit(). A commit
 * restarts progressive rendering. This maps 1:1 onto the protocol's revisioned
 * snapshots and deltas (see docs/protocol.md).
 *
 * Coordinates: right-handed, Z up, model units are metres after the plugin
 * scales them. Matrices are 4x4 row-major, column-vector convention
 * (p' = M * p), i.e. the same layout as Rhino's Transform.
 */
#ifndef RHINOSCAPE_CORE_H
#define RHINOSCAPE_CORE_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  if defined(RS_CORE_BUILD)
#    define RS_API __declspec(dllexport)
#  else
#    define RS_API __declspec(dllimport)
#  endif
#  define RS_CALL __cdecl
#else
#  define RS_API __attribute__((visibility("default")))
#  define RS_CALL
#endif

/* Bumped on any breaking ABI change. Minor = additive. */
#define RS_API_VERSION_MAJOR 0
#define RS_API_VERSION_MINOR 4

typedef struct rs_session rs_session;

typedef enum rs_status {
    RS_OK = 0,
    RS_ERR_INVALID_ARG = 1,
    RS_ERR_NOT_FOUND = 2,
    RS_ERR_UNSUPPORTED = 3, /* e.g. device or mode not compiled in */
    RS_ERR_DEVICE = 4,      /* device init / kernel load failure */
    RS_ERR_OUT_OF_MEMORY = 5,
    RS_ERR_BUSY = 6,
    RS_ERR_FRAME_SIZE = 7,  /* API 0.2: frame larger than the destination (see *_into) */
    RS_ERR_INTERNAL = 99
} rs_status;

typedef enum rs_backend_kind {
    RS_BACKEND_AUTO = 0,      /* Cycles if compiled in, else reference */
    RS_BACKEND_REFERENCE = 1, /* small built-in CPU tracer: tests, CI, fallback */
    RS_BACKEND_CYCLES = 2
} rs_backend_kind;

typedef enum rs_device_kind {
    RS_DEVICE_AUTO = 0,
    RS_DEVICE_CPU = 1,
    RS_DEVICE_HIP = 2,
    RS_DEVICE_HIPRT = 3,
    RS_DEVICE_CUDA = 4,
    RS_DEVICE_OPTIX = 5,
    RS_DEVICE_ONEAPI = 6,
    RS_DEVICE_METAL = 7
} rs_device_kind;

typedef enum rs_denoiser_device {
    RS_DENOISE_AUTO = 0,
    RS_DENOISE_OFF = 1,
    RS_DENOISE_CPU = 2,
    RS_DENOISE_GPU = 3
} rs_denoiser_device;

typedef enum rs_mode {
    RS_MODE_PHOTO = 0,
    RS_MODE_CLAY = 1,  /* material override: matte white, sky light, AO */
    RS_MODE_LINE = 2,  /* layer colour, AO and projected mesh edges */
    RS_MODE_PAPER = 3, /* clay/line x paper texture, grain */
    RS_MODE_MUTED = 4
} rs_mode;

typedef enum rs_projection {
    RS_PROJ_PERSPECTIVE = 0,
    RS_PROJ_PARALLEL = 1
} rs_projection;

typedef enum rs_env_kind {
    RS_ENV_UNIFORM = 0,  /* constant sky colour */
    RS_ENV_SUN_SKY = 1,  /* physical sky + sun lamp from sun_direction */
    RS_ENV_HDRI = 2
} rs_env_kind;

typedef enum rs_view_transform {
    RS_VIEW_AGX = 0,
    RS_VIEW_STANDARD = 1 /* plain sRGB OETF, for debugging */
} rs_view_transform;

typedef struct rs_device_info {
    uint32_t struct_size;
    rs_device_kind kind;
    char name[128];
    char id[128];        /* stable id usable in rs_session_desc.device_id */
    uint64_t memory_bytes;
} rs_device_info;

typedef struct rs_session_desc {
    uint32_t struct_size;
    rs_backend_kind backend;
    rs_device_kind device;        /* preferred; falls back to CPU if unavailable */
    const char* device_id;        /* optional, from rs_device_info.id */
    rs_denoiser_device denoiser;
    uint32_t threads;             /* 0 = all cores */
} rs_session_desc;

typedef struct rs_session_info {
    uint32_t struct_size;
    rs_backend_kind backend;
    rs_device_kind device;        /* the device actually in use */
    char device_name[128];
    rs_denoiser_device denoiser;  /* the denoiser device actually in use */
} rs_session_info;

typedef struct rs_mesh_desc {
    uint32_t struct_size;
    const float* positions;       /* xyz * vertex_count */
    const float* normals;         /* xyz * vertex_count, nullable */
    const float* uvs;             /* uv * vertex_count, nullable */
    uint32_t vertex_count;
    const uint32_t* indices;      /* 3 * triangle_count */
    uint32_t triangle_count;
} rs_mesh_desc;

typedef struct rs_instance_desc {
    uint32_t struct_size;
    uint64_t mesh_id;
    double transform[16];         /* row-major, column-vector convention */
    uint32_t material_id;
    uint32_t layer_id;
    uint32_t object_index;        /* for object-ID pass / picking */
    int32_t visible;
    int32_t cast_shadows;
} rs_instance_desc;

typedef struct rs_material_desc {
    uint32_t struct_size;
    float base_color[3];          /* linear Rec.709 */
    float metallic;
    float roughness;
    float specular;               /* 0.5 = IOR 1.5 dielectric */
    float transmission;
    float ior;
    float alpha;
    float emission_color[3];
    float emission_strength;
    int32_t thin_walled;          /* single-surface glass */
    const char* base_color_texture; /* UTF-8 path, nullable; M0 may ignore */
} rs_material_desc;

typedef struct rs_layer_desc {
    uint32_t struct_size;
    float color[3];               /* linear; used by RS_MODE_LINE fills */
    int32_t visible;
} rs_layer_desc;

typedef struct rs_camera_desc {
    uint32_t struct_size;
    rs_projection projection;
    double eye[3];
    double target[3];
    double up[3];
    double fov_y_deg;             /* perspective only */
    double ortho_height;          /* parallel only, world units */
    double lens_shift[2];         /* in units of frame height; two-point perspective.
                                   * Positive x moves the frame right, positive y moves
                                   * it up (so the subject moves left / down in the image),
                                   * like Blender's camera shift. */
    double near_clip;
    double far_clip;
} rs_camera_desc;

typedef struct rs_environment_desc {
    uint32_t struct_size;
    rs_env_kind kind;
    float sky_color[3];           /* RS_ENV_UNIFORM, linear */
    float strength;
    double sun_direction[3];      /* unit vector towards the sun */
    float sun_strength;
    float sun_angle_deg;          /* angular diameter, softness */
    const char* hdri_path;        /* UTF-8, RS_ENV_HDRI */
    float hdri_rotation_deg;
    int32_t ground_shadow_catcher;
} rs_environment_desc;

typedef struct rs_look_desc {
    uint32_t struct_size;
    rs_view_transform view;
    int32_t auto_exposure;        /* 1 = meter from luminance, then add exposure_ev */
    float exposure_ev;
    float white_balance_k;        /* Photographic white balance, 1000..40000 K, 6500 = identity.
                                   * The value is the temperature of the light to neutralise,
                                   * as in Lightroom/Blender: a HIGHER setting makes the image
                                   * WARMER, a lower one (e.g. 3200 for tungsten) cooler. */
    float contrast;               /* 1 = neutral */
    float saturation;             /* 1 = neutral */
    float grain;                  /* 0..1 */
    float vignette;               /* 0..1 */
} rs_look_desc;

enum { RS_RENDER_TRANSPARENT = 1u, RS_RENDER_NO_SHADOWS = 2u };

typedef struct rs_render_settings {
    uint32_t struct_size;
    uint32_t width;
    uint32_t height;
    rs_mode mode;
    uint32_t max_samples;         /* 0 = until cancelled */
    float preview_scale;          /* <1 renders reduced resolution while navigating */
    float ao_distance;            /* world units, for clay/line AO */
    uint32_t flags;               /* API 0.4, zero for opaque sky and shadows */
} rs_render_settings;

typedef struct rs_frame_info {
    uint32_t struct_size;
    uint32_t width;
    uint32_t height;
    uint32_t samples;
    int32_t denoised;
    int32_t converged;            /* reached max_samples */
    uint64_t scene_revision;      /* revision passed to the commit that produced it */
    double elapsed_ms;            /* since the commit */
} rs_frame_info;

/* Called on the render thread whenever a new frame is available, and once
 * more (with the same frame info) after rs_look_set re-applied the look to the
 * last frame. rs_set_frame_callback waits for an in-flight callback, so `user`
 * may be freed once it has returned. */
typedef void (RS_CALL *rs_frame_callback)(void* user, const rs_frame_info* info);

/* ---- library ---- */
RS_API uint32_t RS_CALL rs_api_version(void);         /* (major << 16) | minor */
RS_API const char* RS_CALL rs_last_error(void);       /* thread-local, UTF-8, never NULL */
RS_API uint32_t RS_CALL rs_backend_available(rs_backend_kind backend); /* 1/0 */
RS_API rs_status RS_CALL rs_device_count(rs_backend_kind backend, uint32_t* out_count);
RS_API rs_status RS_CALL rs_device_get(rs_backend_kind backend, uint32_t index, rs_device_info* out);

/* ---- session ---- */
RS_API rs_status RS_CALL rs_session_create(const rs_session_desc* desc, rs_session** out);
RS_API void RS_CALL rs_session_destroy(rs_session* s);
RS_API rs_status RS_CALL rs_session_get_info(rs_session* s, rs_session_info* out);
RS_API rs_status RS_CALL rs_set_frame_callback(rs_session* s, rs_frame_callback cb, void* user);

/* ---- staged scene edits (take effect on rs_scene_commit) ---- */
RS_API rs_status RS_CALL rs_scene_clear(rs_session* s);
RS_API rs_status RS_CALL rs_mesh_set(rs_session* s, uint64_t mesh_id, const rs_mesh_desc* mesh);
RS_API rs_status RS_CALL rs_mesh_remove(rs_session* s, uint64_t mesh_id);
RS_API rs_status RS_CALL rs_instance_set(rs_session* s, uint64_t instance_id, const rs_instance_desc* inst);
RS_API rs_status RS_CALL rs_instance_remove(rs_session* s, uint64_t instance_id);
RS_API rs_status RS_CALL rs_material_set(rs_session* s, uint32_t material_id, const rs_material_desc* mat);
RS_API rs_status RS_CALL rs_layer_set(rs_session* s, uint32_t layer_id, const rs_layer_desc* layer);
RS_API rs_status RS_CALL rs_camera_set(rs_session* s, const rs_camera_desc* cam);
RS_API rs_status RS_CALL rs_environment_set(rs_session* s, const rs_environment_desc* env);
/* Snapshots the staged scene. Validation: an instance whose mesh_id names no
 * staged mesh fails the commit with RS_ERR_NOT_FOUND (see rs_last_error); the
 * previously committed scene and the staged edits are left as they were.
 * Unknown material/layer ids are not errors: they use defaults (grey 0.8
 * diffuse; a visible layer with colour 0.8). Setting a value equal to the
 * current one is not a change. If the commit changes nothing, a running render
 * is NOT restarted: it keeps accumulating and its later frames report the new
 * revision. A commit that changes something restarts a running render. While
 * no render runs, a commit only stores the snapshot. */
RS_API rs_status RS_CALL rs_scene_commit(rs_session* s, uint64_t revision);

/* ---- rendering ---- */
RS_API rs_status RS_CALL rs_render_start(rs_session* s, const rs_render_settings* settings);
RS_API rs_status RS_CALL rs_render_cancel(rs_session* s);
/* API 0.3: state of the render started by rs_render_start. A render can stop
 * on its own with an error (e.g. GPU out of memory, a device or driver error);
 * no more frames arrive then, and `failed` is 1 with a message. The next
 * rs_render_start (or a commit that restarts the render) re-creates the
 * device, falling back to the CPU if the GPU stays unusable (see
 * rs_session_get_info), and clears the error; it returns RS_ERR_DEVICE if no
 * device works. Safe to call concurrently like rs_frame_read_*; never blocks
 * on the render thread. */
typedef struct rs_render_status {
    uint32_t struct_size;
    int32_t failed;    /* 1 if the current render stopped with an error */
    char message[512]; /* UTF-8, NUL-terminated; empty unless failed */
} rs_render_status;
RS_API rs_status RS_CALL rs_render_get_status(rs_session* s, rs_render_status* out);

/* Look changes never restart rendering: they re-run the look stage only, on
 * the last linear frame, then fire the frame callback (if a frame exists). */
RS_API rs_status RS_CALL rs_look_set(rs_session* s, const rs_look_desc* look);

/* ---- frame readback ----
 * display: look applied, sRGB-encoded RGBA8, premultiplied alpha.
 * linear:  scene-linear Rec.709 RGBA32F, associated alpha, no look (the EXR contract).
 * Both return RS_ERR_NOT_FOUND until the first frame exists.
 *
 * All read functions: `stride` is in BYTES between rows (top row first) and
 * must be >= width * bytes-per-pixel, else RS_ERR_INVALID_ARG. A NULL pixel
 * pointer reads nothing and only fills out_info / out_channels (a size query).
 * The frame size is rs_frame_info.width/height; it can differ from the render
 * settings (preview_scale < 1). It only changes when a render started with a
 * different size publishes its first frame; use the *_into variants below (or
 * read inside the frame callback) so that change cannot overflow a buffer. */
RS_API rs_status RS_CALL rs_frame_read_display(rs_session* s, uint8_t* rgba8, size_t stride, rs_frame_info* out_info);
RS_API rs_status RS_CALL rs_frame_read_linear(rs_session* s, float* rgba32f, size_t stride, rs_frame_info* out_info);
/* Auxiliary passes of the current frame (same width/height as rs_frame_info),
 * single channel float (depth, ao, object_id) or RGBA32F (normal, albedo).
 * Background (no hit) values: depth +inf (distance along the ray, world units),
 * normal (0,0,0,1), albedo (0,0,0,1), ao 1, object_id -1 (else
 * rs_instance_desc.object_index as float; indices above 2^24 are rounded to
 * the nearest float). Returns RS_ERR_NOT_FOUND if the
 * backend did not produce the pass. */
typedef enum rs_pass { RS_PASS_DEPTH = 0, RS_PASS_NORMAL = 1, RS_PASS_ALBEDO = 2, RS_PASS_AO = 3, RS_PASS_OBJECT_ID = 4 } rs_pass;
RS_API rs_status RS_CALL rs_frame_read_pass(rs_session* s, rs_pass pass, float* dst, size_t stride, uint32_t* out_channels);

/* API 0.2: capacity-checked reads (prefer these). The destination holds
 * capacity_width x capacity_height pixels with `stride` bytes per row
 * (stride >= capacity_width * bytes-per-pixel, else RS_ERR_INVALID_ARG). Under
 * the frame lock, if the current frame is larger than the capacity nothing is
 * written and RS_ERR_FRAME_SIZE is returned; out_info / out_channels are still
 * filled so the caller can reallocate and retry. On success out_info describes
 * exactly the frame that was copied (top-left aligned if smaller).
 * The functions above without _into trust the caller's buffer to match the
 * current frame size; a frame-size change between a size query and the read
 * (render restarted with a new size or preview_scale) can then overflow it. */
RS_API rs_status RS_CALL rs_frame_read_display_into(rs_session* s, uint8_t* rgba8, size_t stride,
                                                    uint32_t capacity_width, uint32_t capacity_height,
                                                    rs_frame_info* out_info);
RS_API rs_status RS_CALL rs_frame_read_linear_into(rs_session* s, float* rgba32f, size_t stride,
                                                   uint32_t capacity_width, uint32_t capacity_height,
                                                   rs_frame_info* out_info);
RS_API rs_status RS_CALL rs_frame_read_pass_into(rs_session* s, rs_pass pass, float* dst, size_t stride,
                                                 uint32_t capacity_width, uint32_t capacity_height,
                                                 uint32_t* out_channels, rs_frame_info* out_info);

#ifdef __cplusplus
}
#endif
#endif /* RHINOSCAPE_CORE_H */
