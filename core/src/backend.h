// Internal backend interface. The C API layer (src/api.cpp) owns the scene
// store and the look pipeline; a Backend only turns a committed SceneSnapshot
// into linear radiance plus auxiliary passes. Two implementations:
//   src/backends/reference/  small CPU tracer, always built (tests, CI, fallback)
//   src/backends/cycles/     Cycles, built when RS_WITH_CYCLES=ON
#pragma once

#include <rhinoscape/core.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <functional>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <vector>

namespace rs {

// Copy-on-write map so SceneSnapshot shares unchanged tables in O(1).
template <class K, class V>
class SharedMap {
public:
    using Map = std::unordered_map<K, V>;
    using value_type = typename Map::value_type;
    using const_iterator = typename Map::const_iterator;
    using iterator = typename Map::iterator;

    SharedMap() = default;
    SharedMap(const SharedMap&) = default;
    SharedMap(SharedMap&&) noexcept = default;
    SharedMap& operator=(const SharedMap&) = default;
    SharedMap& operator=(SharedMap&&) noexcept = default;

    bool empty() const { return !data_ || data_->empty(); }
    size_t size() const { return data_ ? data_->size() : 0; }
    size_t count(const K& k) const { return data_ ? data_->count(k) : 0; }
    const_iterator find(const K& k) const { return data_ ? data_->find(k) : empty_map().end(); }
    const_iterator begin() const { return data_ ? data_->begin() : empty_map().begin(); }
    const_iterator end() const { return data_ ? data_->end() : empty_map().end(); }
    const V& at(const K& k) const { return (data_ ? *data_ : empty_map()).at(k); }

    V& operator[](const K& k) { return unique()[k]; }
    V& at(const K& k) { return unique().at(k); }
    size_t erase(const K& k) { return data_ && data_->count(k) ? unique().erase(k) : 0; }
    void clear() { data_.reset(); }
    void reserve(size_t n) { unique().reserve(n); }

private:
    static const Map& empty_map() {
        static const Map m;
        return m;
    }
    Map& unique() {
        if (!data_) data_ = std::make_shared<Map>();
        else if (data_.use_count() > 1) data_ = std::make_shared<Map>(*data_);
        return *data_;
    }
    std::shared_ptr<Map> data_;
};

struct MeshBounds {
    std::array<float, 3> min{0, 0, 0}, max{0, 0, 0};
    bool valid = false;
};

struct DiagramMesh; // defined in look/diagram.cpp

struct Mesh {
    std::vector<float> positions;  // xyz
    std::vector<float> normals;    // xyz or empty
    std::vector<float> uvs;        // uv or empty
    std::vector<uint32_t> indices; // 3 per triangle

    struct Cache {
        std::once_flag bounds_once;
        MeshBounds bounds;
        std::once_flag diagram_once;
        std::shared_ptr<const DiagramMesh> diagram;
        Cache() = default;
        Cache(const Cache&) {}
        Cache& operator=(const Cache&) { return *this; }
        Cache(Cache&&) noexcept {}
        Cache& operator=(Cache&&) noexcept { return *this; }
    };
    mutable Cache cache;

    const MeshBounds& local_bounds() const {
        std::call_once(cache.bounds_once, [&] {
            if (positions.size() < 3) return;
            float mnx = positions[0], mny = positions[1], mnz = positions[2];
            float mxx = mnx, mxy = mny, mxz = mnz;
            for (size_t i = 3; i + 2 < positions.size(); i += 3) {
                const float x = positions[i], y = positions[i + 1], z = positions[i + 2];
                if (x < mnx) mnx = x;
                else if (x > mxx) mxx = x;
                if (y < mny) mny = y;
                else if (y > mxy) mxy = y;
                if (z < mnz) mnz = z;
                else if (z > mxz) mxz = z;
            }
            cache.bounds = {{mnx, mny, mnz}, {mxx, mxy, mxz}, true};
        });
        return cache.bounds;
    }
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
    SharedMap<uint64_t, std::shared_ptr<const Mesh>> meshes;
    SharedMap<uint64_t, Instance> instances;
    SharedMap<uint32_t, Material> materials;
    SharedMap<uint32_t, Layer> layers;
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
    bool preview = false, motion = false;
    // API 0.7 (rs_render_settings), validated and defaulted by the API layer.
    rs_surface surface = RS_SURFACE_MATERIAL;
    std::array<float, 3> clay_color{0, 0, 0}; // all zero = the mode's default
    float ao_strength = 1.0f;                 // 0.25..4
    uint32_t toon_bands = 3;                  // 2..5
    rs_toon_light toon_light = RS_TOON_LIGHT_SUN;
    bool soft_edges = false;
    float edge_radius = 0.004f;               // metres, (0, 0.1]
    float color_amount = 1.0f;                // (0, 1]: material/layer colour over clay
    float resin_opacity = 0.5f;               // (0, 1]: RS_MODE_RESIN, see resin_opacity()
    bool ao_overlay = false;                  // RS_RENDER_AO_OVERLAY
};

// RS_MODE_RESIN. The opacity of an object is the eased global opacity times
// (1 - kResinTransmissionShare x transmission), so glass stays clearer than an
// opaque material at any setting and still lets the view through at 1. Both
// backends use it; the Cycles graph builds the same formula from nodes.
constexpr float kDefaultResinOpacity = 0.5f;
// The resin colour of the clay surface when clay_color is all zero (linear).
constexpr std::array<float, 3> kDefaultResinTint{0.036f, 0.480f, 0.434f}; // sRGB #35B8B0, aqua
constexpr float kResinTransmissionShare = 0.8f;
// The setting is eased by kResinOpacityCurve first: a ray through a detailed
// model crosses many surfaces, so the middle of the slider has to stay clear
// enough to see in.
constexpr float kResinOpacityCurve = 2.0f;
inline float resin_density(float global) { return std::pow(std::clamp(global, 0.0f, 1.0f), kResinOpacityCurve); }
inline float resin_opacity(float global, float transmission) {
    const float t = std::clamp(transmission, 0.0f, 1.0f);
    return resin_density(global) * (1.0f - kResinTransmissionShare * t);
}
// The opacity of one surface of an object of `opacity`: a ray through a closed
// solid crosses two, so each holds back 1 - sqrt(1 - opacity).
inline float resin_layer_opacity(float opacity) {
    return 1.0f - std::sqrt(1.0f - std::clamp(opacity, 0.0f, 1.0f));
}
// Denser towards grazing angles: opacity + (1 - opacity) x kResinEdge x facing^kResinEdgePower,
// facing = 1 - |cos| between the view and the normal.
constexpr float kResinEdge = 0.85f, kResinEdgePower = 3.0f;
inline float resin_edge_opacity(float opacity, float facing) {
    return opacity + (1.0f - opacity) * kResinEdge * std::pow(std::clamp(facing, 0.0f, 1.0f), kResinEdgePower);
}
// Frost: a camera ray that passes a resin surface goes on in its direction plus
// an offset of up to kResinHaze per axis (the sum of two uniform numbers, so a
// tent), then normalised. What lies behind blurs more the further back it is.
// Light rays pass straight through.
constexpr float kResinHaze = 0.2f;
// What one see-through surface lets pass, as a pigment would: the colour's hue
// at full brightness (the colour over its largest channel) raised to
// resin_tint_power, darkened by kResinTintBase + kResinTintDark x (1 - value).
// Light through a solid crosses two surfaces, so at the default opacity one
// solid is tinted close to the hue itself and the colour deepens where solids
// stack: that saturation is what makes the cast read as resin and not as a
// faded picture. kResinTintBase darkens every colour a little per surface, so
// deep stacks are darker as well as more saturated and a one-colour cast keeps
// its depth. The darkening stays gentle, because a model has many stacked
// surfaces and a dark material should be a smoky resin, not an opaque one.
// kResinTintEps keeps black (no hue) neutral. A clearer cast holds less pigment:
// all terms grow with the global opacity.
constexpr float kResinTintPowerMin = 0.12f, kResinTintPowerGain = 0.56f;
constexpr float kResinTintBase = 0.05f, kResinTintDark = 0.12f, kResinTintEps = 0.02f;
// The pigment a material holds: the global opacity lowered by its transmission
// like the opacity itself, so glass is tinted lightly at any setting. It is the
// `global` of the tint functions below.
inline float resin_pigment(float global, float transmission) {
    return std::clamp(global, 0.0f, 1.0f) * (1.0f - kResinTransmissionShare * std::clamp(transmission, 0.0f, 1.0f));
}
inline float resin_tint_power(float global) {
    return kResinTintPowerMin + kResinTintPowerGain * std::clamp(global, 0.0f, 1.0f);
}
inline float resin_tint_dark(float global, float value) {
    return 1.0f - std::sqrt(std::clamp(global, 0.0f, 1.0f)) *
                      (kResinTintBase + kResinTintDark * (1.0f - std::clamp(value, 0.0f, 1.0f)));
}
inline std::array<float, 3> resin_tint(const std::array<float, 3>& c, float global) {
    const float v = (std::max)({c[0], c[1], c[2], 0.0f});
    const float k = 1.0f / (v + kResinTintEps), power = resin_tint_power(global), dark = resin_tint_dark(global, v);
    std::array<float, 3> t{};
    for (int i = 0; i < 3; ++i)
        t[i] = std::pow((std::min)(((std::max)(c[i], 0.0f) + kResinTintEps) * k, 1.0f), power) * dark;
    return t;
}

// color_amount: one channel of `colour` laid over `clay` at `amount`, like a
// layer's opacity in an image editor, so blended in display values (gamma
// 2.2), not linear ones. The Cycles graphs build the same formula from nodes.
constexpr float kColorAmountGamma = 2.2f;
inline float fade_over_clay(float clay, float colour, float amount) {
    const float c = std::pow((std::max)(clay, 0.0f), 1.0f / kColorAmountGamma);
    const float m = std::pow((std::max)(colour, 0.0f), 1.0f / kColorAmountGamma);
    return std::pow((std::max)(c + (m - c) * amount, 0.0f), kColorAmountGamma);
}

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
    // RGB, optional (Resin over a transparent film): the share of what is
    // behind the picture that each channel lets through. Alpha holds only its
    // mean (1 - alpha), which would turn a backdrop seen through amber resin
    // grey; the display stage tints the backdrop with this instead
    // (stylize::backdrop). Not denoised.
    std::vector<float> transmit;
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
    // When `reusable` is true, the caller may swap buffers out of `fb` so the
    // backend reuses the returned storage on the next frame (zero-copy handoff).
    // A backend whose last render failed recovers its device here (possibly
    // switching to the CPU); throws DeviceError if nothing can render.
    virtual void start(std::function<void(FrameBuffers&, bool reusable)> on_frame) = 0;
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
