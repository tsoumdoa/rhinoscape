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
#define RS_API_VERSION_MINOR 7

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
    RS_MODE_MUTED = 4,
    /* API 0.7. See docs/modes.md. */
    RS_MODE_AO = 5,        /* ambient occlusion only: the surface colour (rs_surface) times
                            * occlusion, unlit, on a light ground. ao_distance and
                            * ao_strength apply */
    RS_MODE_TOON = 6,      /* cel shading: flat tone steps from one key light with cast
                            * shadows, the surface colour (rs_surface), ink outlines */
    RS_MODE_SKETCH = 7,    /* pencil on paper: hatching from tone, hand-drawn outlines */
    RS_MODE_BLUEPRINT = 8, /* white linework on blueprint blue with a faint grid */
    RS_MODE_XRAY = 9,      /* see-through shells whose edges glow, on a dark ground */
    RS_MODE_RESIN = 10     /* lit like RS_MODE_PHOTO, every object cast in tinted, frosted,
                            * translucent resin; resin_opacity applies. Objects cast no
                            * shadows, and RS_RENDER_GROUND, RS_RENDER_NO_SHADOWS and
                            * RS_RENDER_NO_PORTALS do nothing */
} rs_mode;

/* API 0.7: what colours the surfaces in RS_MODE_PHOTO, RS_MODE_AO, RS_MODE_TOON,
 * RS_MODE_XRAY and RS_MODE_RESIN (other modes ignore it). Glass and cut-outs stay
 * see-through in every case. */
typedef enum rs_surface {
    RS_SURFACE_MATERIAL = 0, /* the assigned material's base colour and texture */
    RS_SURFACE_CLAY = 1,     /* one matte colour, rs_render_settings.clay_color (in
                              * RS_MODE_RESIN: one resin tint) */
    RS_SURFACE_LAYER = 2     /* the layer colour, rs_layer_desc.color */
} rs_surface;

/* API 0.7: the key light of RS_MODE_TOON and RS_MODE_SKETCH. */
typedef enum rs_toon_light {
    RS_TOON_LIGHT_SUN = 0,   /* rs_environment_desc.sun_direction (a fixed three-quarter
                              * light when the sun is below the horizon) */
    RS_TOON_LIGHT_CAMERA = 1 /* over the camera's left shoulder, follows the view */
} rs_toon_light;

/* API 0.7: what the camera sees behind the model in the display image. The
 * lighting never changes with it: sky and panorama still light the scene. */
typedef enum rs_backdrop {
    RS_BACKDROP_NONE = 0,    /* the render's own background (sky, paper, transparent) */
    RS_BACKDROP_SOLID = 1,   /* rs_look_desc.backdrop_color */
    RS_BACKDROP_GRADIENT = 2 /* backdrop_color at the top to backdrop_color2 at the bottom */
} rs_backdrop;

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

/* API 0.5: material texture channels (rs_texture_desc.slot). See docs/materials.md.
 * Colour slots blend the image colour over the material colour by amount.
 * Value slots blend the image luminance (or alpha, RS_TEXF_ALPHA_CHANNEL)
 * over the scalar by amount. Bump and normal slots use amount as strength. */
typedef enum rs_texture_slot {
    RS_TEX_BASE_COLOR = 0,           /* colour, over base_color */
    RS_TEX_METALLIC = 1,
    RS_TEX_ROUGHNESS = 2,
    RS_TEX_SPECULAR = 3,
    RS_TEX_SPECULAR_TINT = 4,
    RS_TEX_TRANSMISSION = 5,
    RS_TEX_ALPHA = 6,                /* 1 = opaque, 0 = cut out */
    RS_TEX_EMISSION = 7,             /* colour, over emission_color */
    RS_TEX_BUMP = 8,                 /* height map; RS_TEXF_NORMAL_MAP: tangent-space normal map */
    RS_TEX_NORMAL = 9,               /* tangent-space normal map */
    RS_TEX_DISPLACEMENT = 10,        /* height map, see displacement_* */
    RS_TEX_CLEARCOAT = 11,
    RS_TEX_CLEARCOAT_ROUGHNESS = 12,
    RS_TEX_CLEARCOAT_BUMP = 13,      /* coat height map; RS_TEXF_NORMAL_MAP: normal map */
    RS_TEX_SHEEN = 14,
    RS_TEX_SHEEN_TINT = 15,
    RS_TEX_SUBSURFACE = 16,
    RS_TEX_SUBSURFACE_COLOR = 17,    /* colour, over subsurface_color */
    RS_TEX_ANISOTROPIC = 18,
    RS_TEX_ANISOTROPIC_ROTATION = 19,
    RS_TEX_SLOT_COUNT = 20           /* unknown slots are ignored */
} rs_texture_slot;

enum {
    RS_TEXF_INVERT = 1u,             /* value slots: 1 - value */
    RS_TEXF_ALPHA_CHANNEL = 2u,      /* value slots: the image's alpha instead of its luminance */
    RS_TEXF_LINEAR = 4u,             /* colour slots: pixels are scene-linear (default: 8/16-bit
                                      * integer images are sRGB, float images linear) */
    RS_TEXF_CLAMP = 8u,              /* no tiling; outside 0..1 the texture has no effect */
    RS_TEXF_NORMAL_MAP = 16u,        /* RS_TEX_BUMP / RS_TEX_CLEARCOAT_BUMP hold a normal map */
    RS_TEXF_NORMAL_DIRECTX = 32u,    /* normal maps with green pointing down (default OpenGL) */
    RS_TEXF_CLOSEST = 64u            /* nearest-pixel filtering instead of linear */
};

typedef enum rs_texture_projection {
    RS_TEXPROJ_UV = 0,               /* the mesh uvs (rs_mesh_desc.uvs) */
    RS_TEXPROJ_WORLD_PLANAR = 1,     /* world position in metres; image x, y after the transform */
    RS_TEXPROJ_WORLD_BOX = 2         /* world position, projected along the dominant normal axis */
} rs_texture_projection;

/* API 0.5. One image applied to one material channel. */
typedef struct rs_texture_desc {
    uint32_t struct_size;            /* also the array stride, see rs_material_desc.textures */
    uint32_t slot;                   /* rs_texture_slot */
    const char* path;                /* UTF-8 image path; NULL, empty or missing files are skipped */
    float amount;                    /* 0..1 blend weight; bump/normal/coat bump: strength */
    uint32_t flags;                  /* RS_TEXF_* */
    uint32_t projection;             /* rs_texture_projection; unknown values use RS_TEXPROJ_UV */
    float transform[12];             /* row-major 3x4 affine from (u, v, 0, 1), or from the world
                                      * position in metres, to image coordinates (repeat, offset,
                                      * rotation). All zero = identity. */
    float box_blend;                 /* RS_TEXPROJ_WORLD_BOX: 0 hard seams .. 1 soft */
} rs_texture_desc;

typedef enum rs_displacement_method {
    RS_DISPLACE_BUMP = 0,            /* shading only (default; works on any mesh density) */
    RS_DISPLACE_TRUE = 1             /* move vertices along the normal, plus bump for detail */
} rs_displacement_method;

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
    const char* base_color_texture; /* UTF-8 path, nullable; same as an RS_TEX_BASE_COLOR texture
                                     * with amount 1, used only if `textures` has none */
    /* API 0.5. Read only when struct_size covers them; older callers get the
     * defaults in brackets. Values are clamped to their ranges. */
    float specular_tint;          /* 0..1, tints the dielectric reflection towards base_color [0] */
    float anisotropic;            /* 0..1 [0] */
    float anisotropic_rotation;   /* 0..1 of a full turn [0] */
    float sheen;                  /* 0..1 cloth sheen [0] */
    float sheen_tint;             /* 0..1, white .. base_color [0] */
    float clearcoat;              /* 0..1 lacquer layer, IOR 1.5 [0] */
    float clearcoat_roughness;    /* 0..1 [0] */
    float subsurface;             /* 0..1 [0] */
    float subsurface_color[3];    /* linear scattering colour; all zero = base_color [0] */
    float subsurface_radius;      /* mean free path in metres; <= 0 uses 0.01 [0] */
    float displacement_scale;     /* metres for an image value of 1 above midlevel; 0 = off [0] */
    float displacement_midlevel;  /* image value of zero displacement [0] */
    uint32_t displacement_method; /* rs_displacement_method [RS_DISPLACE_BUMP] */
    uint32_t texture_count;       /* at most 64 [0] */
    const rs_texture_desc* textures; /* texture_count records, stride textures[0].struct_size;
                                      * copied by rs_material_set */
} rs_material_desc;

typedef struct rs_layer_desc {
    uint32_t struct_size;
    float color[3];               /* linear; used by RS_MODE_LINE fills */
    int32_t visible;
    uint32_t flags;               /* API 0.5: bit 0 glazing, bit 1 ghost as glass */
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

/* Positions and full edge vectors in metres. Direction points into the scene.
 * Rectangular lights are centred, and spot_angle is the full cone in radians. */
typedef struct rs_light_desc {
    uint32_t kind; /* 0 point, 1 spot, 2 rectangle, 3 linear, 4 directional */
    float color[3];
    double location[3], direction[3], u[3], v[3];
    float power, spot_angle, smooth;
    int32_t cast_shadows;
} rs_light_desc;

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
    /* API 0.5. rs_environment_set copies the array before returning. */
    const rs_light_desc* lights;
    uint32_t light_count;
    uint32_t ground_mode; /* 0 off, 1 fixed, 2 automatic */
    double ground_elevation;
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
    /* API 0.5 (appended; a caller passing the 0.4 struct_size, 36, gets 0 for
     * all of them, i.e. no haze and no glare). See docs/look.md. */
    float haze;                   /* 0..1 aerial haze from the depth pass: the share of
                                   * the haze colour at the horizon. 0 = off */
    float haze_distance;          /* world units over which haze builds up (63%); 0 = auto:
                                   * clear at the nearest geometry, 3/4 of `haze` at the
                                   * far end of the frame, whatever the model's scale */
    float haze_color[3];          /* linear Rec.709 tint, only its hue counts: brightness
                                   * follows the visible sky (else the metered scene).
                                   * 0,0,0 = the colour of the visible sky */
    float glare;                  /* 0..1 soft glow around highlights. 0 = off */
    float line_weight;            /* API 0.6: stroke multiplier 0.25..4, 0 = default 1 */
    /* API 0.7 (appended; a caller passing the 0.6 struct_size, 64, gets 0 for all
     * of them: the mode's own outlines and the render's own background). */
    float outline;                /* ink outlines from the mesh edges, in any mode. 0 = the
                                   * mode's default (drawn in LINE, TOON, SKETCH and BLUEPRINT,
                                   * none elsewhere); > 0 = opacity, clamped to 1; < 0 = none */
    uint32_t backdrop;            /* rs_backdrop. The display image is composited over the
                                   * backdrop wherever the render is not opaque and comes out
                                   * opaque, so render with RS_RENDER_TRANSPARENT. The linear
                                   * readback and the passes are unchanged. In RS_MODE_RESIN
                                   * the backdrop takes the colour of the resin it is seen
                                   * through; alpha alone holds no colour */
    float backdrop_color[3];      /* linear Rec.709; shown exactly (sRGB-encoded, no view
                                   * transform, exposure, haze or grain) */
    float backdrop_color2[3];     /* RS_BACKDROP_GRADIENT: the colour at the bottom */
} rs_look_desc;

enum { RS_RENDER_TRANSPARENT = 1u, RS_RENDER_NO_SHADOWS = 2u, RS_RENDER_NO_LAMPS = 4u,
       RS_RENDER_NO_PORTALS = 8u, RS_RENDER_GROUND = 16u, RS_RENDER_PREVIEW = 32u,
       RS_RENDER_MOTION = 64u,
       RS_RENDER_SOFT_EDGES = 128u /* API 0.7: round hard edges in shading (edge_radius) */ };
/* API 0.7: soft contact shading multiplied over the display image of RS_MODE_PHOTO,
 * RS_MODE_MUTED and RS_MODE_TOON (other modes ignore it). It is the AO pass
 * (rays of ao_distance) smoothed along surfaces, raised to ao_strength; glass,
 * the background and the linear readback are unchanged. With the flag the
 * backend also traces the AO pass in RS_RENDER_PREVIEW and RS_RENDER_MOTION
 * renders, so the shading shows while the camera moves. */
enum { RS_RENDER_AO_OVERLAY = 256u };

typedef struct rs_render_settings {
    uint32_t struct_size;
    uint32_t width;
    uint32_t height;
    rs_mode mode;
    uint32_t max_samples;         /* 0 = until cancelled */
    float preview_scale;          /* <1 renders reduced resolution while navigating */
    float ao_distance;            /* world units, for clay/line AO */
    uint32_t flags;               /* API 0.4, zero for opaque sky and shadows */
    /* API 0.7. Read only when struct_size covers them; older callers (struct_size
     * 32) get the defaults in brackets. */
    uint32_t surface;             /* rs_surface [RS_SURFACE_MATERIAL] */
    float clay_color[3];          /* RS_SURFACE_CLAY, and the base under color_amount: linear
                                   * Rec.709, each 0..1; all zero = the mode's default (a warm
                                   * white) [0] */
    float ao_strength;            /* RS_MODE_AO: 0.25..4 exponent on the occlusion, so higher
                                   * is darker; 0 = default 1 [0] */
    uint32_t toon_bands;          /* RS_MODE_TOON: 2..5 tone steps; 0 = default 3 [0] */
    uint32_t toon_light;          /* rs_toon_light [RS_TOON_LIGHT_SUN] */
    float edge_radius;            /* RS_RENDER_SOFT_EDGES: rounding radius in world units
                                   * (metres), at most 0.1; 0 = default 0.004 [0] */
    float color_amount;           /* RS_MODE_AO and RS_MODE_TOON with RS_SURFACE_MATERIAL or
                                   * RS_SURFACE_LAYER: 0..1, how strongly the material or layer
                                   * colour shows over the clay colour (clay_color), blended
                                   * like a layer's opacity in display values; 1 = full colour,
                                   * small values approach the clay model; 0 = default 1 [0] */
    float resin_opacity;          /* RS_MODE_RESIN: 0..1, how solid the resin is; low values
                                   * are clear jelly, 1 is solid matte plastic. A material's
                                   * transmission lowers it further, so glass stays clearer;
                                   * 0 = default 0.5 [0] */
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
 * revision. A commit that changes something restarts a running render.
 * Committing a scene clear invalidates previous frame readback, even if the
 * revision is reused. A commit never starts a stopped render. */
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
 * the last linear frame, then fire the frame callback (if a frame exists).
 * struct_size may be the API 0.4 size (36): the fields added later are 0.
 * Haze and glare change only the display image, never the linear readback,
 * and are not applied in RS_MODE_LINE (its fills are unlit layer colours). */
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
