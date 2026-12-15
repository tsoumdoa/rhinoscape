// Cycles backend: translates a committed SceneSnapshot into a Cycles scene and
// renders it progressively with an interactive (non-background) ccl::Session.
//
// Threading model (see backend.h / core.h):
//  - set_scene/set_settings only store the pending state (any thread, mutex).
//  - start() runs on the API thread while no render runs: it translates the
//    scene under scene->mutex, resets the Cycles session and starts it.
//  - Cycles' session thread calls our OutputDriver after each batch of samples
//    (update_render_tile) and when max_samples is reached (write_render_tile);
//    we read the passes and call on_frame from that thread, holding
//    publish_mutex_.
//  - cancel() first closes the publish gate under publish_mutex_ (so it waits
//    for an in-flight callback and no callback can start afterwards), then
//    cancels the Cycles session and waits for its thread to go idle.
//  - Render failures (device errors, readback out of memory) are recorded in
//    state_mutex_-guarded fields by the session thread (Progress update
//    callback, publish()). The API thread reads Cycles' own error state only
//    while the session thread is idle. start() rebuilds a failed session.
//
// Only Cycles (Apache-2.0) APIs are used; nothing is taken from Blender.
#include "cycles_backend.h"
#include "cycles_materials.h"
#include "cycles_devices.h"
#include "parallel.h"
#include "ground_matte.h"
#include "key_light.h"

#include "device/device.h"
// Include order matters: scene/background.h declares NODE_SOCKET_API(Shader *, shader)
// with Shader only forward-declared. If Shader is incomplete there, the inline
// set_shader(Shader*) binds to Node::set(const SocketType&, bool) and stores a
// garbage pointer (crash in Background::tag_update). shader.h must come first.
#include "scene/shader.h"
#include "scene/background.h"
#include "scene/camera.h"
#include "scene/film.h"
#include "scene/integrator.h"
#include "scene/light.h"
#include "scene/mesh.h"
#include "scene/object.h"
#include "scene/pass.h"
#include "scene/scene.h"
#include "scene/shader_graph.h"
#include "scene/shader_nodes.h"
#include "session/buffers.h"
#include "session/output_driver.h"
#include "integrator/path_trace.h"
#include "session/session.h"
#include "util/boundbox.h"
#include "util/colorspace.h"
#include "util/hash.h"
#include "util/log.h"
#include "util/path.h"
#include "util/system.h"
#include "util/transform.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <optional>
#include <set>
#include <thread>
#include <unordered_map>
#include <unordered_set>

namespace rs::cycles {
namespace {

using clock_t_ = std::chrono::steady_clock;
double ms_since(clock_t_::time_point t0) {
    return std::chrono::duration<double, std::milli>(clock_t_::now() - t0).count();
}

constexpr float kPi = 3.14159265358979f;
// Pass names registered on the Cycles film.
const char* const kPassCombined = "combined";
const char* const kPassDenoised = "denoised";
const char* const kPassPosition = "position";
const char* const kPassNormal = "normal";
const char* const kPassObjectId = "object_id";
const char* const kPassAo = "ao";
const char* const kPassTransmit = "rs_transmit";
const char* const kAovAlbedo = "rs_albedo";

// Physical sky (multiple scattering) radiance relative to the reference
// backend's analytic sky. Calibrated so that a horizontal white surface under
// the sky alone gets about the same irradiance in both backends for a sun at
// 45 degrees (measured: sky-only irradiance on a white plane, 256 spp). The
// physical sky still gets brighter with sun elevation, unlike the reference.
// The sun lamp needs no scale: both backends treat sun_strength as irradiance.
constexpr float kSkyScale = 0.0375f;

// ---- what lies below the horizon, and the sky without a sun (docs/lighting.md) ----
//
// A model without a site sits on level ground that reflects the light falling
// on it: its radiance is albedo * (sun + sky irradiance) / pi, so it stays in
// step with the sunlit and shaded surfaces of the model in every preset and
// lights soffits from below as real ground does. It is part of the world, so
// it receives no shadows; the generated ground plane (RS_RENDER_GROUND) adds
// them. Towards the horizon it fades into the sky's horizon colour.
constexpr float kGroundAlbedo[3] = {0.27f, 0.26f, 0.245f}; // gravel or weathered concrete
constexpr float kHorizonFade = 0.07f; // sine of the angle below the horizon where 63% is ground (4 degrees)

// Irradiance of the physical sky alone on level ground at strength 1 (kSkyScale
// included), by sun elevation in degrees. Measured with a grey card facing up,
// 256 spp, altitude 100 m. Cycles cannot light a background, so the ground
// colour is computed from this.
struct SkyIrradiance {
    float elevation_deg;
    float rgb[3];
};
constexpr SkyIrradiance kSkyIrradiance[] = {
    {-10.0f, {0.0000f, 0.0003f, 0.0014f}}, {-6.0f, {0.0002f, 0.0011f, 0.0048f}}, {-3.0f, {0.0056f, 0.0068f, 0.0171f}},
    {-1.0f, {0.0277f, 0.0284f, 0.0468f}},  {0.0f, {0.0459f, 0.0487f, 0.0717f}},  {1.0f, {0.0646f, 0.0737f, 0.1031f}},
    {3.0f, {0.0975f, 0.1283f, 0.1806f}},   {6.0f, {0.1354f, 0.2019f, 0.3075f}},  {10.0f, {0.1713f, 0.2752f, 0.4498f}},
    {15.0f, {0.2025f, 0.3364f, 0.5702f}},  {25.0f, {0.2436f, 0.4135f, 0.7166f}}, {40.0f, {0.2836f, 0.4882f, 0.8586f}},
    {60.0f, {0.3180f, 0.5528f, 0.9821f}},  {90.0f, {0.3374f, 0.5896f, 1.0514f}},
};

// An overcast sky is the CIE standard one: neutral, three times brighter at the
// zenith than at the horizon, L(z) = Lz * (1 + 2 z) / 3. At strength 1 it gives
// level ground the irradiance of the clear sky under a sun at 40 degrees, so a
// preset's strength means the same amount of skylight with or without a sun.
constexpr float kOvercastIrradiance = 0.47f;
// A sun weaker than this is a sun behind cloud: the sky blends from clear to
// overcast as sun_strength falls from kClearSunStrength to 0.
constexpr float kClearSunStrength = 1.0f;

// ---- one-time process setup ------------------------------------------------

std::string module_dir() {
    HMODULE hm = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(&module_dir), &hm))
        return {};
    std::wstring buf(MAX_PATH, L'\0');
    for (;;) {
        const DWORD n = GetModuleFileNameW(hm, buf.data(), DWORD(buf.size()));
        if (n == 0) return {};
        if (n < buf.size()) {
            buf.resize(n);
            break;
        }
        buf.resize(buf.size() * 2);
    }
    const size_t slash = buf.find_last_of(L"\\/");
    if (slash != std::wstring::npos) buf.resize(slash);
    const int len = WideCharToMultiByte(CP_UTF8, 0, buf.c_str(), int(buf.size()), nullptr, 0, nullptr, nullptr);
    std::string out(size_t(len), '\0');
    WideCharToMultiByte(CP_UTF8, 0, buf.c_str(), int(buf.size()), out.data(), len, nullptr, nullptr);
    return out;
}

void init_once() {
    static std::once_flag once;
    std::call_once(once, [] {
        // Kernels (lib/kernel_<arch>.fatbin.zst) are looked up next to the module
        // that contains this code: rhinoscape_core.dll, or the test/tool exe.
        ccl::path_init(module_dir());
        ccl::log_init(nullptr);
        const char* lvl = std::getenv("RS_CYCLES_LOG"); // e.g. "info" to see devices/denoiser
        if (lvl && *lvl) ccl::log_level_set(std::string(lvl));
        else ccl::log_level_set(ccl::LOG_LEVEL_ERROR);
    });
}

// All devices compiled into this Cycles build, probed once (cycles_devices.cpp).
const std::vector<ProbedDevice>& device_list() {
    static std::once_flag once;
    static std::vector<ProbedDevice> devices;
    std::call_once(once, [] {
        init_once();
        devices = probe_devices();
    });
    return devices;
}

// ---- small math helpers ----------------------------------------------------

ccl::float3 f3(const std::array<float, 3>& a) { return ccl::make_float3(a[0], a[1], a[2]); }
ccl::float3 f3(const std::array<double, 3>& a) { return ccl::make_float3(float(a[0]), float(a[1]), float(a[2])); }
float smoothstep(float a, float b, float x) {
    const float t = std::clamp((x - a) / (b - a), 0.0f, 1.0f);
    return t * t * (3 - 2 * t);
}

bool same(const Material& a, const Material& b) { return a == b; }
bool same(const Environment& a, const Environment& b) {
    return a == b;
}
bool same_f3(const ccl::float3& a, const ccl::float3& b) { return a.x == b.x && a.y == b.y && a.z == b.z; }
bool same_f4(const ccl::float4& a, const ccl::float4& b) {
    return a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w;
}
bool same_tfm(const ccl::Transform& a, const ccl::Transform& b) {
    return same_f4(a.x, b.x) && same_f4(a.y, b.y) && same_f4(a.z, b.z);
}

enum PassBits : uint32_t {
    kPassBitPosition = 1u << 0,
    kPassBitNormal = 1u << 1,
    kPassBitObjectId = 1u << 2,
    kPassBitAo = 1u << 3,
    kPassBitAlbedo = 1u << 4,
    kPassMaskAll = kPassBitPosition | kPassBitNormal | kPassBitObjectId | kPassBitAo | kPassBitAlbedo,
    kPassBitTransmit = 1u << 5, // see transmit_pass_mask
};

uint32_t desired_pass_mask(const RenderSettings& st) {
    if (!st.preview && !st.motion) return kPassMaskAll;
    switch (st.mode) {
    case RS_MODE_CLAY:
        return kPassBitPosition | kPassBitNormal | kPassBitObjectId | kPassBitAo;
    case RS_MODE_LINE:
        return kPassBitPosition | kPassBitObjectId | kPassBitAo | kPassBitAlbedo;
    case RS_MODE_SKETCH:    // hatching follows the normal, the tone and the occlusion
    case RS_MODE_BLUEPRINT: // surfaces are shaded by facing (normal) and occlusion
        return kPassBitPosition | kPassBitNormal | kPassBitObjectId | kPassBitAo | kPassBitAlbedo;
    case RS_MODE_AO:
    case RS_MODE_TOON:
    case RS_MODE_XRAY:
        // Outlines (depth, object id, normal) and the surface colour; the
        // occlusion is already in the colour, so no AO pass rays.
        return kPassBitPosition | kPassBitNormal | kPassBitObjectId | kPassBitAlbedo;
    default: // PHOTO, MUTED, RESIN
        // Motion and settled preview both keep depth (position + object_id) so
        // aerial haze and the haze-driven exposure estimate stay consistent while
        // the camera moves, and so Cycles does not reallocate passes on the
        // motion -> settled transition. AO ray tracing, normal and albedo passes
        // are unused here and skipped.
        return kPassBitPosition | kPassBitObjectId;
    }
}

// RS_RENDER_AO_OVERLAY: the display stage smooths the AO pass along surfaces
// (position, normal and object id), so previews of the overlay modes keep
// those passes too. Adding passes leaves the combined image unchanged.
uint32_t overlay_pass_mask(const RenderSettings& st) {
    if (!st.ao_overlay) return 0;
    if (st.mode != RS_MODE_PHOTO && st.mode != RS_MODE_MUTED && st.mode != RS_MODE_TOON) return 0;
    return kPassBitPosition | kPassBitNormal | kPassBitObjectId | kPassBitAo;
}

// Resin over a transparent film: what the resin lets through of the backdrop,
// per channel (FrameBuffers::transmit). Cycles' alpha holds only its mean. It
// is Cycles' background pass with a world that is white to the camera
// (sync_environment): a camera ray that leaves the scene through tinted
// transparent layers writes its throughput there.
uint32_t transmit_pass_mask(const RenderSettings& st) {
    return st.mode == RS_MODE_RESIN && st.transparent ? uint32_t(kPassBitTransmit) : 0u;
}

// Row-major 4x4 (column vectors) -> Cycles 3x4 affine. Returns false if not finite.
bool to_transform(const std::array<double, 16>& m, ccl::Transform& t) {
    for (int i = 0; i < 12; ++i)
        if (!std::isfinite(m[i])) return false;
    t.x = ccl::make_float4(float(m[0]), float(m[1]), float(m[2]), float(m[3]));
    t.y = ccl::make_float4(float(m[4]), float(m[5]), float(m[6]), float(m[7]));
    t.z = ccl::make_float4(float(m[8]), float(m[9]), float(m[10]), float(m[11]));
    return true;
}

// Frame with the given unit z axis (columns x, y, z), no translation.
ccl::Transform frame_z(ccl::float3 z) {
    ccl::float3 x = std::fabs(z.z) < 0.99f ? ccl::cross(ccl::make_float3(0, 0, 1), z) : ccl::cross(ccl::make_float3(1, 0, 0), z);
    x = ccl::normalize(x);
    const ccl::float3 y = ccl::cross(z, x);
    ccl::Transform t;
    t.x = ccl::make_float4(x.x, y.x, z.x, 0);
    t.y = ccl::make_float4(x.y, y.y, z.y, 0);
    t.z = ccl::make_float4(x.z, y.z, z.z, 0);
    return t;
}

enum class ModeClass { Photo, Clay, Line, Ao, Toon, Xray, Resin };
ModeClass mode_class(rs_mode m) {
    switch (m) {
    case RS_MODE_CLAY: return ModeClass::Clay;
    case RS_MODE_AO: return ModeClass::Ao;
    case RS_MODE_TOON: return ModeClass::Toon;
    case RS_MODE_XRAY: return ModeClass::Xray;
    case RS_MODE_RESIN: return ModeClass::Resin; // Photo's light, every object in resin
    case RS_MODE_LINE:
    case RS_MODE_SKETCH:    // API 0.7: both draw over the unlit pass, like Line
    case RS_MODE_BLUEPRINT: return ModeClass::Line;
    default: return ModeClass::Photo; // PHOTO, MUTED (muting is a look-stage operation)
    }
}

// API 0.7 stylised modes: unlit or single key light, own background, no lamps.
bool stylised(ModeClass m) { return m == ModeClass::Ao || m == ModeClass::Toon || m == ModeClass::Xray; }
// Toon and x-ray are noise-free apart from anti-aliasing: denoising would only
// soften band edges and glow lines, so they skip it.
bool mode_denoises(ModeClass m) { return m != ModeClass::Toon && m != ModeClass::Xray; }

// Backgrounds of the stylised modes (linear). AO: a light cool grey, so a
// white clay model (and its sunlit roof) stands out from it. Toon: a pale,
// slightly cool sky. X-ray: deep navy so the glow reads.
ccl::float3 mode_background(ModeClass m) {
    switch (m) {
    case ModeClass::Ao: return ccl::make_float3(0.78f, 0.80f, 0.83f);
    case ModeClass::Toon: return ccl::make_float3(0.80f, 0.85f, 0.90f);
    case ModeClass::Xray: return ccl::make_float3(0.006f, 0.010f, 0.022f);
    default: return ccl::make_float3(1.0f, 1.0f, 1.0f);
    }
}

// Default override colours when clay_color is all zero: a warm white that
// keeps detail under a strong sun (Photo, AO, Toon), a cool white glow (X-ray),
// an aqua acrylic (Resin, kDefaultResinTint).
std::array<float, 3> default_clay(ModeClass m) {
    if (m == ModeClass::Xray) return {0.62f, 0.80f, 1.0f};
    if (m == ModeClass::Resin) return kDefaultResinTint;
    return {0.80f, 0.77f, 0.71f};
}

// Ghosted layers: pale blue thin glass (Photo builds its ghost shader from it too).
Material ghost_material() {
    Material ghost;
    ghost.base_color = {.68f, .84f, .94f};
    ghost.alpha = .24f;
    ghost.roughness = .18f;
    ghost.transmission = .75f;
    ghost.thin_walled = true;
    return ghost;
}

struct MeshKey {
    const Mesh* mesh;
    const ccl::Shader* shader;
    bool operator==(const MeshKey& o) const { return mesh == o.mesh && shader == o.shader; }
};
struct MeshKeyHash {
    size_t operator()(const MeshKey& k) const {
        return std::hash<const void*>()(k.mesh) ^ (std::hash<const void*>()(k.shader) * 0x9E3779B97F4A7C15ull);
    }
};

// Exposes session internals we need from the output driver and the API thread.
class RsSession final : public ccl::Session {
public:
    using ccl::Session::Session;
    // Samples in the render buffer. Progress' sample count is only updated
    // after the display/output update, so it lags one batch; the render
    // scheduler counts samples when it schedules them, i.e. before the output
    // driver sees them. Session thread only.
    int rendered_samples() const { return render_scheduler_.get_num_rendered_samples(); }
    // Whether the denoised pass holds a real denoised result (else Cycles
    // returns the noisy pass for it). Session thread only.
    bool has_denoised_result() const { return path_trace_ && path_trace_->has_denoised_result(); }
    // Synchronised with the session thread (session_thread_mutex_).
    bool thread_rendering() { return is_session_thread_rendering(); }
};

class CyclesBackend;

// Forwards Cycles' tile callbacks to the backend.
class RsOutputDriver final : public ccl::OutputDriver {
public:
    explicit RsOutputDriver(CyclesBackend* b) : backend_(b) {}
    void write_render_tile(const Tile& tile) override;
    bool update_render_tile(const Tile& tile) override;

private:
    CyclesBackend* backend_;
};

class CyclesBackend final : public Backend {
public:
    CyclesBackend(const ccl::DeviceInfo& device, const ccl::DeviceInfo& cpu, const BackendCreateInfo& info)
        : device_info_(device), cpu_info_(cpu), denoise_request_(info.denoiser), threads_(info.threads) {}
    ~CyclesBackend() override {
        cancel();
        session_.reset(); // joins the Cycles session thread, frees scene and device
    }

    // Creates the Cycles session. For GPU devices also loads the kernels by
    // rendering a tiny frame (with denoising), so kernel, driver and denoiser
    // failures surface here and the factory can fall back to the CPU rather
    // than failing at the first render.
    bool init(std::string* error);

    rs_backend_kind kind() const override { return RS_BACKEND_CYCLES; }
    rs_device_kind device() const override { return kind_of(device_info_); }
    std::string device_name() const override {
        if (device_info_.type == ccl::DEVICE_CPU) {
            const uint32_t n = threads_ ? threads_ : uint32_t(std::max(1u, std::thread::hardware_concurrency()));
            return "Cycles CPU: " + device_info_.description + " (" + std::to_string(n) + " threads)";
        }
        return "Cycles " + ccl::Device::string_from_type(device_info_.type) + ": " + device_info_.description;
    }
    rs_denoiser_device denoiser() const override {
        if (denoise_request_ == RS_DENOISE_OFF) return RS_DENOISE_OFF;
        // Mirrors Cycles' choice (integrator/denoiser.cpp): OIDN on the render GPU
        // if that device supports it, else OIDN on the CPU.
        return gpu_denoise() ? RS_DENOISE_GPU : RS_DENOISE_CPU;
    }

    void set_scene(std::shared_ptr<const SceneSnapshot> scene) override {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        if (!scene || scene == pending_scene_) return;
        pending_geometry_dirty_ |= scene->geometry_changed || scene->full_reset;
        pending_materials_dirty_ |= scene->materials_changed || scene->full_reset;
        pending_environment_dirty_ |= scene->environment_changed || scene->full_reset;
        pending_scene_ = std::move(scene);
    }
    void set_settings(const RenderSettings& settings) override {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        pending_settings_ = settings;
    }
    void start(std::function<void(FrameBuffers&, bool)> on_frame) override;
    void cancel() override;
    std::string render_error() const override {
        std::lock_guard<std::mutex> lock(state_mutex_);
        return render_error_;
    }

    // Session thread (output driver).
    void publish(const ccl::OutputDriver::Tile& tile, bool final_write);

    CyclesStats stats() const {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        return stats_;
    }

private:
    bool gpu_denoise() const {
        return denoise_request_ != RS_DENOISE_OFF && denoise_request_ != RS_DENOISE_CPU &&
               device_info_.type != ccl::DEVICE_CPU && (device_info_.denoisers & ccl::DENOISER_OPENIMAGEDENOISE);
    }
    bool open_device(std::string* error);
    bool create_session(std::string* error);
    bool warm_up(std::string* error, bool* denoised);
    void recover_device();
    void start_render(std::function<void(FrameBuffers&, bool)> on_frame);
    void publish_frame(const ccl::OutputDriver::Tile& tile);
    void apply_ground_matte(FrameBuffers& fb) const;
    void fail_render(const std::string& message); // session thread
    void on_progress_update(ccl::Progress* progress);

    void create_static_nodes();
    void sync(const SceneSnapshot& scene, const RenderSettings& st, bool geo, bool mat, bool env);
    void sync_passes(uint32_t mask);
    void sync_camera(const Camera& c, uint32_t w, uint32_t h);
    void sync_environment(const Environment& e, ModeClass mode, bool transmit_pass);
    void sync_room(const SceneSnapshot& scene, const RenderSettings& st);
    void sync_integrator(ModeClass mode, const RenderSettings& st);
    void sync_key_light(const SceneSnapshot& scene, const RenderSettings& st, ModeClass mode);
    void sync_material_shaders(const SceneSnapshot& scene, std::set<ccl::Shader*>& removed);
    void sync_objects(const SceneSnapshot& scene, const RenderSettings& st, ModeClass mode);
    ModeGraphParams mode_params(ModeClass mode, const RenderSettings& st) const;
    ccl::Shader* variant_shader(VariantKind kind, uint32_t id, bool unknown, const Material& m);
    void sync_variants(ModeClass mode, const RenderSettings& st);
    ccl::Mesh* build_mesh(const Mesh& src, ccl::Shader* shader);
    void fill_mesh(ccl::Mesh* m, const Mesh& src, ccl::Shader* shader);

    std::unique_ptr<ccl::ShaderGraph> material_graph(const Material& m) const;
    std::unique_ptr<ccl::ShaderGraph> clay_graph() const;
    std::unique_ptr<ccl::ShaderGraph> line_graph(float ao_distance) const;
    ccl::Shader* new_shader(const char* name, std::unique_ptr<ccl::ShaderGraph> graph);

    // API thread only (device_info_/denoise_request_ change only while idle).
    ccl::DeviceInfo device_info_;
    ccl::DeviceInfo cpu_info_; // fallback when the GPU becomes unusable
    rs_denoiser_device denoise_request_;
    uint32_t threads_;
    std::unique_ptr<RsSession> session_;
    ccl::SessionParams session_params_;

    // ---- pending state (any thread)
    mutable std::mutex pending_mutex_; // guards pending_*, stats_
    std::shared_ptr<const SceneSnapshot> pending_scene_;
    RenderSettings pending_settings_;
    bool pending_geometry_dirty_ = true, pending_materials_dirty_ = true, pending_environment_dirty_ = true;
    CyclesStats stats_;

    // ---- render state shared with the session thread
    mutable std::mutex state_mutex_; // guards the fields below
    std::condition_variable state_cv_;
    bool final_written_ = false;  // write_render_tile seen since the last start
    bool saw_denoised_ = false;   // a published frame carried a denoised result
    bool session_failed_ = false; // the session stopped with an error; recreate before reuse
    std::string render_error_;    // message for rs_render_get_status

    // ---- publishing (Cycles session thread, gated)
    std::mutex publish_mutex_;
    bool accepting_ = false;
    std::function<void(FrameBuffers&, bool)> on_frame_;
    int last_published_samples_ = -1;
    bool last_published_denoised_ = false;
    uint32_t frame_w_ = 0, frame_h_ = 0;
    bool frame_denoise_ = false; // denoising requested for this render
    uint32_t frame_pass_mask_ = kPassMaskAll;
    ccl::Transform cam_tfm_{};
    bool cam_ortho_ = false;
    // Viewplane (left, right, bottom, top) and tan(fov / 2) (perspective) or
    // world units per viewplane unit (parallel): the ray through each pixel.
    std::array<float, 4> cam_view_{-1, 1, -1, 1};
    float cam_scale_ = 1;
    // The generated ground over a transparent film this render (ground_matte.h):
    // its shadow fades out with distance; AO's sampled shadow is smoothed.
    struct GroundMatte {
        bool on = false, smooth = false;
        float cx = 0, cy = 0, z = 0, half = 0;
    } frame_ground_;
    std::vector<uint32_t> publish_pass_index_; // object pass id - 1 -> object_index
    FrameBuffers fb_;
    std::vector<float> tmp_;

    // ---- translated scene (API thread; only touched while Cycles is idle)
    bool running_ = false;
    bool synced_once_ = false;
    ModeClass synced_mode_ = ModeClass::Photo;
    bool synced_shadows_ = true, synced_transparent_ = false;
    float synced_ao_ = -1;
    uint32_t synced_pass_mask_ = kPassMaskAll;
    Environment synced_env_;
    RenderSettings room_settings_;
    struct PortalSpec {
        std::array<float, 3> p, x, z;
        float w, h;
        bool operator==(const PortalSpec&) const = default;
    };
    struct RoomState {
        bool active = false;
        bool shadows = true;
        std::vector<Lamp> lamps;
        std::vector<PortalSpec> portals;
        bool has_ground = false;
        std::array<float, 4> ground_xyzw{}; // cx, cy, z, r
        bool ground_catcher = false;
        ccl::Shader* ground_shader = nullptr; // null: the default material
        bool ground_id = true;                // visible in the object-id pass (Photo)
        bool operator==(const RoomState&) const = default;
    };
    // Room actually built in the Cycles scene; nullopt when unknown (fresh
    // session, or a rebuild that did not finish) so the next sync rebuilds.
    std::optional<RoomState> synced_room_;
    ccl::Object* ground_object_ = nullptr;
    uint32_t portal_count_ = 0;
    bool visible_ground_ = false;
    std::set<ccl::Object*> room_objects_;
    std::set<ccl::Geometry*> room_geometry_;
    ccl::Shader* ghost_shader_ = nullptr;
    // API 0.7 mode shaders (cycles_materials.h build_mode_graph), one per
    // (kind, material). Valid for one (mode class, surface) pair; other
    // settings changes rebuild their graphs in place so meshes stay keyed.
    struct Variant {
        VariantKind kind;
        Material mat;
        ccl::Shader* shader;
        uint64_t gen = 0; // last sync_objects that used it
    };
    std::unordered_map<uint64_t, Variant> variants_;
    std::vector<ccl::Shader*> stale_variants_; // delete once no mesh uses them
    uint64_t variant_gen_ = 0;
    std::optional<std::pair<ModeClass, rs_surface>> variant_key_;
    ModeGraphParams variant_params_;
    float material_bevel_ = 0; // soft-edge radius in the material graphs
    rs_surface synced_surface_ = RS_SURFACE_MATERIAL;
    std::vector<uint32_t> pass_index_; // built by sync_objects
    std::unordered_map<uint32_t, int> pass_id_of_;
    bool pass_index_dirty_ = true;
    ccl::Shader* default_material_ = nullptr; // unknown material ids
    ccl::Shader* clay_shader_ = nullptr;
    ccl::Shader* line_shader_ = nullptr;
    ccl::Shader* background_shader_ = nullptr;
    ccl::Shader* sun_shader_ = nullptr;
    ccl::SunLight* sun_ = nullptr;
    ccl::Object* sun_object_ = nullptr;
    // Toon's camera key light when it is a point (key_light.h): constant
    // falloff, so it lights like the sun at any distance.
    ccl::Shader* key_point_shader_ = nullptr;
    ccl::PointLight* key_point_ = nullptr;
    ccl::Object* key_point_object_ = nullptr;
    struct MatShader {
        Material mat;
        ccl::Shader* shader;
        ccl::Shader* thin = nullptr; // thin-walled variant for open meshes (transmissive only), lazy
    };
    std::unordered_map<uint32_t, MatShader> material_shaders_;
    ccl::Shader* new_material_shader(uint32_t id, const Material& m, bool thin);
    void set_material_graph(ccl::Shader* s, const Material& m, bool thin);
    // Whether a mesh is closed (cached; holds the mesh so its address stays unique).
    bool mesh_closed(const std::shared_ptr<const Mesh>& mesh);
    std::unordered_map<const Mesh*, std::pair<std::shared_ptr<const Mesh>, bool>> closed_cache_;
    struct MeshEntry {
        std::shared_ptr<const Mesh> src; // keeps the key pointer alive
        ccl::Mesh* mesh;
    };
    std::unordered_map<MeshKey, MeshEntry, MeshKeyHash> meshes_;
    struct ObjectEntry {
        ccl::Object* object = nullptr;
        ccl::Mesh* mesh = nullptr;
        ccl::Transform tfm{};
        ccl::float3 color{};
        int pass_id = 0;
        uint32_t visibility = 0;
        uint64_t seen_gen = 0;
    };
    std::unordered_map<uint64_t, ObjectEntry> objects_;
    uint64_t object_gen_ = 0;

    friend class RsOutputDriver;
};

void RsOutputDriver::write_render_tile(const Tile& tile) { backend_->publish(tile, true); }
bool RsOutputDriver::update_render_tile(const Tile& tile) {
    backend_->publish(tile, false);
    return true;
}

// ---- session ---------------------------------------------------------------

bool CyclesBackend::init(std::string* error) {
    const auto t0 = clock_t_::now();
    if (!open_device(error)) return false;
    std::lock_guard<std::mutex> lock(pending_mutex_);
    stats_.warmup_ms = device_info_.type == ccl::DEVICE_CPU ? 0.0 : ms_since(t0);
    return true;
}

// Creates the session on device_info_ and, for GPUs, validates it with a
// warm-up render. Denoiser fallback: GPU OIDN -> CPU OIDN -> no denoising.
bool CyclesBackend::open_device(std::string* error) {
    if (!create_session(error)) return false;
    if (device_info_.type == ccl::DEVICE_CPU) return true;
    if (test_faults().gpu_unusable.load()) {
        if (error) *error = device_name() + ": disabled by test fault injection";
        return false;
    }
    bool denoised = false;
    std::string why;
    if (warm_up(&why, &denoised) && (denoised || denoise_request_ == RS_DENOISE_OFF)) return true;
    if (why.empty()) why = "the denoiser produced no result";
    if (denoise_request_ == RS_DENOISE_OFF) {
        if (error) *error = why;
        return false;
    }
    for (const rs_denoiser_device next : {RS_DENOISE_CPU, RS_DENOISE_OFF}) {
        if (next == RS_DENOISE_CPU && !gpu_denoise()) continue; // CPU OIDN was what failed
        cancel();
        session_.reset();
        const std::string failed_with = denoiser() == RS_DENOISE_GPU ? "GPU denoising" : "CPU denoising";
        denoise_request_ = next;
        if (!create_session(error)) return false;
        std::string err;
        if (warm_up(&err, &denoised) && (denoised || next == RS_DENOISE_OFF)) {
            std::fprintf(stderr, "rhinoscape: %s failed on %s (%s); %s\n", failed_with.c_str(),
                         device_info_.description.c_str(), why.c_str(),
                         next == RS_DENOISE_CPU ? "denoising on the CPU instead" : "denoising disabled");
            return true;
        }
        why = err.empty() ? "the denoiser produced no result" : err;
    }
    if (error) *error = why;
    return false;
}

bool CyclesBackend::create_session(std::string* error) {
    session_params_ = ccl::SessionParams();
    session_params_.device = device_info_;
    session_params_.denoise_device = device_info_; // same device object; OIDN picks GPU or CPU itself
    session_params_.background = false;            // interactive: progressive updates, stays alive
    session_params_.headless = false;
    session_params_.threads = int(threads_);
    session_params_.use_auto_tile = false;
    session_params_.use_resolution_divider = false; // the app does its own preview_scale
    session_params_.pixel_size = 1;
    session_params_.samples = 1;

    ccl::SceneParams scene_params;
    scene_params.shadingsystem = ccl::SHADINGSYSTEM_SVM;
    scene_params.bvh_layout = ccl::BVH_LAYOUT_AUTO; // BVH2 on HIP (HIP RT is not compiled in), Embree on CPU
    scene_params.bvh_type = ccl::BVH_TYPE_DYNAMIC;  // faster rebuilds on edits
    scene_params.background = false;

    // A fresh session has none of our nodes; forget the previous translation.
    synced_once_ = false;
    synced_ao_ = -1;
    synced_pass_mask_ = kPassMaskAll;
    pass_index_.clear();
    pass_id_of_.clear();
    pass_index_dirty_ = true;
    material_shaders_.clear();
    closed_cache_.clear();
    meshes_.clear();
    objects_.clear();
    object_gen_ = 0;
    default_material_ = clay_shader_ = line_shader_ = background_shader_ = sun_shader_ = nullptr;
    sun_ = nullptr;
    sun_object_ = nullptr;
    key_point_shader_ = nullptr;
    key_point_ = nullptr;
    key_point_object_ = nullptr;
    synced_room_.reset();
    ground_object_ = nullptr;
    room_objects_.clear();
    room_geometry_.clear();
    ghost_shader_ = nullptr;
    variants_.clear();
    stale_variants_.clear();
    variant_gen_ = 0;
    variant_key_.reset();
    material_bevel_ = 0;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        session_failed_ = false;
        final_written_ = saw_denoised_ = false;
    }
    {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        pending_geometry_dirty_ = pending_materials_dirty_ = pending_environment_dirty_ = true;
        ++stats_.sessions;
    }

    session_ = std::make_unique<RsSession>(session_params_, scene_params);
    // The session thread is idle until start(), so reading the errors is safe.
    if (session_->device->have_error() || session_->progress.get_error()) {
        if (error)
            *error = "Cycles device '" + device_info_.description + "' failed: " +
                     (session_->device->have_error() ? session_->device->error_message()
                                                     : session_->progress.get_error_message());
        session_.reset();
        return false;
    }
    // Called by Cycles (mostly on the session thread) on status changes, which
    // includes the end of a render that stopped with an error.
    ccl::Progress* progress = &session_->progress;
    progress->set_update_callback([this, progress] { on_progress_update(progress); });
    session_->set_output_driver(std::make_unique<RsOutputDriver>(this));
    {
        const std::lock_guard<ccl::thread_mutex> lock(session_->scene->mutex);
        create_static_nodes();
    }
    return true;
}

void CyclesBackend::on_progress_update(ccl::Progress* progress) {
    // get_error_message() takes the progress lock, so this is synchronised with
    // Progress::set_error on the session thread.
    std::string msg = progress->get_error_message();
    if (msg.empty()) return;
    std::lock_guard<std::mutex> lock(state_mutex_);
    if (!session_failed_) {
        session_failed_ = true;
        if (render_error_.empty()) render_error_ = std::move(msg);
    }
    state_cv_.notify_all();
}

// Renders an empty 16x16 frame at 1 spp with the configured denoiser. Waits
// for the final write (which comes after denoising) or for the session thread
// to stop; reads Cycles' error state only once that thread is idle.
bool CyclesBackend::warm_up(std::string* error, bool* denoised) {
    std::shared_ptr<const SceneSnapshot> saved_scene;
    RenderSettings saved_settings;
    {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        saved_scene = pending_scene_;
        saved_settings = pending_settings_;
        pending_scene_ = std::make_shared<SceneSnapshot>();
        pending_settings_ = RenderSettings();
        pending_settings_.width = pending_settings_.height = 16;
        pending_settings_.max_samples = 1;
        pending_settings_.mode = RS_MODE_CLAY;
        pending_geometry_dirty_ = pending_materials_dirty_ = pending_environment_dirty_ = true;
    }
    start_render([](FrameBuffers&, bool) {});
    const auto deadline = clock_t_::now() + std::chrono::seconds(180);
    {
        std::unique_lock<std::mutex> lock(state_mutex_);
        while (!final_written_ && !session_failed_ && clock_t_::now() < deadline) {
            state_cv_.wait_for(lock, std::chrono::milliseconds(20));
            if (final_written_ || session_failed_) break;
            lock.unlock();
            const bool rendering = session_->thread_rendering(); // false once the thread gave up
            lock.lock();
            if (!rendering) break;
        }
    }
    cancel(); // the session thread is idle from here on
    bool ok, got_denoised, wrote;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        wrote = final_written_;
        ok = final_written_ && !session_failed_;
        got_denoised = saw_denoised_;
        render_error_.clear(); // warm-up failures are reported through `error`
    }
    std::string msg;
    if (session_->device->have_error()) msg = session_->device->error_message();
    else if (session_->progress.get_error()) msg = session_->progress.get_error_message();
    if (!msg.empty()) ok = false;
    {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        pending_scene_ = std::move(saved_scene);
        pending_settings_ = saved_settings;
        pending_geometry_dirty_ = pending_materials_dirty_ = pending_environment_dirty_ = true;
    }
    if (denoised) *denoised = got_denoised;
    if (!ok && error) {
        if (msg.empty()) msg = wrote ? "render failed" : "no frame within 180 s";
        *error = device_name() + ": kernel load / test render failed: " + msg;
    }
    return ok;
}

// The previous render stopped with an error. Cycles device errors are sticky,
// so build a fresh session; if the GPU stays unusable, move to the CPU.
void CyclesBackend::recover_device() {
    cancel();
    session_.reset();
    std::string err;
    if (open_device(&err)) return;
    if (device_info_.type == ccl::DEVICE_CPU) throw DeviceError("Cycles CPU device failed: " + err);
    std::fprintf(stderr, "rhinoscape: %s unusable (%s); falling back to the CPU\n", device_info_.description.c_str(),
                 err.c_str());
    session_.reset();
    device_info_ = cpu_info_;
    if (denoise_request_ == RS_DENOISE_GPU) denoise_request_ = RS_DENOISE_AUTO;
    std::string cpu_err;
    if (!open_device(&cpu_err)) throw DeviceError("no Cycles device works: " + err + "; CPU: " + cpu_err);
}

void CyclesBackend::cancel() {
    {
        // Waits for an in-flight frame callback; afterwards none can start.
        std::lock_guard<std::mutex> lock(publish_mutex_);
        accepting_ = false;
    }
    if (session_ && running_) {
        session_->cancel(true); // quick cancel; returns when the session thread is idle
        session_->wait();
    }
    running_ = false;
}

void CyclesBackend::start(std::function<void(FrameBuffers&, bool)> on_frame) {
    cancel();
    bool failed;
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        failed = session_failed_;
    }
    // The session thread is idle: Cycles' error state is safe to read.
    if (!session_ || failed || session_->device->have_error() || session_->progress.get_error()) recover_device();
    start_render(std::move(on_frame));
}

void CyclesBackend::start_render(std::function<void(FrameBuffers&, bool)> on_frame) {
    cancel();
    const auto t0 = clock_t_::now();
    std::shared_ptr<const SceneSnapshot> scene;
    RenderSettings st;
    bool geo, mat, env;
    {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        scene = pending_scene_;
        st = pending_settings_;
        geo = pending_geometry_dirty_;
        mat = pending_materials_dirty_;
        env = pending_environment_dirty_;
    }
    if (!scene) scene = std::make_shared<SceneSnapshot>();
    const float scale = (st.preview_scale > 0 && st.preview_scale <= 1) ? st.preview_scale : 1.0f;
    const uint32_t W = std::max(1u, uint32_t(std::lround(st.width * scale)));
    const uint32_t H = std::max(1u, uint32_t(std::lround(st.height * scale)));
    {
        const std::lock_guard<ccl::thread_mutex> lock(session_->scene->mutex);
        sync(*scene, st, geo, mat, env);
        sync_camera(scene->camera, W, H);
    }
    {
        std::lock_guard<std::mutex> lock(pending_mutex_);
        // Consumed (sync either completed or threw before this point).
        pending_geometry_dirty_ = pending_materials_dirty_ = pending_environment_dirty_ = false;
        stats_.last_sync_ms = ms_since(t0);
        stats_.objects = uint32_t(objects_.size());
        stats_.meshes = uint32_t(meshes_.size());
        stats_.portals = portal_count_;
    }

    ccl::SessionParams sp = session_params_;
    sp.samples = st.max_samples ? int(std::min<uint32_t>(st.max_samples, ccl::Integrator::MAX_SAMPLES))
                                : ccl::Integrator::MAX_SAMPLES;
    ccl::BufferParams bp;
    bp.width = bp.full_width = int(W);
    bp.height = bp.full_height = int(H);
    {
        std::lock_guard<std::mutex> lock(state_mutex_);
        final_written_ = saw_denoised_ = false;
        render_error_.clear();
    }
    {
        std::lock_guard<std::mutex> lock(publish_mutex_);
        on_frame_ = std::move(on_frame);
        accepting_ = true;
        last_published_samples_ = -1;
        last_published_denoised_ = false;
        frame_w_ = W;
        frame_h_ = H;
        frame_denoise_ = denoise_request_ != RS_DENOISE_OFF && mode_denoises(mode_class(st.mode));
        frame_pass_mask_ = synced_pass_mask_;
        frame_ground_ = {};
        if (st.transparent && synced_room_ && synced_room_->has_ground) {
            const auto& g = synced_room_->ground_xyzw;
            frame_ground_ = {true, mode_class(st.mode) == ModeClass::Ao, g[0], g[1], g[2], g[3]};
        }
        if (pass_index_dirty_) {
            publish_pass_index_ = pass_index_;
            if (visible_ground_) publish_pass_index_.push_back(0);
            pass_index_dirty_ = false;
        }
    }
    session_->progress.reset();
    session_->reset(sp, bp);
    running_ = true;
    session_->start();
}

// ---- frame readback (Cycles session thread) --------------------------------

void CyclesBackend::publish(const ccl::OutputDriver::Tile& tile, bool final_write) {
    // Nothing may escape into Cycles' session thread: a failure here (e.g.
    // out of memory for the frame buffers) stops the render with an error.
    try {
        publish_frame(tile);
    } catch (const std::bad_alloc&) {
        fail_render("out of memory while reading back the frame");
    } catch (const std::exception& e) {
        fail_render(std::string("frame readback failed: ") + e.what());
    } catch (...) {
        fail_render("frame readback failed");
    }
    if (final_write) {
        std::lock_guard<std::mutex> lock(state_mutex_);
        final_written_ = true;
        state_cv_.notify_all();
    }
}

void CyclesBackend::fail_render(const std::string& message) {
    try {
        {
            std::lock_guard<std::mutex> lock(publish_mutex_);
            accepting_ = false; // no further frames from this render
        }
        {
            std::lock_guard<std::mutex> lock(state_mutex_);
            session_failed_ = true;
            if (render_error_.empty()) render_error_ = message;
            state_cv_.notify_all();
        }
        session_->progress.set_error(message); // stops the render loop
    } catch (...) {
    }
}

void CyclesBackend::publish_frame(const ccl::OutputDriver::Tile& tile) {
    std::lock_guard<std::mutex> lock(publish_mutex_);
    if (!accepting_ || !on_frame_) return;
    TestFaults& faults = test_faults();
    if (faults.alloc_failures.load() > 0 && faults.alloc_failures.fetch_sub(1) > 0) throw std::bad_alloc();
    if (faults.device_errors.load() > 0 && faults.device_errors.fetch_sub(1) > 0) {
        // Same path as a real device failure: Cycles' loop sees the device
        // error after this batch and stops with it.
        session_->device->set_error("injected device error (test)");
        accepting_ = false;
        return;
    }
    const int samples = session_->rendered_samples();
    const bool denoised = frame_denoise_ && session_->has_denoised_result() && !faults.suppress_denoise.load();
    if (samples <= 0) return;
    // The final write repeats the last update, unless denoising happened in between.
    if (samples == last_published_samples_ && denoised == last_published_denoised_) return;
    const uint32_t W = frame_w_, H = frame_h_;
    if (tile.offset.x != 0 || tile.offset.y != 0 || uint32_t(tile.size.x) != W || uint32_t(tile.size.y) != H)
        return; // a stale tile from before a reset, or a partial tile (auto-tiling is off)
    const size_t n = size_t(W) * H;
    const uint32_t mask = frame_pass_mask_;
    FrameBuffers& fb = fb_;
    fb.width = W;
    fb.height = H;
    fb.samples = uint32_t(samples);
    fb.denoised = denoised;
    fb.color.resize(n * 4);
    tmp_.resize(n * 4);

    // Cycles buffers are bottom row first; FrameBuffers are top row first.
    auto src_row = [&](uint32_t y) { return size_t(H - 1 - y) * W; };
    auto read = [&](const char* name, int ch) { return tile.get_pass_pixels(name, ch, tmp_.data()); };
    const float* tmp = tmp_.data();

    if (!read(denoised ? kPassDenoised : kPassCombined, 4)) return;
    parallel_for(H, [&](uint32_t y) {
        std::memcpy(&fb.color[size_t(y) * W * 4], &tmp[src_row(y) * 4], size_t(W) * 4 * sizeof(float));
    }, 0, 32);

    // Object id first: it marks background pixels for the other passes.
    // Pass ids are compact (1..N, exact in float); map them back to object_index.
    float* oid_out = nullptr;
    if (mask & kPassBitObjectId) {
        fb.object_id.resize(n);
        oid_out = fb.object_id.data();
        const std::vector<uint32_t>& index_of = publish_pass_index_;
        const size_t id_count = index_of.size();
        const uint32_t* id_lut = index_of.data();
        if (read(kPassObjectId, 1)) {
            parallel_for(H, [&](uint32_t y) {
                const float* src = tmp + src_row(y);
                float* dst = oid_out + size_t(y) * W;
                for (uint32_t x = 0; x < W; ++x) {
                    const float v = src[x];
                    const size_t k = v >= 0.5f ? size_t(v + 0.5f) : 0u;
                    dst[x] = (k >= 1u && k <= id_count) ? float(id_lut[k - 1u]) : -1.0f;
                }
            }, 0, 32);
        } else {
            std::fill(fb.object_id.begin(), fb.object_id.end(), -1.0f);
        }
    } else {
        fb.object_id.clear();
    }
    if (frame_ground_.on && oid_out) apply_ground_matte(fb);

    if (mask & kPassBitPosition) {
        fb.depth.resize(n);
        if (read(kPassPosition, 3)) {
            const ccl::float3 eye = ccl::make_float3(cam_tfm_.x.w, cam_tfm_.y.w, cam_tfm_.z.w);
            const ccl::float3 fwd = ccl::make_float3(cam_tfm_.x.z, cam_tfm_.y.z, cam_tfm_.z.z);
            const bool ortho = cam_ortho_;
            float* depth_out = fb.depth.data();
            parallel_for(H, [&](uint32_t y) {
                const size_t row = size_t(y) * W;
                const float* src = tmp + src_row(y) * 3;
                const float* oid = oid_out ? oid_out + row : nullptr;
                float* dst = depth_out + row;
                for (uint32_t x = 0; x < W; ++x) {
                    if (oid && oid[x] < 0.0f) {
                        dst[x] = INFINITY;
                        continue;
                    }
                    const float* p = src + size_t(x) * 3;
                    const ccl::float3 d = ccl::make_float3(p[0], p[1], p[2]) - eye;
                    dst[x] = ortho ? std::fabs(ccl::dot(d, fwd)) : ccl::len(d);
                }
            }, 0, 32);
        } else {
            std::fill(fb.depth.begin(), fb.depth.end(), INFINITY);
        }
    } else {
        fb.depth.clear();
    }

    if (mask & kPassBitNormal) {
        fb.normal.resize(n * 4);
        float* norm_out = fb.normal.data();
        if (read(kPassNormal, 3)) {
            parallel_for(H, [&](uint32_t y) {
                const size_t row = size_t(y) * W;
                const float* src = tmp + src_row(y) * 3;
                const float* oid = oid_out ? oid_out + row : nullptr;
                float* dst = norm_out + row * 4;
                for (uint32_t x = 0; x < W; ++x) {
                    float* o = dst + size_t(x) * 4;
                    if (oid && oid[x] < 0.0f) {
                        o[0] = o[1] = o[2] = 0.0f;
                        o[3] = 1.0f;
                        continue;
                    }
                    const float* p = src + size_t(x) * 3;
                    const float l2 = p[0] * p[0] + p[1] * p[1] + p[2] * p[2];
                    if (!(l2 > 1e-24f)) {
                        o[0] = o[1] = o[2] = 0.0f;
                    } else {
                        const float inv_l = 1.0f / std::sqrt(l2);
                        o[0] = p[0] * inv_l;
                        o[1] = p[1] * inv_l;
                        o[2] = p[2] * inv_l;
                    }
                    o[3] = 1.0f;
                }
            }, 0, 32);
        } else {
            for (size_t i = 0; i < n; ++i)
                norm_out[i * 4] = norm_out[i * 4 + 1] = norm_out[i * 4 + 2] = 0, norm_out[i * 4 + 3] = 1;
        }
    } else {
        fb.normal.clear();
    }

    if (mask & kPassBitAlbedo) {
        fb.albedo.resize(n * 4);
        float* alb_out = fb.albedo.data();
        if (read(kAovAlbedo, 4)) {
            parallel_for(H, [&](uint32_t y) {
                const size_t row = size_t(y) * W;
                const float* src = tmp + src_row(y) * 4;
                const float* oid = oid_out ? oid_out + row : nullptr;
                float* dst = alb_out + row * 4;
                for (uint32_t x = 0; x < W; ++x) {
                    float* o = dst + size_t(x) * 4;
                    if (oid && oid[x] < 0.0f) {
                        o[0] = o[1] = o[2] = 0.0f;
                    } else {
                        const float* p = src + size_t(x) * 4;
                        o[0] = p[0];
                        o[1] = p[1];
                        o[2] = p[2];
                    }
                    o[3] = 1.0f;
                }
            }, 0, 32);
        } else {
            for (size_t i = 0; i < n; ++i)
                alb_out[i * 4] = alb_out[i * 4 + 1] = alb_out[i * 4 + 2] = 0, alb_out[i * 4 + 3] = 1;
        }
    } else {
        fb.albedo.clear();
    }

    if (mask & kPassBitAo) {
        fb.ao.resize(n);
        if (read(kPassAo, 3)) {
            float* ao_out = fb.ao.data();
            parallel_for(H, [&](uint32_t y) {
                const size_t row = size_t(y) * W;
                const float* src = tmp + src_row(y) * 3;
                const float* oid = oid_out ? oid_out + row : nullptr;
                float* dst = ao_out + row;
                for (uint32_t x = 0; x < W; ++x) {
                    if (oid && oid[x] < 0.0f) {
                        dst[x] = 1.0f;
                        continue;
                    }
                    const float* p = src + size_t(x) * 3;
                    dst[x] = std::clamp((p[0] + p[1] + p[2]) * (1.0f / 3.0f), 0.0f, 1.0f);
                }
            }, 0, 32);
        } else {
            std::fill(fb.ao.begin(), fb.ao.end(), 1.0f);
        }
    } else {
        fb.ao.clear();
    }

    fb.transmit.clear();
    if ((mask & kPassBitTransmit) && read(kPassTransmit, 3)) {
        fb.transmit.resize(n * 3);
        parallel_for(H, [&](uint32_t y) {
            std::memcpy(&fb.transmit[size_t(y) * W * 3], &tmp[src_row(y) * 3], size_t(W) * 3 * sizeof(float));
        }, 0, 32);
    }

    last_published_samples_ = samples;
    last_published_denoised_ = denoised;
    if (denoised) {
        std::lock_guard<std::mutex> state_lock(state_mutex_);
        saw_denoised_ = true;
    }
    on_frame_(fb, true); // zero-copy swap with session; exceptions fail the render, see publish()
}

// The generated ground's shadow over a transparent film (ground_matte.h):
// fade it out with distance from the model on the ground plane, then (AO)
// smooth the sampled occlusion the denoiser leaves in alpha. Shadow-only
// pixels are black (premultiplied), so scaling or replacing alpha is exact.
void CyclesBackend::apply_ground_matte(FrameBuffers& fb) const {
    const GroundMatte g = frame_ground_;
    const uint32_t W = fb.width, H = fb.height;
    const ccl::Transform& t = cam_tfm_;
    const ccl::float3 right = ccl::make_float3(t.x.x, t.y.x, t.z.x), up = ccl::make_float3(t.x.y, t.y.y, t.z.y);
    const ccl::float3 fwd = ccl::make_float3(t.x.z, t.y.z, t.z.z), eye = ccl::make_float3(t.x.w, t.y.w, t.z.w);
    const auto [l, r, b, top] = cam_view_;
    const float k = cam_scale_;
    const bool ortho = cam_ortho_;
    parallel_for(H, [&](uint32_t y) {
        const float vy = top - (float(y) + 0.5f) / float(H) * (top - b);
        for (uint32_t x = 0; x < W; ++x) {
            const size_t i = size_t(y) * W + x;
            float* c = &fb.color[i * 4];
            if (!ground::shadow_only(c, fb.object_id[i]) || c[3] <= 0.0f) continue;
            const float vx = l + (float(x) + 0.5f) / float(W) * (r - l);
            const ccl::float3 o = ortho ? eye + right * vx + up * vy : eye;
            const ccl::float3 d = ortho ? fwd : fwd + (right * vx + up * vy) * k;
            if (std::fabs(d.z) < 1e-12f) continue;
            const float s = (g.z - o.z) / d.z;
            if (!(s > 0.0f)) continue;
            const float f = ground::shadow_fade(std::hypot(o.x + d.x * s - g.cx, o.y + d.y * s - g.cy), g.half);
            if (f < 1.0f) c[0] *= f, c[1] *= f, c[2] *= f, c[3] *= f;
        }
    }, 0, 32);
    if (g.smooth) ground::smooth_shadow_alpha(fb, ground::smoothing_radius(fb.samples));
}

// ---- scene translation -----------------------------------------------------

ccl::Shader* CyclesBackend::new_shader(const char* name, std::unique_ptr<ccl::ShaderGraph> graph) {
    ccl::Scene* scene = session_->scene.get();
    ccl::Shader* s = scene->create_node<ccl::Shader>();
    s->name = name;
    s->set_graph(std::move(graph));
    s->tag_update(scene);
    return s;
}

// Principled BSDF with textures, bump and displacement: cycles_materials.cpp.
std::unique_ptr<ccl::ShaderGraph> CyclesBackend::material_graph(const Material& m) const {
    return build_material_graph(m, GraphOptions{kAovAlbedo, false, material_bevel_});
}

void CyclesBackend::set_material_graph(ccl::Shader* s, const Material& m, bool thin) {
    s->set_graph(build_material_graph(m, GraphOptions{kAovAlbedo, thin, material_bevel_}));
    s->set_displacement_method(m.displacement_method == RS_DISPLACE_TRUE && has_displacement(m) ? ccl::DISPLACE_BOTH
                                                                                                : ccl::DISPLACE_BUMP);
    s->tag_update(session_->scene.get());
}

ccl::Shader* CyclesBackend::new_material_shader(uint32_t id, const Material& m, bool thin) {
    ccl::Shader* s = session_->scene->create_node<ccl::Shader>();
    s->name = ccl::ustring("rs_mat_" + std::to_string(id) + (thin ? "_thin" : ""));
    set_material_graph(s, m, thin);
    return s;
}

// ---- API 0.7 mode shaders --------------------------------------------------

ModeGraphParams CyclesBackend::mode_params(ModeClass mode, const RenderSettings& st) const {
    ModeGraphParams p;
    switch (mode) {
    case ModeClass::Ao: p.shading = ModeShading::Ao; break;
    case ModeClass::Toon: p.shading = ModeShading::Toon; break;
    case ModeClass::Xray: p.shading = ModeShading::Xray; break;
    case ModeClass::Resin: p.shading = ModeShading::Resin; break;
    default: p.shading = ModeShading::PhotoOverride; break;
    }
    p.surface = st.surface;
    p.clay = st.clay_color == std::array<float, 3>{0, 0, 0} ? default_clay(mode) : st.clay_color;
    p.ao_distance = st.ao_distance > 0 ? st.ao_distance : 1.0f;
    p.ao_strength = std::clamp(st.ao_strength > 0 ? st.ao_strength : 1.0f, 0.25f, 4.0f);
    // Occlusion rays per shading point and sample: 512 rays per pixel at 128
    // samples; the denoiser (with real guides, see build_mode_graph) does the rest.
    p.ao_samples = 4;
    p.bands = std::clamp(st.toon_bands ? st.toon_bands : 3u, 2u, 5u);
    p.bevel_radius = (mode == ModeClass::Photo || mode == ModeClass::Resin) && st.soft_edges
                         ? std::clamp(st.edge_radius, 1e-5f, 0.1f)
                         : 0.0f;
    p.resin_opacity = mode == ModeClass::Resin ? std::clamp(st.resin_opacity, 0.0f, 1.0f) : 1.0f;
    const ccl::float3 bg = mode_background(mode);
    p.ground = {bg.x, bg.y, bg.z};
    p.ground_cutout = mode == ModeClass::Ao && st.transparent;
    // Only the fields the graphs of this shading use, so unrelated settings
    // changes do not rebuild them.
    if (p.shading != ModeShading::Ao) p.ao_distance = 1, p.ao_strength = 1, p.ground_cutout = false;
    if (p.shading != ModeShading::Toon) p.bands = 3;
    // The material or layer colour laid over the clay colour (AO, Toon).
    const bool fades = (p.shading == ModeShading::Ao || p.shading == ModeShading::Toon) &&
                       (p.surface == RS_SURFACE_MATERIAL || p.surface == RS_SURFACE_LAYER);
    p.color_amount = fades ? std::clamp(st.color_amount, 0.0f, 1.0f) : 1.0f;
    return p;
}

// The (kind, material) shader of the current mode class and surface; builds it
// on first use, rebuilds its graph when the material changed.
ccl::Shader* CyclesBackend::variant_shader(VariantKind kind, uint32_t id, bool unknown, const Material& m) {
    const uint64_t key = (uint64_t(kind) << 33) | (uint64_t(unknown) << 32) | id;
    auto it = variants_.find(key);
    if (it == variants_.end()) {
        ccl::Shader* sh = session_->scene->create_node<ccl::Shader>();
        sh->name = ccl::ustring("rs_mode_" + std::to_string(uint32_t(kind)) + "_" + (unknown ? std::string("default") : std::to_string(id)));
        it = variants_.emplace(key, Variant{kind, m, sh}).first;
        sh->set_graph(build_mode_graph(m, kind, variant_params_, kAovAlbedo));
        if (variant_params_.shading != ModeShading::PhotoOverride)
            sh->set_emission_sampling_method(ccl::EMISSION_SAMPLING_NONE); // unlit: never a light
        sh->tag_update(session_->scene.get());
    } else if (!(it->second.mat == m)) {
        it->second.mat = m;
        it->second.shader->set_graph(build_mode_graph(m, kind, variant_params_, kAovAlbedo));
        it->second.shader->tag_update(session_->scene.get());
    }
    it->second.gen = variant_gen_;
    return it->second.shader;
}

// Before sync_objects: a new mode class or surface starts a new set of variant
// shaders (the old ones are deleted at the end of sync, once no mesh or ground
// uses them); other settings rebuild the existing graphs in place.
void CyclesBackend::sync_variants(ModeClass mode, const RenderSettings& st) {
    const ModeGraphParams p = mode_params(mode, st);
    const std::pair<ModeClass, rs_surface> key{mode, st.surface};
    if (!variant_key_ || *variant_key_ != key) {
        for (auto& [k, v] : variants_) stale_variants_.push_back(v.shader);
        variants_.clear();
        variant_key_ = key;
        variant_params_ = p;
        return;
    }
    if (p == variant_params_) return;
    variant_params_ = p;
    for (auto& [k, v] : variants_) {
        v.shader->set_graph(build_mode_graph(v.mat, v.kind, p, kAovAlbedo));
        v.shader->tag_update(session_->scene.get());
    }
}

bool CyclesBackend::mesh_closed(const std::shared_ptr<const Mesh>& mesh) {
    auto it = closed_cache_.find(mesh.get());
    if (it == closed_cache_.end()) it = closed_cache_.emplace(mesh.get(), std::make_pair(mesh, mesh_is_closed(*mesh))).first;
    return it->second.second;
}

std::unique_ptr<ccl::ShaderGraph> CyclesBackend::clay_graph() const {
    auto g = std::make_unique<ccl::ShaderGraph>();
    auto* d = g->create_node<ccl::DiffuseBsdfNode>();
    d->set_color(ccl::make_float3(0.8f, 0.8f, 0.8f));
    g->connect(d->output("BSDF"), g->output()->input("Surface"));
    auto* aov = g->create_node<ccl::OutputAOVNode>();
    aov->set_name(ccl::ustring(kAovAlbedo));
    aov->set_color(ccl::make_float3(0.8f, 0.8f, 0.8f));
    return g;
}

// Flat layer colour (object colour) times ambient occlusion, unlit.
std::unique_ptr<ccl::ShaderGraph> CyclesBackend::line_graph(float ao_distance) const {
    auto g = std::make_unique<ccl::ShaderGraph>();
    auto* info = g->create_node<ccl::ObjectInfoNode>();
    auto* ao = g->create_node<ccl::AmbientOcclusionNode>();
    ao->set_distance(ao_distance);
    ao->set_samples(2);
    auto* em = g->create_node<ccl::EmissionNode>();
    em->set_strength(1.0f);
    g->connect(info->output("Color"), ao->input("Color"));
    g->connect(ao->output("Color"), em->input("Color"));
    g->connect(em->output("Emission"), g->output()->input("Surface"));
    auto* aov = g->create_node<ccl::OutputAOVNode>();
    aov->set_name(ccl::ustring(kAovAlbedo));
    g->connect(info->output("Color"), aov->input("Color"));
    return g;
}

void CyclesBackend::create_static_nodes() {
    ccl::Scene* scene = session_->scene.get();

    // Film passes. The denoised combined pass falls back to the noisy one
    // until a denoised result exists.
    auto add_pass = [&](ccl::PassType type, const char* name, ccl::PassMode mode = ccl::PassMode::NOISY) {
        ccl::Pass* p = scene->create_node<ccl::Pass>();
        p->set_type(type);
        p->set_name(ccl::ustring(name));
        p->set_mode(mode);
    };
    add_pass(ccl::PASS_COMBINED, kPassCombined);
    if (denoise_request_ != RS_DENOISE_OFF) add_pass(ccl::PASS_COMBINED, kPassDenoised, ccl::PassMode::DENOISED);
    add_pass(ccl::PASS_POSITION, kPassPosition);
    add_pass(ccl::PASS_NORMAL, kPassNormal);
    add_pass(ccl::PASS_OBJECT_ID, kPassObjectId);
    add_pass(ccl::PASS_AO, kPassAo);
    add_pass(ccl::PASS_AOV_COLOR, kAovAlbedo);
    scene->film->set_exposure(1.0f);

    // Default material for unknown ids: grey 0.8, roughness 0.5 (core.h).
    default_material_ = new_shader("rs_default", material_graph(Material{}));
    ghost_shader_ = new_shader("rs_ghost", material_graph(ghost_material()));
    clay_shader_ = new_shader("rs_clay", clay_graph());
    line_shader_ = new_shader("rs_line", line_graph(1.0f));
    // Unlit: never sample its emission as light (it lights nothing, and a mesh
    // light per object costs light-tree builds and shadow rays).
    line_shader_->set_emission_sampling_method(ccl::EMISSION_SAMPLING_NONE);

    background_shader_ = new_shader("rs_world", std::make_unique<ccl::ShaderGraph>());
    scene->background->set_shader(background_shader_);
    scene->background->set_transparent(false);

    // Sun: a distant light whose object -Z is the light direction.
    {
        auto g = std::make_unique<ccl::ShaderGraph>();
        auto* em = g->create_node<ccl::EmissionNode>();
        em->set_color(ccl::make_float3(1, 1, 1));
        em->set_strength(1.0f);
        g->connect(em->output("Emission"), g->output()->input("Surface"));
        sun_shader_ = new_shader("rs_sun", std::move(g));
        sun_ = scene->create_node<ccl::SunLight>();
        ccl::array<ccl::Node*> used;
        used.push_back_slow(sun_shader_);
        sun_->set_used_shaders(used);
        sun_->set_strength(ccl::zero_float3());
        sun_->set_use_mis(true);
        sun_->set_cast_shadow(true);
        sun_object_ = scene->create_node<ccl::Object>();
        sun_object_->set_geometry(sun_);
        sun_object_->set_visibility(ccl::PATH_RAY_VISIBILITY_ALL & ~ccl::PATH_RAY_VISIBILITY_CAMERA);
        sun_object_->set_tfm(frame_z(ccl::make_float3(0, 0, 1)));
        // Every light also lights the shadow catcher's unshadowed reference
        // (Cycles leaves a light out of it unless its object is flagged), else
        // the ground's shadow ratio is >= 1 everywhere and no shadow reaches
        // alpha. Lights are never catchers themselves (Scene::has_shadow_catcher).
        sun_object_->set_is_shadow_catcher(true);
    }
    // Toon key point light: emission times the squared distance (Light Falloff
    // "Constant"), so its irradiance does not fall off. Off until Toon uses it.
    {
        auto g = std::make_unique<ccl::ShaderGraph>();
        auto* fo = g->create_node<ccl::LightFalloffNode>();
        fo->set_strength(1.0f);
        fo->set_smooth(0.0f);
        auto* em = g->create_node<ccl::EmissionNode>();
        em->set_color(ccl::make_float3(1, 1, 1));
        g->connect(fo->output("Constant"), em->input("Strength"));
        g->connect(em->output("Emission"), g->output()->input("Surface"));
        key_point_shader_ = new_shader("rs_key_point", std::move(g));
        key_point_ = scene->create_node<ccl::PointLight>();
        ccl::array<ccl::Node*> used;
        used.push_back_slow(key_point_shader_);
        key_point_->set_used_shaders(used);
        key_point_->set_strength(ccl::zero_float3());
        key_point_->set_radius(0.0f);
        key_point_->set_normalize(false);
        key_point_->set_use_mis(false); // a point: never hit by BSDF rays
        key_point_->set_cast_shadow(true);
        key_point_object_ = scene->create_node<ccl::Object>();
        key_point_object_->set_geometry(key_point_);
        key_point_object_->set_visibility(ccl::PATH_RAY_VISIBILITY_ALL & ~ccl::PATH_RAY_VISIBILITY_CAMERA);
        key_point_object_->set_tfm(ccl::transform_identity());
        key_point_object_->set_is_shadow_catcher(true);
    }
    // Background light: importance sampling of sky / HDRI (Cycles enables it
    // only when the background varies spatially).
    {
        auto* bl = scene->create_node<ccl::BackgroundLight>();
        ccl::array<ccl::Node*> used;
        used.push_back_slow(background_shader_);
        bl->set_used_shaders(used);
        bl->set_use_mis(true);
        bl->set_map_resolution(1024);
        auto* ob = scene->create_node<ccl::Object>();
        ob->set_geometry(bl);
        ob->set_tfm(ccl::transform_identity());
        ob->set_is_shadow_catcher(true);
    }
}

void CyclesBackend::sync_passes(uint32_t mask) {
    if (mask == synced_pass_mask_) return;
    ccl::Scene* scene = session_->scene.get();
    std::set<ccl::Pass*> dead;
    for (ccl::Pass* p : scene->passes) {
        const ccl::ustring name = p->get_name();
        // The albedo AOV pass stays (created in create_static_nodes; the mask
        // only decides whether it is read back). Compiled shaders write it at
        // the offset Cycles last gave it, and Cycles keeps that offset when the
        // pass goes, so those writes would land in whatever pass takes its
        // place (in a Photo preview: the shadow catcher's, the ground came
        // out opaque).
        if (name == kPassPosition || name == kPassNormal || name == kPassObjectId || name == kPassAo ||
            name == kPassTransmit)
            dead.insert(p);
    }
    if (!dead.empty()) scene->delete_nodes(dead);
    auto add_pass = [&](ccl::PassType type, const char* name) {
        ccl::Pass* p = scene->create_node<ccl::Pass>();
        p->set_type(type);
        p->set_name(ccl::ustring(name));
        p->set_mode(ccl::PassMode::NOISY);
    };
    if (mask & kPassBitPosition) add_pass(ccl::PASS_POSITION, kPassPosition);
    if (mask & kPassBitNormal) add_pass(ccl::PASS_NORMAL, kPassNormal);
    if (mask & kPassBitObjectId) add_pass(ccl::PASS_OBJECT_ID, kPassObjectId);
    if (mask & kPassBitAo) add_pass(ccl::PASS_AO, kPassAo);
    if (mask & kPassBitTransmit) add_pass(ccl::PASS_BACKGROUND, kPassTransmit);
    synced_pass_mask_ = mask;
}

void CyclesBackend::sync_integrator(ModeClass mode, const RenderSettings& st) {
    ccl::Integrator* it = session_->scene->integrator;
    switch (mode) {
    case ModeClass::Photo:
        if (st.motion) {
            it->set_max_bounce(6);
            it->set_max_diffuse_bounce(3);
            it->set_max_glossy_bounce(2);
            it->set_max_transmission_bounce(4);
            it->set_transparent_max_bounce(6);
        } else {
            it->set_max_bounce(12);
            it->set_max_diffuse_bounce(8);
            it->set_max_glossy_bounce(4);
            it->set_max_transmission_bounce(8);
            it->set_transparent_max_bounce(8);
        }
        break;
    case ModeClass::Resin:
        // Photo's light through many resin layers: every wall is a transparent
        // layer, so a room seen through a house takes a few dozen.
        if (st.motion) {
            it->set_max_bounce(6);
            it->set_max_diffuse_bounce(3);
            it->set_max_glossy_bounce(2);
            it->set_max_transmission_bounce(4);
            it->set_transparent_max_bounce(24);
        } else {
            it->set_max_bounce(12);
            it->set_max_diffuse_bounce(6);
            it->set_max_glossy_bounce(4);
            it->set_max_transmission_bounce(8);
            it->set_transparent_max_bounce(32);
        }
        break;
    case ModeClass::Clay:
        if (st.motion) {
            it->set_max_bounce(2);
            it->set_max_diffuse_bounce(2);
            it->set_max_glossy_bounce(1);
            it->set_max_transmission_bounce(2);
            it->set_transparent_max_bounce(4);
        } else {
            it->set_max_bounce(4);
            it->set_max_diffuse_bounce(3);
            it->set_max_glossy_bounce(2);
            it->set_max_transmission_bounce(2);
            it->set_transparent_max_bounce(4);
        }
        break;
    case ModeClass::Line: // unlit emission; only the AO node traces extra rays
        it->set_max_bounce(0);
        it->set_max_diffuse_bounce(0);
        it->set_max_glossy_bounce(0);
        it->set_max_transmission_bounce(0);
        it->set_transparent_max_bounce(4);
        break;
    case ModeClass::Ao:   // unlit emission x AO node rays
    case ModeClass::Toon: // direct light from the key sun only, no bounce light
    case ModeClass::Xray: // emission on transparent shells
        it->set_max_bounce(0);
        it->set_max_diffuse_bounce(0);
        it->set_max_glossy_bounce(0);
        it->set_max_transmission_bounce(0);
        // Glass and cut-outs are transparent closures: enough layers to see
        // through windows into lit rooms, and for x-ray through a whole building.
        it->set_transparent_max_bounce(mode == ModeClass::Xray ? (st.motion ? 48 : 96) : (st.motion ? 12 : 24));
        break;
    }
    // Stylised modes: no Russian roulette on transparent layers (it would add
    // noise to otherwise deterministic shading); the defaults elsewhere.
    // Resin: none on the first layers either, where the picture is made; deeper
    // ones may end early.
    it->set_transparent_min_bounce(stylised(mode)           ? it->get_transparent_max_bounce()
                                   : mode == ModeClass::Resin ? (st.motion ? 8 : 16)
                                                              : 0);
    it->set_max_volume_bounce(0);
    it->set_caustics_reflective(false);
    it->set_caustics_refractive(false);
    it->set_filter_glossy(1.0f);
    it->set_sample_clamp_direct(0.0f);
    it->set_sample_clamp_indirect(10.0f);
    it->set_use_adaptive_sampling(false); // fixed sample counts per progressive step
    it->set_seed(0);
    it->set_ao_distance(st.ao_distance > 0 ? st.ao_distance : 1.0f); // AO pass ray length

    const bool denoise = denoise_request_ != RS_DENOISE_OFF;
    it->set_use_denoise(denoise);
    if (denoise) {
        it->set_denoiser_type(ccl::DENOISER_OPENIMAGEDENOISE);
        it->set_denoise_use_gpu(denoise_request_ != RS_DENOISE_CPU);
        // Modes that skip denoising (mode_denoises) postpone it to the last
        // sample (Cycles always denoises that one) and publish the noisy pass.
        // Switching use_denoise off and on again instead leaves this Cycles
        // build with a black denoised pass on the next denoised render.
        it->set_denoise_start_sample(mode_denoises(mode) ? 1 : ccl::Integrator::MAX_SAMPLES);
        it->set_denoiser_passes(ccl::DENOISER_PASS_ALBEDO | ccl::DENOISER_PASS_NORMAL);
        // docs/m0.md: settled previews use prefilter FAST, quality BALANCED.
        // Continuous camera motion uses fast OIDN for lower frame latency.
        it->set_denoiser_prefilter(st.motion ? ccl::DENOISER_PREFILTER_NONE : ccl::DENOISER_PREFILTER_FAST);
        it->set_denoiser_quality(st.motion ? ccl::DENOISER_QUALITY_FAST : ccl::DENOISER_QUALITY_BALANCED);
    }
}

void CyclesBackend::sync_camera(const Camera& c, uint32_t W, uint32_t H) {
    ccl::Camera* cam = session_->scene->camera;
    const ccl::float3 eye = f3(c.eye);
    ccl::float3 f = f3(c.target) - eye;
    if (!(ccl::len(f) > 1e-20f)) f = ccl::make_float3(0, 1, 0);
    f = ccl::normalize(f);
    ccl::float3 r = ccl::cross(f, f3(c.up));
    if (!(ccl::len(r) > 1e-12f)) r = ccl::cross(f, std::fabs(f.z) < 0.99f ? ccl::make_float3(0, 0, 1) : ccl::make_float3(0, 1, 0));
    r = ccl::normalize(r);
    const ccl::float3 u = ccl::cross(r, f);
    // Cycles camera space: +X right, +Y up, +Z forward (columns of camera-to-world).
    ccl::Transform t;
    t.x = ccl::make_float4(r.x, u.x, f.x, eye.x);
    t.y = ccl::make_float4(r.y, u.y, f.y, eye.y);
    t.z = ccl::make_float4(r.z, u.z, f.z, eye.z);
    cam->set_matrix(t);

    const bool ortho = c.projection == RS_PROJ_PARALLEL;
    const float aspect = float(W) / float(H);
    const float sx = float(c.lens_shift[0]), sy = float(c.lens_shift[1]);
    cam->set_full_width(int(W));
    cam->set_full_height(int(H));
    if (ortho) {
        // Orthographic viewplane is in world units; shift in frame heights.
        const float h = float(c.ortho_height > 0 ? c.ortho_height : 1.0);
        cam->set_camera_type(ccl::CAMERA_ORTHOGRAPHIC);
        cam->set_viewplane_left((-0.5f * aspect + sx) * h);
        cam->set_viewplane_right((0.5f * aspect + sx) * h);
        cam->set_viewplane_bottom((-0.5f + sy) * h);
        cam->set_viewplane_top((0.5f + sy) * h);
    } else {
        // Perspective viewplane spans [-1, 1] vertically at tan(fov/2): one frame
        // height = 2 viewplane units, hence 2 * shift.
        cam->set_camera_type(ccl::CAMERA_PERSPECTIVE);
        cam->set_fov(float(std::clamp(c.fov_y_deg, 0.01, 179.0) * kPi / 180.0));
        cam->set_viewplane_left(-aspect + 2.0f * sx);
        cam->set_viewplane_right(aspect + 2.0f * sx);
        cam->set_viewplane_bottom(-1.0f + 2.0f * sy);
        cam->set_viewplane_top(1.0f + 2.0f * sy);
    }
    cam->set_nearclip(float(std::max(1e-5, c.near_clip)));
    cam->set_farclip(float(c.far_clip > c.near_clip && c.far_clip < 1e30 ? c.far_clip : 1e30));
    // Cancellation can land after Camera::update clears its modified bits
    // but before Scene copies the constants to the device. A second Rhino
    // update may round to identical float sockets. Force Scene::need_update()
    // to run even then, or the next revision can show the previous view.
    cam->tag_modified();
    cam->need_flags_update = true;
    cam->need_device_update = true;

    std::lock_guard<std::mutex> lock(publish_mutex_);
    cam_tfm_ = t;
    cam_ortho_ = ortho;
    cam_view_ = {cam->get_viewplane_left(), cam->get_viewplane_right(), cam->get_viewplane_bottom(),
                 cam->get_viewplane_top()};
    cam_scale_ = ortho ? 1.0f : std::tan(0.5f * cam->get_fov());
}

void CyclesBackend::sync_environment(const Environment& e, ModeClass mode, bool transmit_pass) {
    ccl::Scene* scene = session_->scene.get();
    auto g = std::make_unique<ccl::ShaderGraph>();
    auto* bgn = g->create_node<ccl::BackgroundNode>();
    if (transmit_pass) {
        // The transmit pass (transmit_pass_mask): the camera, also through
        // transparent layers, sees white, so the background pass holds the
        // throughput of those layers. Every other ray sees the environment,
        // and the film is transparent, so the picture itself is unchanged.
        auto* path = g->create_node<ccl::LightPathNode>();
        auto* white = g->create_node<ccl::BackgroundNode>();
        white->set_color(ccl::make_float3(1, 1, 1));
        white->set_strength(1.0f);
        auto* pick = g->create_node<ccl::MixClosureNode>();
        g->connect(path->output("Is Camera Ray"), pick->input("Fac"));
        g->connect(bgn->output("Background"), pick->input("Closure1"));
        g->connect(white->output("Background"), pick->input("Closure2"));
        g->connect(pick->output("Closure"), g->output()->input("Surface"));
    } else {
        g->connect(bgn->output("Background"), g->output()->input("Surface"));
    }
    ccl::float3 sun_rgb = ccl::zero_float3();
    ccl::float3 sun_dir = ccl::make_float3(0, 0, 1);

    // Stylised modes see their own flat background, which lights nothing (it
    // is constant, so Cycles adds no background light, and it is hidden from
    // every ray but the camera's).
    scene->background->set_visibility(stylised(mode) ? uint32_t(ccl::PATH_RAY_VISIBILITY_CAMERA) : uint32_t(ccl::PATH_RAY_VISIBILITY_ALL));
    if (mode == ModeClass::Line) {
        bgn->set_color(ccl::make_float3(1, 1, 1)); // diagram paper
        bgn->set_strength(1.0f);
    } else if (stylised(mode)) {
        bgn->set_color(mode_background(mode)); // the key light (Toon) is set by sync_key_light
        bgn->set_strength(1.0f);
    } else if (e.kind == RS_ENV_UNIFORM) {
        bgn->set_color(f3(e.sky_color));
        bgn->set_strength(e.strength);
    } else if (e.kind == RS_ENV_SUN_SKY) {
        sun_dir = ccl::normalize(f3(e.sun_direction));
        const float elev = std::asin(std::clamp(sun_dir.z, -1.0f, 1.0f));
        // Sun colour: warm near the horizon, off below it (same curve as the
        // reference backend, so presets look alike across backends).
        const float z = sun_dir.z;
        const float t = smoothstep(0.0f, 0.4f, z), vis = smoothstep(-0.03f, 0.03f, z);
        const ccl::float3 lo = ccl::make_float3(1.0f, 0.45f, 0.2f), hi = ccl::make_float3(1.0f, 0.96f, 0.9f);
        const float sun_strength = std::max(0.0f, e.sun_strength);
        sun_rgb = (lo + (hi - lo) * t) * (vis * sun_strength);
        // No sun, or a weak one: overcast (see kClearSunStrength).
        const float cloud = 1.0f - smoothstep(0.0f, kClearSunStrength, sun_strength);
        const float sky_gain = std::max(0.0f, e.strength);

        auto math = [&](ccl::NodeMathType type, ccl::ShaderOutput* a, float b) {
            auto* n = g->create_node<ccl::MathNode>();
            n->set_math_type(type);
            n->set_use_clamp(false);
            g->connect(a, n->input("Value1"));
            n->set_value2(b);
            return n->output("Value");
        };
        auto mix = [&](ccl::ShaderOutput* fac, float constant_fac, ccl::ShaderOutput* a, ccl::ShaderOutput* b) {
            auto* n = g->create_node<ccl::MixColorNode>();
            n->set_blend_type(ccl::NODE_MIX_BLEND);
            if (fac) g->connect(fac, n->input("Factor"));
            else n->set_fac(constant_fac);
            g->connect(a, n->input("A"));
            g->connect(b, n->input("B"));
            return n;
        };
        auto* geo = g->create_node<ccl::GeometryNode>(); // background: Position = view direction
        auto* xyz = g->create_node<ccl::SeparateXYZNode>();
        g->connect(geo->output("Position"), xyz->input("Vector"));
        // Below the horizon the sky keeps its horizon colour; the physical sky
        // is near black there and would draw a dark band along the horizon.
        ccl::ShaderOutput* up = math(ccl::NODE_MATH_MAXIMUM, xyz->output("Z"), 0.0f);

        ccl::ShaderOutput* clear = nullptr;
        ccl::float3 irradiance = ccl::zero_float3(); // sky on level ground, for the ground colour
        if (cloud < 1.0f) {
            auto* sky = g->create_node<ccl::SkyTextureNode>();
            sky->set_sky_type(ccl::NODE_SKY_MULTIPLE_SCATTERING);
            sky->set_sun_disc(false); // the sun is a separate light (sharp shadows, angle)
            sky->set_sun_elevation(elev);
            // Cycles sky azimuth: measured from +Y towards +X.
            sky->set_sun_rotation(std::atan2(sun_dir.x, sun_dir.y));
            sky->set_altitude(100.0f);
            auto* dir = g->create_node<ccl::CombineXYZNode>();
            g->connect(xyz->output("X"), dir->input("X"));
            g->connect(xyz->output("Y"), dir->input("Y"));
            g->connect(up, dir->input("Z"));
            g->connect(dir->output("Vector"), sky->input("Vector"));
            auto* scale = g->create_node<ccl::VectorMathNode>();
            scale->set_math_type(ccl::NODE_VECTOR_MATH_SCALE);
            scale->set_scale(sky_gain * kSkyScale);
            g->connect(sky->output("Color"), scale->input("Vector1"));
            clear = scale->output("Vector");

            const float deg = elev * 180.0f / kPi;
            const size_t n = std::size(kSkyIrradiance);
            size_t i = 1;
            while (i + 1 < n && kSkyIrradiance[i].elevation_deg < deg) ++i;
            const SkyIrradiance& a = kSkyIrradiance[i - 1];
            const SkyIrradiance& b = kSkyIrradiance[i];
            const float f = std::clamp((deg - a.elevation_deg) / (b.elevation_deg - a.elevation_deg), 0.0f, 1.0f);
            for (int k = 0; k < 3; ++k)
                irradiance[k] = (a.rgb[k] + (b.rgb[k] - a.rgb[k]) * f) * sky_gain * (1.0f - cloud);
        }
        ccl::ShaderOutput* overcast = nullptr;
        if (cloud > 0.0f) {
            // Irradiance of L(z) = Lz (1 + 2 z) / 3 on level ground is Lz * 7 pi / 9.
            // Daylight fades with the sun as it does for the clear sky.
            const float daylight = 0.04f + 0.96f * smoothstep(-0.1f, 0.25f, sun_dir.z);
            const float e_level = kOvercastIrradiance * sky_gain * daylight;
            const float zenith = e_level * 9.0f / (7.0f * kPi);
            auto* grey = g->create_node<ccl::MathNode>();
            grey->set_math_type(ccl::NODE_MATH_MULTIPLY_ADD);
            grey->set_use_clamp(false);
            g->connect(up, grey->input("Value1"));
            grey->set_value2(zenith * 2.0f / 3.0f);
            grey->set_value3(zenith / 3.0f);
            auto* white = g->create_node<ccl::CombineColorNode>();
            for (const char* channel : {"Red", "Green", "Blue"}) g->connect(grey->output("Value"), white->input(channel));
            overcast = white->output("Color");
            irradiance += ccl::make_float3(1, 1, 1) * (e_level * cloud);
        }
        ccl::ShaderOutput* sky_rgb = clear && overcast ? mix(nullptr, cloud, clear, overcast)->output("Result")
                                                       : (clear ? clear : overcast);

        const ccl::float3 lit = irradiance + sun_rgb * std::max(0.0f, sun_dir.z);
        auto* ground = g->create_node<ccl::CombineColorNode>();
        ground->set_r(kGroundAlbedo[0] * lit.x / kPi);
        ground->set_g(kGroundAlbedo[1] * lit.y / kPi);
        ground->set_b(kGroundAlbedo[2] * lit.z / kPi);
        // 1 - exp(z / fade) below the horizon, 0 above it.
        ccl::ShaderOutput* down = math(ccl::NODE_MATH_MINIMUM, xyz->output("Z"), 0.0f);
        ccl::ShaderOutput* fade = math(ccl::NODE_MATH_EXPONENT, math(ccl::NODE_MATH_MULTIPLY, down, 1.0f / kHorizonFade), 0.0f);
        auto* one_minus = g->create_node<ccl::MathNode>();
        one_minus->set_math_type(ccl::NODE_MATH_SUBTRACT);
        one_minus->set_use_clamp(true);
        one_minus->set_value1(1.0f);
        g->connect(fade, one_minus->input("Value2"));
        g->connect(mix(one_minus->output("Value"), 0, sky_rgb, ground->output("Color"))->output("Result"),
                   bgn->input("Color"));
        bgn->set_strength(1.0f);
    } else { // RS_ENV_HDRI
        auto* geo = g->create_node<ccl::GeometryNode>();
        auto* map = g->create_node<ccl::MappingNode>();
        map->set_mapping_type(ccl::NODE_MAPPING_TYPE_VECTOR);
        // Positive rotation turns the environment counter-clockwise seen from above.
        map->set_rotation(ccl::make_float3(0, 0, -e.hdri_rotation_deg * kPi / 180.0f));
        auto* env = g->create_node<ccl::EnvironmentTextureNode>();
        env->set_filename(ccl::ustring(e.hdri_path));
        g->connect(geo->output("Position"), map->input("Vector"));
        g->connect(map->output("Vector"), env->input("Vector"));
        g->connect(env->output("Color"), bgn->input("Color"));
        bgn->set_strength(e.strength);
    }
    background_shader_->set_graph(std::move(g));
    background_shader_->tag_update(scene);
    scene->background->tag_update(scene);

    sun_->set_strength(sun_rgb);
    sun_->set_angle(std::max(e.sun_angle_deg, 0.0f) * kPi / 180.0f);
    sun_object_->set_tfm(frame_z(sun_dir));
    sun_->tag_update(scene);
    sun_object_->tag_update(scene);
}

void CyclesBackend::sync_material_shaders(const SceneSnapshot& scene, std::set<ccl::Shader*>& removed) {
    for (auto it = material_shaders_.begin(); it != material_shaders_.end();) {
        if (!scene.materials.count(it->first)) {
            removed.insert(it->second.shader);
            if (it->second.thin) removed.insert(it->second.thin);
            it = material_shaders_.erase(it);
        } else {
            ++it;
        }
    }
    std::vector<uint32_t> ids;
    ids.reserve(scene.materials.size());
    for (const auto& [id, m] : scene.materials) ids.push_back(id);
    std::sort(ids.begin(), ids.end());
    for (uint32_t id : ids) {
        const Material& m = scene.materials.at(id);
        auto it = material_shaders_.find(id);
        if (it == material_shaders_.end()) {
            material_shaders_.emplace(id, MatShader{m, new_material_shader(id, m, false)});
        } else if (!same(it->second.mat, m)) {
            it->second.mat = m;
            set_material_graph(it->second.shader, m, false);
            if (it->second.thin) {
                // Rebuilt on demand by sync_objects (which always follows a material change).
                removed.insert(it->second.thin);
                it->second.thin = nullptr;
            }
        }
    }
}

ccl::Mesh* CyclesBackend::build_mesh(const Mesh& src, ccl::Shader* shader) {
    const size_t nv = src.positions.size() / 3;
    for (uint32_t i : src.indices)
        if (i >= nv) return nullptr; // validated by the API layer; be safe anyway
    ccl::Scene* scene = session_->scene.get();
    ccl::Mesh* m = scene->create_node<ccl::Mesh>();
    try {
        fill_mesh(m, src, shader);
    } catch (...) {
        scene->delete_node(m); // never leave a half-built mesh in the scene
        throw;
    }
    return m;
}

void CyclesBackend::fill_mesh(ccl::Mesh* m, const Mesh& src, ccl::Shader* shader) {
    const size_t nv = src.positions.size() / 3, nt = src.indices.size() / 3;
    // Cycles skips compiling a shader nothing uses. One that lost its last mesh
    // (a material while a clay or layer surface overrode it) must be compiled
    // again before a mesh uses it, or its surfaces render black.
    shader->tag_used(session_->scene.get());
    ccl::array<ccl::Node*> used;
    used.push_back_slow(shader);
    m->set_used_shaders(used);
    m->resize_mesh(int(nv), int(nt));
    ccl::packed_float3* P = m->get_position_for_write();
    for (size_t i = 0; i < nv; ++i)
        P[i] = ccl::make_float3(src.positions[i * 3], src.positions[i * 3 + 1], src.positions[i * 3 + 2]);
    int* tri = m->get_triangles().data();
    for (size_t i = 0; i < nt * 3; ++i) tri[i] = int(src.indices[i]);
    const bool smooth = src.normals.size() == nv * 3 && nv > 0;
    std::fill(m->get_smooth().begin(), m->get_smooth().end(), smooth);
    std::fill(m->get_shader().begin(), m->get_shader().end(), 0);
    m->tag_triangles_modified();
    m->tag_shader_modified();
    m->tag_smooth_modified();
    if (smooth) {
        ccl::Attribute* attr = m->attributes.add(ccl::ATTR_STD_VERTEX_NORMAL);
        ccl::packed_normal* N = attr->data_for_write<ccl::packed_normal>();
        for (size_t i = 0; i < nv; ++i) {
            ccl::float3 n = ccl::make_float3(src.normals[i * 3], src.normals[i * 3 + 1], src.normals[i * 3 + 2]);
            const float l = ccl::len(n);
            n = (l > 1e-20f && std::isfinite(l)) ? n / l : ccl::make_float3(0, 0, 1);
            N[i] = ccl::packed_normal(n);
        }
    }
    if (src.uvs.size() == nv * 2 && nv > 0) {
        ccl::Attribute* attr = m->attributes.add(ccl::ATTR_STD_UV);
        ccl::float2* uv = attr->data_for_write<ccl::float2>();
        for (size_t i = 0; i < nt * 3; ++i) {
            const uint32_t v = src.indices[i];
            uv[i] = ccl::make_float2(src.uvs[v * 2], src.uvs[v * 2 + 1]);
        }
    }
}

void CyclesBackend::sync_objects(const SceneSnapshot& scene, const RenderSettings& st, ModeClass mode) {
    ccl::Scene* cs = session_->scene.get();
    const bool shadows = st.shadows;
    ++variant_gen_;
    struct Item {
        uint64_t id;
        const Instance* inst;
        const Layer* layer;
        std::shared_ptr<const Mesh> mesh;
    };
    std::vector<Item> visible;
    visible.reserve(scene.instances.size());
    for (const auto& [id, inst] : scene.instances) {
        if (!inst.visible) continue;
        auto lit = scene.layers.find(inst.layer_id);
        const Layer* layer = lit != scene.layers.end() ? &lit->second : nullptr;
        if (layer && !layer->visible) continue;
        auto mit = scene.meshes.find(inst.mesh_id);
        if (mit == scene.meshes.end() || !mit->second || mit->second->indices.empty()) continue;
        visible.push_back({id, &inst, layer, mit->second});
    }
    std::sort(visible.begin(), visible.end(), [](const Item& a, const Item& b) { return a.id < b.id; });

    std::unordered_map<MeshKey, MeshEntry, MeshKeyHash> next;
    next.reserve(meshes_.size());
    uint32_t built = 0;
    // Object-id pass: Cycles stores pass_id (an int) in a float pass. Keep
    // pass_id assignments stable across edits so untouched objects stay clean;
    // compact only after large removals.
    if (pass_index_.size() > visible.size() * 2 + 256) {
        pass_index_.clear();
        pass_id_of_.clear();
        pass_index_dirty_ = true;
    }
    const uint64_t gen = ++object_gen_;
    objects_.reserve(visible.size());
    bool any_geometry_swapped = false;
    // Exception safety: meshes move from meshes_ into `next` (or are built into
    // it) as the loop runs. If anything throws before the swap below, the guard
    // hands every mesh in `next` back to meshes_ so it stays owned and is reused
    // or deleted by the next sync, never orphaned in the Cycles scene. Keys in
    // `next` were moved out of meshes_ or freshly built, so they never collide.
    // Objects are registered in objects_ as soon as they are created, so they
    // are tracked (and reconciled next sync) as well.
    struct ReturnMeshes {
        decltype(meshes_)& owner;
        decltype(next)& pending;
        bool armed = true;
        ~ReturnMeshes() {
            if (armed) owner.merge(pending);
        }
    } return_meshes{meshes_, next};
    static const Material kDefaultMaterial{};
    for (const Item& it : visible) {
        const auto ms = material_shaders_.find(it.inst->material_id);
        const bool known = ms != material_shaders_.end();
        const Material& mat = known ? ms->second.mat : kDefaultMaterial;
        const bool ghost = it.layer && it.layer->ghost;
        const bool glazing = it.layer && it.layer->glazing;
        // The material's own shader (Photo, and see-through materials under a
        // Photo surface override).
        auto own_shader = [&]() -> ccl::Shader* {
            if (!known) return default_material_;
            // Single-surface glass (an open mesh) renders thin-walled: a pane
            // modelled as one surface would otherwise refract like a solid block.
            if (wants_thin_variant(ms->second.mat) && !mesh_closed(it.mesh)) {
                if (!ms->second.thin) ms->second.thin = new_material_shader(ms->first, ms->second.mat, true);
                return ms->second.thin;
            }
            return ms->second.shader;
        };
        ccl::Shader* shader = default_material_;
        // Glass in the stylised modes: see-through, never occludes or shadows.
        bool see_through = false;
        if (mode == ModeClass::Clay) shader = clay_shader_;
        else if (mode == ModeClass::Line) shader = line_shader_;
        else if (stylised(mode)) {
            see_through = ghost || glazing || glass_like(mat);
            if (ghost) shader = variant_shader(VariantKind::Ghost, 0, false, ghost_material());
            else
                shader = variant_shader(glazing ? VariantKind::Glass : VariantKind::Material, it.inst->material_id,
                                        !known, mat);
        } else if (mode == ModeClass::Resin) {
            // Every object in resin, glass and cut-outs included (ghosts stay
            // ghost glass, below). It is lit, so objects stay visible to every ray.
            if (!ghost)
                shader = variant_shader(glazing ? VariantKind::Glass : VariantKind::Material, it.inst->material_id,
                                        !known, mat);
        } else if (st.surface != RS_SURFACE_MATERIAL && !ghost && !keeps_own_shader(mat)) {
            // Photo white model: opaque surfaces take the override colour;
            // glass, cut-outs and emitters keep their own shader.
            shader = variant_shader(VariantKind::Material, it.inst->material_id, !known, mat);
        } else {
            shader = own_shader();
        }
        if (ghost && mode != ModeClass::Line && !stylised(mode))
            shader = ghost_shader_;
        const MeshKey key{it.mesh.get(), shader};
        ccl::Mesh* mesh = nullptr;
        if (auto n = next.find(key); n != next.end()) {
            mesh = n->second.mesh;
        } else if (auto c = meshes_.find(key); c != meshes_.end()) {
            mesh = c->second.mesh;
            next.emplace(key, std::move(c->second));
            meshes_.erase(c);
        } else {
            mesh = build_mesh(*it.mesh, shader);
            if (!mesh) continue;
            try {
                next.emplace(key, MeshEntry{it.mesh, mesh});
            } catch (...) {
                cs->delete_node(mesh);
                throw;
            }
            ++built;
        }
        ccl::Transform tfm;
        if (!to_transform(it.inst->transform, tfm)) continue;
        auto [pid_it, added] = pass_id_of_.try_emplace(it.inst->object_index, int(pass_index_.size()) + 1);
        if (added) {
            pass_index_.push_back(it.inst->object_index);
            pass_index_dirty_ = true;
        }
        const int pid = pid_it->second;
        const ccl::float3 col = !it.layer ? ccl::make_float3(0.8f, 0.8f, 0.8f) : f3(it.layer->color);
        uint32_t vis = ccl::PATH_RAY_VISIBILITY_ALL;
        // AO mode is all occlusion: the no-shadows flag does not flatten it.
        // X-ray has no light to cast shadows. Resin casts none: light soaks
        // through a resin cast, and every object is see-through, so each shadow
        // ray would cross and shade dozens of layers (five times the render time
        // of a house interior).
        const bool casts = mode == ModeClass::Ao ? it.inst->cast_shadows && !see_through
                         : mode == ModeClass::Xray || mode == ModeClass::Resin ? false
                                                   : shadows && it.inst->cast_shadows && !see_through;
        if (!casts) vis &= ~uint32_t(ccl::PATH_RAY_VISIBILITY_SHADOW);
        // Stylised modes: Cycles still traces one BSDF bounce at max_bounce 0
        // and adds the emission it hits, which would light the AO guide and the
        // toon closures with their neighbours' unlit colour. Only camera rays
        // (including their transparent continuation) and occlusion / shadow
        // rays see the objects.
        if (stylised(mode)) vis &= uint32_t(ccl::PATH_RAY_VISIBILITY_CAMERA | ccl::PATH_RAY_VISIBILITY_SHADOW);

        if (auto oit = objects_.find(it.id); oit != objects_.end()) {
            ObjectEntry& oe = oit->second;
            oe.seen_gen = gen;
            bool modified = false;
            if (oe.mesh != mesh) {
                oe.object->set_geometry(mesh);
                oe.mesh = mesh;
                modified = true;
                any_geometry_swapped = true;
            }
            if (!same_tfm(oe.tfm, tfm)) {
                oe.object->set_tfm(tfm);
                oe.tfm = tfm;
                modified = true;
            }
            if (oe.pass_id != pid) {
                oe.object->set_pass_id(pid);
                oe.pass_id = pid;
                modified = true;
            }
            if (!same_f3(oe.color, col)) {
                oe.object->set_color(col);
                oe.color = col;
                modified = true;
            }
            if (oe.visibility != vis) {
                oe.object->set_visibility(vis);
                oe.visibility = vis;
                modified = true;
            }
            if (modified) oe.object->tag_update(cs);
        } else {
            ccl::Object* ob = cs->create_node<ccl::Object>();
            // Set geometry before emplace so Scene::delete_node(ob) has a
            // non-null get_geometry() if emplace throws.
            ob->set_geometry(mesh);
            try {
                objects_.emplace(it.id, ObjectEntry{ob, mesh, tfm, col, pid, vis, gen});
            } catch (...) {
                cs->delete_node(ob);
                throw;
            }
            ob->set_tfm(tfm);
            ob->set_pass_id(pid);
            ob->set_color(col);
            ob->set_random_id(ccl::hash_uint2(uint32_t(it.id), uint32_t(it.id >> 32)));
            ob->set_visibility(vis);
        }
    }
    if (any_geometry_swapped) {
        cs->object_manager->tag_update(cs, ccl::ObjectManager::OBJECT_MODIFIED | ccl::ObjectManager::TRANSFORM_MODIFIED);
    }
    // Remove Cycles objects for instances that disappeared or became hidden.
    std::set<ccl::Object*> dead_objects;
    for (auto it = objects_.begin(); it != objects_.end();) {
        if (it->second.seen_gen != gen) {
            dead_objects.insert(it->second.object);
            it = objects_.erase(it);
        } else {
            ++it;
        }
    }
    if (!dead_objects.empty()) cs->delete_nodes(dead_objects);
    // Meshes not used any more (removed, or the mode/material changed their shader).
    if (!meshes_.empty()) {
        std::set<ccl::Geometry*> dead;
        for (auto& [k, e] : meshes_) dead.insert(e.mesh);
        cs->delete_nodes(dead);
    }
    meshes_ = std::move(next);
    return_meshes.armed = false;
    // Forget closedness of meshes that left the scene.
    if (!closed_cache_.empty()) {
        std::unordered_set<const Mesh*> live;
        for (const Item& it : visible) live.insert(it.mesh.get());
        std::erase_if(closed_cache_, [&](const auto& kv) { return !live.count(kv.first); });
    }
    std::lock_guard<std::mutex> lock(pending_mutex_);
    stats_.mesh_builds += built;
}

// Room lights and guide geometry are private to the render, outside the
// document's ID and mesh caches. Camera-only updates and geometry edits that
// leave lamps, portals and ground unchanged leave these nodes intact.
void CyclesBackend::sync_room(const SceneSnapshot& scene, const RenderSettings& st) {
    auto* cs = session_->scene.get();
    using ccl::float3;
    const auto up = ccl::make_float3(0, 0, 1);

    RoomState desired;
    desired.shadows = st.shadows;
    const ModeClass mode = mode_class(st.mode);
    const bool photo = st.mode == RS_MODE_PHOTO;
    // Document lamps light Photo, Resin and Clay. Line-like modes are unlit; the
    // stylised modes have their own light (none, or the toon key light). Resin
    // has no ground and no portals: its objects cast no shadows, so nothing
    // falls on a ground and no wall keeps the sky out.
    const bool lit = (mode == ModeClass::Photo && st.mode != RS_MODE_MUTED) || mode == ModeClass::Resin ||
                     mode == ModeClass::Clay;
    // AO and Toon: the ground flag alone adds a ground under the model that
    // takes the occlusion / cast shadow and otherwise matches the background.
    const bool stylised_ground = (mode == ModeClass::Ao || mode == ModeClass::Toon) && st.ground;
    if (lit || stylised_ground) {
        desired.active = true;
        const auto& env = scene.environment;
        if (lit && st.lamps) {
            for (const auto& lamp : env.lights)
                if (lamp.power > 0) desired.lamps.push_back(lamp);
        }
        // Photo: the document's ground plane; over a transparent film (a
        // backdrop) the switch alone adds a shadow-only ground at the model's
        // base, so a model without a site does not float.
        const bool ground = photo ? st.ground && (env.ground_mode != 0 || st.transparent) : stylised_ground;
        if ((photo && st.portals) || ground) {
            struct Window {
                uint64_t id;
                float3 p, x, z;
                float w, h;
            };
            std::vector<Window> windows;
            ccl::BoundBox bounds = ccl::BoundBox::empty;
            for (const auto& [id, inst] : scene.instances) {
                const auto layer = scene.layers.find(inst.layer_id);
                if (!inst.visible || (layer != scene.layers.end() && !layer->second.visible)) continue;
                const auto material = scene.materials.find(inst.material_id);
                const bool glass = photo && st.portals && ((layer != scene.layers.end() && layer->second.glazing) ||
                    (material != scene.materials.end() && material->second.transmission >= .4f));
                if (!glass && !ground) continue;
                const auto it = scene.meshes.find(inst.mesh_id);
                ccl::Transform t;
                if (it == scene.meshes.end() || !it->second || !to_transform(inst.transform, t)) continue;
                const Mesh& mesh = *it->second;
                auto point = [&](size_t i) {
                    const auto* p = &mesh.positions[i * 3];
                    return ccl::transform_point(&t, ccl::make_float3(p[0], p[1], p[2]));
                };
                if (ground) {
                    const MeshBounds& lb = mesh.local_bounds();
                    if (lb.valid) {
                        for (int corner = 0; corner < 8; ++corner) {
                            const float lx = (corner & 1) ? lb.max[0] : lb.min[0];
                            const float ly = (corner & 2) ? lb.max[1] : lb.min[1];
                            const float lz = (corner & 4) ? lb.max[2] : lb.min[2];
                            bounds.grow(ccl::transform_point(&t, ccl::make_float3(lx, ly, lz)));
                        }
                    }
                }
                if (!glass) continue;
                auto normal = ccl::zero_float3();
                float area2 = 0;
                for (size_t k = 0; k + 2 < mesh.indices.size(); k += 3) {
                    const auto p = point(mesh.indices[k]);
                    const auto n = ccl::cross(point(mesh.indices[k + 1]) - p, point(mesh.indices[k + 2]) - p);
                    const float l2 = ccl::len_squared(n);
                    if (l2 > area2) { area2 = l2; normal = n; }
                }
                const float area = std::sqrt(area2);
                if (area < 1e-6f || std::abs(normal.z) > .35f * area) continue;
                const auto z = normal / area;
                const auto x = ccl::normalize(ccl::cross(up, z)), y = ccl::cross(z, x);
                ccl::BoundBox b = ccl::BoundBox::empty;
                for (size_t i = 0; i < mesh.positions.size() / 3; ++i) {
                    const auto p = point(i);
                    b.grow(ccl::make_float3(ccl::dot(p, x), ccl::dot(p, y), ccl::dot(p, z)));
                }
                const auto size = b.size(), c = b.center();
                if (size.z > .16f || size.x < .25f || size.y < .25f || size.x > 12 || size.y > 8) continue;
                windows.push_back({id, x * c.x + y * c.y + z * c.z, x, z, size.x, size.y});
            }
            std::sort(windows.begin(), windows.end(), [](const Window& a, const Window& b) {
                return a.w * a.h != b.w * b.h ? a.w * a.h > b.w * b.h : a.id < b.id;
            });
            std::vector<float3> centers;
            for (const auto& w : windows) {
                if (centers.size() == 24) break;
                if (std::any_of(centers.begin(), centers.end(), [&](float3 p) { return ccl::len(p - w.p) < .12f; }))
                    continue;
                centers.push_back(w.p);
                desired.portals.push_back({{w.p.x, w.p.y, w.p.z}, {w.x.x, w.x.y, w.x.z}, {w.z.x, w.z.y, w.z.z}, w.w, w.h});
            }
            if (ground && bounds.valid()) {
                const auto c = bounds.center(), size = bounds.size();
                // Fixed elevation (ground_mode 1) or automatic: just below the model.
                const float z = env.ground_mode == 1 ? float(env.ground_elevation) : bounds.min.z - .0001f;
                const float r = ground::half_size(size.x, size.y, size.z);
                desired.has_ground = true;
                desired.ground_xyzw = {c.x, c.y, z, r};
                if (photo) {
                    desired.ground_catcher = env.ground_shadow_catcher || st.transparent;
                } else {
                    // Toon over a transparent film: Cycles' shadow catcher keeps the
                    // cast shadow. AO's ground shader keeps only the occlusion itself.
                    desired.ground_catcher = mode == ModeClass::Toon && st.transparent;
                    desired.ground_shader = variant_shader(VariantKind::Ground, 0, false, Material{});
                    // Part of the background: no object id, depth or outline.
                    desired.ground_id = false;
                }
            }
        }
    }

    if (synced_once_ && synced_room_ && desired == *synced_room_) {
        // Keep floor pass_id synced if new scene objects grew pass_index_.
        if (visible_ground_ && ground_object_) {
            const int target_pid = int(pass_index_.size()) + 1;
            if (ground_object_->get_pass_id() != target_pid) {
                ground_object_->set_pass_id(target_pid);
                ground_object_->tag_update(cs);
                pass_index_dirty_ = true;
            }
        }
        return;
    }

    // Cycles caches whether the scene has a shadow catcher (it decides the
    // matte passes) and only re-checks after Object::tag_update; deleting or
    // creating the ground does not tag it.
    cs->tag_shadow_catcher_modified();
    if (!room_objects_.empty()) cs->delete_nodes(room_objects_);
    if (!room_geometry_.empty()) cs->delete_nodes(room_geometry_);
    room_objects_.clear();
    room_geometry_.clear();
    ground_object_ = nullptr;
    cs->film->set_use_approximate_shadow_catcher(false);
    const bool prev_visible_ground = visible_ground_;
    portal_count_ = 0;
    visible_ground_ = false;
    if (prev_visible_ground) pass_index_dirty_ = true;
    // Only record the room once it is fully built: if creating a lamp, portal or
    // the ground throws, the partial nodes stay tracked in room_objects_ /
    // room_geometry_ and the next sync tears them down and rebuilds.
    synced_room_.reset();
    if (!desired.active) {
        synced_room_ = std::move(desired);
        return;
    }

    auto place = [&](ccl::Geometry* g, ccl::Transform t) {
        room_geometry_.insert(g);
        auto* ob = cs->create_node<ccl::Object>();
        room_objects_.insert(ob);
        ob->set_geometry(g);
        ob->set_tfm(t);
        return ob;
    };
    auto light = [&](ccl::Light* l, float3 p, ccl::Transform t, float3 energy, bool shadows) {
        ccl::array<ccl::Node*> used;
        used.push_back_slow(sun_shader_);
        l->set_used_shaders(used);
        l->set_strength(energy);
        l->set_normalize(true);
        l->set_cast_shadow(desired.shadows && shadows);
        l->set_use_mis(true);
        t.x.w = p.x;
        t.y.w = p.y;
        t.z.w = p.z;
        auto* ob = place(l, t);
        ob->set_visibility(ccl::PATH_RAY_VISIBILITY_ALL & ~ccl::PATH_RAY_VISIBILITY_CAMERA);
        ob->set_is_shadow_catcher(true);
    };
    auto axes = [](float3 x, float3 z) {
        const auto y = ccl::normalize(ccl::cross(z, x));
        x = ccl::cross(y, z);
        ccl::Transform t;
        t.x = ccl::make_float4(x.x, y.x, z.x, 0);
        t.y = ccl::make_float4(x.y, y.y, z.y, 0);
        t.z = ccl::make_float4(x.z, y.z, z.z, 0);
        return t;
    };

    for (const auto& lamp : desired.lamps) {
        float3 z = -f3(lamp.direction);
        z = ccl::len(z) > 1e-7f ? ccl::normalize(z) : up;
        auto t = frame_z(z);
        ccl::Light* l;
        if (lamp.kind == 1) {
            auto* spot = cs->create_node<ccl::SpotLight>();
            spot->set_angle(lamp.angle);
            spot->set_smooth(lamp.smooth);
            l = spot;
        } else if (lamp.kind == 2 || lamp.kind == 3) {
            const auto u = f3(lamp.u), v = f3(lamp.v);
            if (ccl::len(u) < 1e-6f) continue;
            const auto x = ccl::normalize(u);
            if (lamp.kind == 2) {
                const auto n = ccl::cross(x, v);
                if (ccl::len(n) < 1e-6f) continue;
                z = ccl::normalize(n) * (ccl::dot(n, z) < 0 ? -1.0f : 1.0f);
            } else {
                if (std::abs(ccl::dot(x, z)) > .999f)
                    z = std::abs(x.z) < .99f ? up : ccl::make_float3(1, 0, 0);
                z = ccl::normalize(z - x * ccl::dot(z, x));
            }
            t = axes(x, z);
            auto* area = cs->create_node<ccl::AreaLight>();
            area->set_sizeu(ccl::len(u));
            area->set_sizev(lamp.kind == 3 ? .02f : ccl::len(v));
            l = area;
        } else if (lamp.kind == 4) {
            auto* sun = cs->create_node<ccl::SunLight>();
            sun->set_angle(.009f);
            l = sun;
        } else {
            l = cs->create_node<ccl::PointLight>();
        }
        light(l, f3(lamp.location), t, f3(lamp.color) * lamp.power, lamp.shadows);
    }

    for (const auto& w : desired.portals) {
        const float3 wp = f3(w.p), wx = f3(w.x), wz = f3(w.z);
        for (float sign : {-1.0f, 1.0f}) {
            auto* portal = cs->create_node<ccl::AreaLight>();
            portal->set_is_portal(true);
            portal->set_sizeu(w.w);
            portal->set_sizev(w.h);
            light(portal, wp, axes(wx, wz * sign), ccl::zero_float3(), false);
        }
    }
    portal_count_ = uint32_t(desired.portals.size());

    if (desired.has_ground) {
        const float cx = desired.ground_xyzw[0], cy = desired.ground_xyzw[1];
        const float z = desired.ground_xyzw[2], r = desired.ground_xyzw[3];
        Mesh floor;
        floor.positions = {cx - r, cy - r, z, cx + r, cy - r, z, cx + r, cy + r, z, cx - r, cy + r, z};
        floor.indices = {0, 1, 2, 0, 2, 3};
        auto* ob = place(build_mesh(floor, desired.ground_shader ? desired.ground_shader : default_material_),
                         ccl::transform_identity());
        ground_object_ = ob;
        const bool catcher = desired.ground_catcher;
        visible_ground_ = !catcher && desired.ground_id;
        if (visible_ground_) {
            ob->set_pass_id(int(pass_index_.size()) + 1);
            pass_index_dirty_ = true;
        }
        if (desired.ground_shader) // stylised modes, see sync_objects
            ob->set_visibility(ccl::PATH_RAY_VISIBILITY_CAMERA | ccl::PATH_RAY_VISIBILITY_SHADOW);
        ob->set_is_shadow_catcher(catcher);
        cs->film->set_use_approximate_shadow_catcher(catcher);
    }
    synced_room_ = std::move(desired);
}

// The environment branch a mode class uses (sync_environment): switching
// between classes with the same branch keeps the background shader.
int env_class(ModeClass m) {
    switch (m) {
    case ModeClass::Line: return 1;
    case ModeClass::Ao: return 2;
    case ModeClass::Toon: return 3;
    case ModeClass::Xray: return 4;
    case ModeClass::Resin: return 5; // its world is white to the camera over a transparent film
    default: return 0;
    }
}

void CyclesBackend::sync_key_light(const SceneSnapshot& scene, const RenderSettings& st, ModeClass mode) {
    ccl::Scene* cs = session_->scene.get();
    bool point = false;
    if (mode == ModeClass::Toon) {
        // A white light of irradiance 1 with a sharp disc: the toon closures are
        // scaled for exactly this (cycles_materials.cpp build_mode_graph).
        const keylight::KeyLight k = keylight::key_light(scene, st.toon_light);
        point = k.point;
        sun_->set_strength(point ? ccl::zero_float3() : ccl::make_float3(1, 1, 1));
        sun_->set_angle(0.0f);
        sun_->set_cast_shadow(st.shadows);
        sun_object_->set_tfm(frame_z(ccl::make_float3(float(k.direction[0]), float(k.direction[1]), float(k.direction[2]))));
        if (point) {
            // Point lights of radius 0 without normalisation: eval 1/pi over
            // the squared distance, which the falloff node cancels.
            key_point_->set_strength(ccl::make_float3(kPi, kPi, kPi));
            key_point_->set_cast_shadow(st.shadows);
            key_point_object_->set_tfm(ccl::transform_translate(
                ccl::make_float3(float(k.position[0]), float(k.position[1]), float(k.position[2]))));
        }
    } else {
        sun_->set_cast_shadow(true); // the other modes control shadows per object
    }
    if (!point) key_point_->set_strength(ccl::zero_float3());
    if (sun_->is_modified()) sun_->tag_update(cs);
    if (sun_object_->is_modified()) sun_object_->tag_update(cs);
    if (key_point_->is_modified()) key_point_->tag_update(cs);
    if (key_point_object_->is_modified()) key_point_object_->tag_update(cs);
}

void CyclesBackend::sync(const SceneSnapshot& scene, const RenderSettings& st, bool geo, bool mat, bool env) {
    const ModeClass mode = mode_class(st.mode);
    const bool first = !synced_once_;
    const bool mode_changed = first || mode != synced_mode_;
    const float ao = st.ao_distance > 0 ? st.ao_distance : 1.0f;
    if (first || ao != synced_ao_) {
        line_shader_->set_graph(line_graph(ao));
        line_shader_->tag_update(session_->scene.get());
        synced_ao_ = ao;
    }
    // Soft edges round the material graphs (Photo).
    const float bevel = mode == ModeClass::Photo && st.soft_edges ? std::clamp(st.edge_radius, 1e-5f, 0.1f) : 0.0f;
    if (bevel != material_bevel_) {
        material_bevel_ = bevel;
        for (auto& [id, ms] : material_shaders_) {
            set_material_graph(ms.shader, ms.mat, false);
            if (ms.thin) set_material_graph(ms.thin, ms.mat, true);
        }
        set_material_graph(default_material_, Material{}, false);
    }
    sync_variants(mode, st);
    std::set<ccl::Shader*> removed_shaders;
    if (first || mat) sync_material_shaders(scene, removed_shaders);
    const bool objects = first || geo || mat || mode_changed || st.shadows != synced_shadows_ ||
                         st.surface != synced_surface_;
    if (objects) sync_objects(scene, st, mode);
    if (!removed_shaders.empty()) {
        // No mesh uses them any more (sync_objects re-keyed every mesh).
        for (ccl::Shader* s : removed_shaders) session_->scene->delete_node(s);
    }
    const bool env_changed = first || env_class(mode) != env_class(synced_mode_);
    const auto light = st.mode == RS_MODE_MUTED ? muted_sky() : scene.environment;
    if (first || geo || mat || !same(light, synced_env_) || st.mode != room_settings_.mode ||
        st.lamps != room_settings_.lamps || st.portals != room_settings_.portals ||
        st.ground != room_settings_.ground || st.shadows != synced_shadows_ || st.transparent != synced_transparent_ ||
        st.surface != room_settings_.surface) {
        sync_room(scene, st);
        room_settings_ = st;
    }
    // Variant shaders nothing uses any more: those of the previous mode or
    // surface, and those of materials no object uses. The room ground is
    // rebuilt above whenever its shader would change.
    if (objects) {
        ccl::Shader* ground = synced_room_ ? synced_room_->ground_shader : nullptr;
        for (auto it = variants_.begin(); it != variants_.end();) {
            if (it->second.gen != variant_gen_ && it->second.shader != ground) {
                stale_variants_.push_back(it->second.shader);
                it = variants_.erase(it);
            } else {
                ++it;
            }
        }
    }
    if (!stale_variants_.empty()) {
        std::set<ccl::Shader*> dead(stale_variants_.begin(), stale_variants_.end());
        stale_variants_.clear();
        session_->scene->delete_nodes(dead);
    }
    if (first || env || env_changed || !same(light, synced_env_) || st.transparent != synced_transparent_) {
        session_->scene->background->set_transparent(st.transparent);
        sync_environment(light, mode, transmit_pass_mask(st) != 0);
        synced_env_ = light;
    }
    sync_key_light(scene, st, mode);
    synced_transparent_ = st.transparent;
    synced_shadows_ = st.shadows;
    synced_surface_ = st.surface;
    sync_passes(desired_pass_mask(st) | overlay_pass_mask(st) | transmit_pass_mask(st));
    // Cycles writes depth, normal and object id at the first surface at least
    // half opaque. X-ray shells are nearly clear but are what the outlines and
    // depth must follow. So are the outer resin shells: the clearest one (white
    // glass at the lowest opacity) still holds back 0.5% (cut-outs, fully
    // clear, still pass them on). Elsewhere glass and cut-outs pass them on
    // (default).
    session_->scene->film->set_pass_alpha_threshold(mode == ModeClass::Xray    ? 0.0f
                                                    : mode == ModeClass::Resin ? 0.004f
                                                                               : 0.5f);
    sync_integrator(mode, st);
    synced_mode_ = mode;
    synced_once_ = true;
}

} // namespace

TestFaults& test_faults() {
    static TestFaults faults;
    return faults;
}

bool stats(const Backend* b, CyclesStats* out) {
    auto* cb = dynamic_cast<const CyclesBackend*>(b);
    if (!cb || !out) return false;
    *out = cb->stats();
    return true;
}

} // namespace rs::cycles

namespace rs {

std::vector<rs_device_info> cycles_devices() {
    std::vector<rs_device_info> out;
    try {
        for (const auto& p : cycles::device_list()) {
            const auto& d = p.info;
            rs_device_info i{};
            i.struct_size = sizeof(rs_device_info);
            i.kind = p.candidate.kind;
            // Devices that cannot render here stay listed, with the reason, so the
            // UI can explain why selecting them ends up on another device.
            const std::string name = p.note.empty() ? d.description : d.description + " (" + p.note + ")";
            std::memcpy(i.name, name.data(), std::min(name.size(), sizeof(i.name) - 1));
            std::memcpy(i.id, d.id.data(), std::min(d.id.size(), sizeof(i.id) - 1));
            i.memory_bytes = d.type == ccl::DEVICE_CPU ? uint64_t(ccl::system_physical_ram()) : 0;
            out.push_back(i);
        }
    } catch (...) {
    }
    return out;
}

std::unique_ptr<Backend> create_cycles_backend(const BackendCreateInfo& info, std::string* error) {
    try {
        const auto& devices = cycles::device_list();
        std::vector<DeviceCandidate> candidates;
        const ccl::DeviceInfo* cpu = nullptr;
        for (const auto& p : devices) {
            candidates.push_back(p.candidate);
            if (p.info.type == ccl::DEVICE_CPU && !cpu) cpu = &p.info;
        }
        if (!cpu) {
            if (error) *error = "Cycles reports no CPU device";
            return nullptr;
        }
        // Preferred device(s) first; anything unavailable or failing its warm-up
        // render falls through to the next one and finally to the CPU (core.h,
        // docs/devices.md). HIPRT is HIP here: HIP RT is not compiled in.
        std::string errors;
        for (const size_t idx : order_devices(candidates, info.device, info.device_id)) {
            const ccl::DeviceInfo& d = devices[idx].info;
            auto b = std::make_unique<cycles::CyclesBackend>(d, *cpu, info);
            std::string err;
            if (b->init(&err)) {
                if (!errors.empty())
                    std::fprintf(stderr, "rhinoscape: using %s after: %s\n", b->device_name().c_str(), errors.c_str());
                return b;
            }
            errors += (errors.empty() ? "" : "; ") + err;
        }
        if (error) *error = errors.empty() ? "no Cycles device to try" : errors;
        return nullptr;
    } catch (const std::exception& e) {
        if (error) *error = e.what();
        return nullptr;
    }
}

} // namespace rs
