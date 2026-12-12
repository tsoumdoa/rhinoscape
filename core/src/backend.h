// Internal backend interface. The C API layer (src/api.cpp) owns the scene
// store and the look pipeline; a Backend only turns a committed SceneSnapshot
// into linear radiance plus auxiliary passes. Two implementations:
//   src/backends/reference/  small CPU tracer, always built (tests, CI, fallback)
//   src/backends/cycles/     Cycles, built when RS_WITH_CYCLES=ON
#pragma once

#include <rhinoscape/core.h>

#include <array>
#include <cstdint>
#include <functional>
#include <memory>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <vector>

namespace rs {

struct Mesh {
    std::vector<float> positions;  // xyz
    std::vector<float> normals;    // xyz or empty
    std::vector<float> uvs;        // uv or empty
    std::vector<uint32_t> indices; // 3 per triangle
};

struct Instance {
    uint64_t mesh_id = 0;
    std::array<double, 16> transform{}; // row-major, column vectors
    uint32_t material_id = 0;
    uint32_t layer_id = 0;
    uint32_t object_index = 0;
    bool visible = true;
    bool cast_shadows = true;
};

// One image bound to one material channel (rs_texture_desc, validated).
struct Texture {
    uint32_t slot = RS_TEX_BASE_COLOR; // rs_texture_slot, < RS_TEX_SLOT_COUNT
    std::string path;                  // UTF-8, non-empty
    float amount = 1;
    uint32_t flags = 0;                // RS_TEXF_*
    uint32_t projection = RS_TEXPROJ_UV;
    std::array<float, 12> transform{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0}; // row-major 3x4
    float box_blend = 0;
    bool operator==(const Texture&) const = default;
};

struct Material {
    std::array<float, 3> base_color{0.8f, 0.8f, 0.8f};
    float metallic = 0, roughness = 0.5f, specular = 0.5f;
    float transmission = 0, ior = 1.5f, alpha = 1;
    std::array<float, 3> emission_color{0, 0, 0};
    float emission_strength = 0;
    bool thin_walled = false;
    std::string base_color_texture; // folded into `textures` by the API layer
    // API 0.5 (see rs_material_desc).
    float specular_tint = 0, anisotropic = 0, anisotropic_rotation = 0;
    float sheen = 0, sheen_tint = 0, clearcoat = 0, clearcoat_roughness = 0;
    float subsurface = 0;
    std::array<float, 3> subsurface_color{0, 0, 0}; // all zero = base colour
    float subsurface_radius = 0.01f;                // metres
    float displacement_scale = 0, displacement_midlevel = 0;
    uint32_t displacement_method = RS_DISPLACE_BUMP;
    std::vector<Texture> textures;
    bool operator==(const Material&) const = default;
};

struct Layer {
    std::array<float, 3> color{0.8f, 0.8f, 0.8f};
    bool visible = true;
    bool glazing = false, ghost = false;
};

struct Camera {
    rs_projection projection = RS_PROJ_PERSPECTIVE;
    std::array<double, 3> eye{0, -10, 2}, target{0, 0, 0}, up{0, 0, 1};
    double fov_y_deg = 40, ortho_height = 10;
    std::array<double, 2> lens_shift{0, 0};
    double near_clip = 0.01, far_clip = 1e5;
};

struct Lamp {
    uint32_t kind = 0;
    std::array<float, 3> color{};
    std::array<double, 3> location{}, direction{}, u{}, v{};
    float power = 0, angle = 0, smooth = 0;
    bool shadows = true;
    bool operator==(const Lamp&) const = default;
};

struct Environment {
    rs_env_kind kind = RS_ENV_UNIFORM;
    std::array<float, 3> sky_color{1, 1, 1};
    float strength = 1;
    std::array<double, 3> sun_direction{0.3, -0.5, 0.8};
    float sun_strength = 3, sun_angle_deg = 0.5f;
    std::string hdri_path;
    float hdri_rotation_deg = 0;
    bool ground_shadow_catcher = false;
    uint32_t ground_mode = 0;
    double ground_elevation = 0;
    std::vector<Lamp> lights;
    bool operator==(const Environment&) const = default;
};

// Muted retains materials but uses a diffuse overcast sky for every preset.
inline Environment muted_sky() {
    Environment e;
    e.kind = RS_ENV_SUN_SKY;
    e.sun_direction = {0.0, -0.6, 0.8};
    e.sun_strength = 0;
    return e;
}

// Immutable view of the scene at one committed revision. Shared pointers let
// backends keep unchanged meshes between commits (content-hash ids).
struct SceneSnapshot {
    uint64_t revision = 0;
    std::unordered_map<uint64_t, std::shared_ptr<const Mesh>> meshes;
    std::unordered_map<uint64_t, Instance> instances;
    std::unordered_map<uint32_t, Material> materials;
    std::unordered_map<uint32_t, Layer> layers;
    Camera camera;
    Environment environment;
    // What changed since the previous commit, so backends can update
    // incrementally. On the first commit or after rs_scene_clear, all true.
    bool geometry_changed = true, materials_changed = true, camera_changed = true,
         environment_changed = true, full_reset = true;
};

struct RenderSettings {
    uint32_t width = 1280, height = 720;
    rs_mode mode = RS_MODE_CLAY;
    uint32_t max_samples = 256;
    float preview_scale = 1.0f;
    float ao_distance = 1.0f;
    bool transparent = false;
    bool shadows = true;
    bool lamps = true, portals = true, ground = false;
};

// Linear output of one progressive step. Buffers are width*height*channels,
// top row first.
struct FrameBuffers {
    uint32_t width = 0, height = 0, samples = 0;
    bool denoised = false;
    std::vector<float> color;     // RGBA scene-linear
    std::vector<float> albedo;    // RGBA, optional
    std::vector<float> normal;    // RGBA (xyz world normal), optional
    std::vector<float> depth;     // 1 channel, camera distance, optional
    std::vector<float> ao;        // 1 channel, optional
    std::vector<float> object_id; // 1 channel, optional
};

// Thrown by Backend::start when no device can render (maps to RS_ERR_DEVICE).
struct DeviceError : std::runtime_error {
    using std::runtime_error::runtime_error;
};

class Backend {
public:
    virtual ~Backend() = default;
    virtual rs_backend_kind kind() const = 0;
    virtual rs_device_kind device() const = 0;
    virtual std::string device_name() const = 0;
    virtual rs_denoiser_device denoiser() const = 0;

    // Called with the scene lock released. Must be cheap to call repeatedly;
    // backends diff against what they hold using the *_changed flags.
    virtual void set_scene(std::shared_ptr<const SceneSnapshot> scene) = 0;
    virtual void set_settings(const RenderSettings& settings) = 0;

    // Renders until max_samples or cancel(); calls on_frame on each new
    // displayable frame (from the backend's own thread or the caller's).
    // A backend whose last render failed recovers its device here (possibly
    // switching to the CPU); throws DeviceError if nothing can render.
    virtual void start(std::function<void(const FrameBuffers&)> on_frame) = 0;
    virtual void cancel() = 0; // blocks until the render thread stopped

    // Why the current render stopped on its own (empty if it did not). Any
    // thread, never blocks on the render thread. Cleared by start().
    virtual std::string render_error() const { return {}; }
};

struct BackendCreateInfo {
    rs_device_kind device = RS_DEVICE_AUTO;
    std::string device_id;
    rs_denoiser_device denoiser = RS_DENOISE_AUTO;
    uint32_t threads = 0;
};

// Factories. The cycles factory only exists when RS_WITH_CYCLES is defined.
std::unique_ptr<Backend> create_reference_backend(const BackendCreateInfo& info, std::string* error);
#ifdef RS_WITH_CYCLES
std::unique_ptr<Backend> create_cycles_backend(const BackendCreateInfo& info, std::string* error);
std::vector<rs_device_info> cycles_devices();
#endif

} // namespace rs
