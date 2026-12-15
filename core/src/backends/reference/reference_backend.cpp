#include "reference_backend.h"

#include "../../parallel.h"
#include "../../ground_matte.h"
#include "../../key_light.h"

#include <algorithm>
#include <barrier>
#include <condition_variable>
#include <optional>
#include <chrono>
#include <cmath>
#include <cstring>

namespace rs::ref {
namespace {

using clock_t_ = std::chrono::steady_clock;
double ms_since(clock_t_::time_point t0) {
    return std::chrono::duration<double, std::milli>(clock_t_::now() - t0).count();
}

float smoothstep(float a, float b, float x) {
    float t = std::clamp((x - a) / (b - a), 0.0f, 1.0f);
    return t * t * (3 - 2 * t);
}
Vec3 lerp(Vec3 a, Vec3 b, float t) { return a + (b - a) * t; }
Vec3 v3(const std::array<float, 3>& a) { return {a[0], a[1], a[2]}; }
Vec3 v3(const std::array<double, 3>& a) { return {float(a[0]), float(a[1]), float(a[2])}; }

struct MatRec {
    Vec3 base{0.8f, 0.8f, 0.8f};
    float metallic = 0, roughness = 0.5f, specular = 0.5f, transmission = 0, alpha = 1;
    Vec3 emission{0, 0, 0};
    bool shadow_transparent = false;
    bool own_shader = false; // keeps its shading under a Photo surface override (see-through, emissive)
    bool glass = false;      // clear glass in the stylised modes
};

struct InstRec {
    Xform to_world, to_object;
    const MeshBvh* blas = nullptr;
    uint32_t mat = 0;
    Vec3 layer_color{0.8f, 0.8f, 0.8f};
    float object_index = 0;
    uint64_t key = 0; // scene instance id (stable tie-break)
    bool cast_shadows = true;
    bool ghost = false, glazing = false; // layer flags
};

// Inverts the affine part of a row-major 4x4 (column-vector) matrix.
bool make_xforms(const std::array<double, 16>& m, Xform& fwd, Xform& inv) {
    const double a = m[0], b = m[1], c = m[2], d = m[4], e = m[5], f = m[6], g = m[8], h = m[9], i = m[10];
    const double A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g;
    const double det = a * A + b * B + c * C;
    if (!std::isfinite(det) || std::fabs(det) < 1e-18) return false;
    const double s = 1.0 / det;
    const double r[9] = {A * s, -(b * i - c * h) * s, (b * f - c * e) * s,
                         B * s, (a * i - c * g) * s, -(a * f - c * d) * s,
                         C * s, -(a * h - b * g) * s, (a * e - b * d) * s};
    const double t[3] = {m[3], m[7], m[11]};
    for (int row = 0; row < 3; ++row) {
        for (int col = 0; col < 3; ++col) {
            fwd.m[row * 4 + col] = float(m[row * 4 + col]);
            inv.m[row * 4 + col] = float(r[row * 3 + col]);
        }
        fwd.m[row * 4 + 3] = float(t[row]);
        inv.m[row * 4 + 3] = float(-(r[row * 3] * t[0] + r[row * 3 + 1] * t[1] + r[row * 3 + 2] * t[2]));
    }
    return true;
}

} // namespace

struct ReferenceBackend::World {
    std::vector<std::shared_ptr<MeshBvh>> blas_refs; // keeps every BLAS used by inst alive
    std::vector<InstRec> inst;
    std::vector<MatRec> mats; // [0] = default
    Bvh tlas;
    Environment env;
    bool shadows = true;
    // derived environment terms
    Vec3 sun_dir{0, 0, 1}, sun_color{1, 1, 1};
    float sun_cos_half = 1, sun_one_minus_cos = 0, sun_radiance_scale = 0;

    bool intersect(Vec3 o, Vec3 d, float tmin, float tmax, Hit& hit) const {
        const Vec3 inv = safe_inverse(d);
        bool found = false;
        hit = Hit{};
        hit.t = tmax;
        traverse(tlas, o, inv, tmin, tmax, [&](uint32_t i, float& tm) {
            const InstRec& r = inst[i];
            if (r.blas->intersect(r.to_object.point(o), r.to_object.vector(d), tmin, hit, r.key)) {
                hit.inst = i;
                tm = hit.t;
                found = true;
            }
            return false;
        });
        return found;
    }
    // see_through: the stylised modes' rule (glass, ghost and glazing layers never occlude).
    bool occluded(Vec3 o, Vec3 d, float tmin, float tmax, bool photo, bool see_through = false) const {
        if (!shadows) return false;
        const Vec3 inv = safe_inverse(d);
        return traverse(tlas, o, inv, tmin, tmax, [&](uint32_t i, float& tm) {
            const InstRec& r = inst[i];
            if (!r.cast_shadows || (photo && mats[r.mat].shadow_transparent)) return false;
            if (see_through && (mats[r.mat].glass || r.ghost || r.glazing)) return false;
            return r.blas->occluded(r.to_object.point(o), r.to_object.vector(d), tmin, tm);
        });
    }

    void setup_environment(const Environment& e) {
        env = e;
        sun_dir = normalize(v3(e.sun_direction));
        const float elev = sun_dir.z;
        sun_color = lerp(Vec3{1.0f, 0.45f, 0.2f}, Vec3{1.0f, 0.96f, 0.9f}, smoothstep(0.0f, 0.4f, elev)) *
                    smoothstep(-0.03f, 0.03f, elev);
        const float half = std::max(0.5f * e.sun_angle_deg * kPi / 180.0f, 1e-4f);
        sun_cos_half = std::cos(half);
        sun_one_minus_cos = 2.0f * std::sin(half * 0.5f) * std::sin(half * 0.5f);
        // Sun strength is irradiance; the disc radiance spreads it over its solid angle.
        sun_radiance_scale = 1.0f / (2.0f * kPi * sun_one_minus_cos);
    }

    Vec3 sky(Vec3 d, bool with_sun_disc) const {
        if (env.kind != RS_ENV_SUN_SKY) return v3(env.sky_color) * env.strength;
        const float elev = sun_dir.z;
        const Vec3 zenith{0.24f, 0.40f, 0.78f};
        const Vec3 horizon = lerp(Vec3{0.95f, 0.62f, 0.42f}, Vec3{0.72f, 0.80f, 0.92f}, smoothstep(0.0f, 0.3f, elev));
        const Vec3 ground{0.32f, 0.30f, 0.27f};
        Vec3 c = d.z >= 0 ? lerp(zenith, horizon, std::pow(1.0f - d.z, 4.0f))
                          : lerp(horizon, ground, smoothstep(0.0f, 0.3f, -d.z));
        const float cs = std::max(0.0f, dot(d, sun_dir));
        c += sun_color * (0.5f * std::pow(cs, 24.0f));
        c *= env.strength * 0.35f * (0.04f + 0.96f * smoothstep(-0.1f, 0.25f, elev));
        if (with_sun_disc && cs >= sun_cos_half) c += sun_color * (env.sun_strength * sun_radiance_scale);
        return c;
    }

    // Direct sun light at p with normal n (no BSDF factor), or zero.
    Vec3 sun_light(Vec3 p, Vec3 n, Rng& rng, bool photo) const {
        if (env.kind != RS_ENV_SUN_SKY || env.sun_strength <= 0 || sun_color.x <= 0) return {};
        const float cos_t = 1.0f - rng.uniform() * sun_one_minus_cos;
        const float sin_t = std::sqrt(std::max(0.0f, 1.0f - cos_t * cos_t));
        const float phi = 2.0f * kPi * rng.uniform();
        Vec3 t, b;
        onb(sun_dir, t, b);
        const Vec3 l = normalize(sun_dir * cos_t + t * (sin_t * std::cos(phi)) + b * (sin_t * std::sin(phi)));
        const float c = dot(n, l);
        if (c <= 0) return {};
        if (occluded(p, l, 0.0f, kInf, photo)) return {};
        return sun_color * (env.sun_strength * c / kPi);
    }
};

ReferenceBackend::ReferenceBackend(const BackendCreateInfo& info)
    : threads_(info.threads ? info.threads : hardware_threads()) {}

ReferenceBackend::~ReferenceBackend() { cancel(); }

std::string ReferenceBackend::device_name() const {
    return "CPU reference tracer (" + std::to_string(threads_) + " threads)";
}

void ReferenceBackend::set_scene(std::shared_ptr<const SceneSnapshot> scene) {
    std::lock_guard<std::mutex> lock(mutex_);
    if (!scene || scene == pending_scene_) return;
    pending_geometry_dirty_ |= scene->geometry_changed || scene->full_reset;
    pending_materials_dirty_ |= scene->materials_changed || scene->full_reset;
    pending_scene_ = std::move(scene);
}

void ReferenceBackend::set_settings(const RenderSettings& settings) {
    std::lock_guard<std::mutex> lock(mutex_);
    pending_settings_ = settings;
}

void ReferenceBackend::cancel() {
    cancel_.store(true);
    if (thread_.joinable()) thread_.join();
    cancel_.store(false);
    running_.store(false);
}

void ReferenceBackend::start(std::function<void(FrameBuffers&, bool)> on_frame) {
    cancel();
    running_.store(true);
    thread_ = std::thread([this, cb = std::move(on_frame)]() mutable {
        try {
            run(std::move(cb));
        } catch (...) {
            // Nothing may escape the render thread; the session keeps its last frame.
        }
        running_.store(false);
    });
}

ReferenceStats ReferenceBackend::stats() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return stats_;
}

void ReferenceBackend::prepare_world(std::shared_ptr<const SceneSnapshot> scene, bool geo, bool mat) {
    if (!scene) scene = std::make_shared<SceneSnapshot>();
    if (world_ && !geo && !mat) {
        world_->setup_environment(scene->environment);
        return;
    }
    auto w = std::make_unique<World>();
    w->setup_environment(scene->environment);

    // Materials: index 0 is the default.
    std::unordered_map<uint32_t, uint32_t> mat_index;
    w->mats.push_back(MatRec{});
    for (const auto& [id, m] : scene->materials) {
        MatRec r;
        r.base = v3(m.base_color);
        r.metallic = std::clamp(m.metallic, 0.0f, 1.0f);
        r.roughness = std::clamp(m.roughness, 0.0f, 1.0f);
        r.specular = std::clamp(m.specular, 0.0f, 1.0f);
        r.transmission = std::clamp(m.transmission, 0.0f, 1.0f);
        r.alpha = std::clamp(m.alpha, 0.0f, 1.0f);
        r.emission = v3(m.emission_color) * m.emission_strength;
        r.shadow_transparent = r.transmission >= 0.5f || r.alpha < 0.5f;
        r.own_shader = m.transmission > 0 || m.alpha < 1 || (m.emission_strength > 0 && m.emission_color != std::array<float, 3>{0, 0, 0});
        for (const Texture& t : m.textures)
            r.own_shader |= t.slot == RS_TEX_ALPHA || t.slot == RS_TEX_TRANSMISSION;
        r.glass = m.transmission >= 0.4f;
        mat_index[id] = uint32_t(w->mats.size());
        w->mats.push_back(r);
    }

    // Unique meshes used by visible instances: reuse cached BLAS, build the rest.
    struct Pending {
        uint64_t id;
        const Instance* inst;
        std::shared_ptr<const Mesh> mesh;
    };
    std::vector<Pending> visible;
    visible.reserve(scene->instances.size());
    for (const auto& [id, inst] : scene->instances) {
        if (!inst.visible) continue;
        auto lit = scene->layers.find(inst.layer_id);
        if (lit != scene->layers.end() && !lit->second.visible) continue;
        auto mit = scene->meshes.find(inst.mesh_id);
        if (mit == scene->meshes.end() || !mit->second) continue; // dangling mesh id: skip
        visible.push_back({id, &inst, mit->second});
    }
    // Deterministic order regardless of hash-map iteration order.
    std::sort(visible.begin(), visible.end(), [](const Pending& a, const Pending& b) { return a.id < b.id; });
    std::unordered_map<const Mesh*, std::shared_ptr<MeshBvh>> next;
    std::vector<std::shared_ptr<const Mesh>> to_build;
    for (const auto& p : visible) {
        const Mesh* key = p.mesh.get();
        if (next.count(key)) continue;
        auto cit = blas_cache_.find(key);
        if (cit != blas_cache_.end()) {
            next[key] = cit->second;
        } else {
            next[key] = nullptr;
            to_build.push_back(p.mesh);
        }
    }
    std::vector<std::shared_ptr<MeshBvh>> built(to_build.size());
    parallel_for(uint32_t(to_build.size()), [&](uint32_t i) { built[i] = MeshBvh::build(to_build[i]); }, threads_);
    for (size_t i = 0; i < built.size(); ++i) next[to_build[i].get()] = built[i];
    uint64_t tri_count = 0;
    for (const auto& [k, b] : next) {
        tri_count += b->tris.size();
        w->blas_refs.push_back(b);
    }

    // Instance records + top-level BVH.
    std::vector<Aabb> boxes;
    boxes.reserve(visible.size());
    w->inst.reserve(visible.size());
    for (const auto& p : visible) {
        const MeshBvh* blas = next.at(p.mesh.get()).get();
        if (!blas || blas->tris.empty()) continue;
        InstRec r;
        if (!make_xforms(p.inst->transform, r.to_world, r.to_object)) continue;
        r.blas = blas;
        auto mi = mat_index.find(p.inst->material_id);
        r.mat = mi == mat_index.end() ? 0 : mi->second;
        auto li = scene->layers.find(p.inst->layer_id);
        r.layer_color = li == scene->layers.end() ? Vec3{0.8f, 0.8f, 0.8f} : v3(li->second.color);
        if (li != scene->layers.end()) r.ghost = li->second.ghost, r.glazing = li->second.glazing;
        r.object_index = float(p.inst->object_index);
        r.cast_shadows = p.inst->cast_shadows;
        r.key = p.id;
        const Aabb ob = blas->bvh.bounds();
        Aabb wb;
        for (int c = 0; c < 8; ++c)
            wb.grow(r.to_world.point({c & 1 ? ob.hi.x : ob.lo.x, c & 2 ? ob.hi.y : ob.lo.y, c & 4 ? ob.hi.z : ob.lo.z}));
        boxes.push_back(wb);
        w->inst.push_back(r);
    }
    w->tlas.build(boxes, 2);
    // Everything above built into locals; publish world and cache together
    // (no-throw moves), so a failure leaves the previous world intact.
    world_ = std::move(w);
    blas_cache_ = std::move(next); // drops BLAS of meshes no longer used

    std::lock_guard<std::mutex> lock(mutex_);
    stats_.mesh_bvh_count = uint32_t(blas_cache_.size());
    stats_.mesh_bvh_builds += uint32_t(to_build.size());
    stats_.instance_count = uint32_t(world_->inst.size());
    stats_.triangle_count = tri_count;
}

namespace {

struct CameraRays {
    Vec3 eye, f, r, u;
    bool ortho = false;
    float tan_half = 0.36f, ortho_h = 10, shift_x = 0, shift_y = 0, nearc = 0, farc = kInf;
    float w = 1, h = 1;

    void setup(const Camera& c, uint32_t width, uint32_t height) {
        eye = v3(c.eye);
        f = normalize(v3(c.target) - eye);
        r = normalize(cross(f, v3(c.up)));
        u = cross(r, f);
        ortho = c.projection == RS_PROJ_PARALLEL;
        tan_half = float(std::tan(c.fov_y_deg * 0.5 * 3.14159265358979 / 180.0));
        ortho_h = float(c.ortho_height);
        shift_x = float(c.lens_shift[0]);
        shift_y = float(c.lens_shift[1]);
        nearc = float(std::max(0.0, c.near_clip));
        farc = c.far_clip > 0 && c.far_clip < 1e30 ? float(c.far_clip) : kInf;
        w = float(width);
        h = float(height);
    }
    // px, py in pixels from the top-left corner.
    Ray generate(float px, float py) const {
        const float X = (px - 0.5f * w) / h + shift_x; // frame-height units
        const float Y = (0.5f * h - py) / h + shift_y;
        Ray ray;
        if (ortho) {
            ray.o = eye + r * (X * ortho_h) + u * (Y * ortho_h);
            ray.d = f;
            ray.tmin = nearc;
            ray.tmax = farc;
        } else {
            Vec3 d = f + r * (X * 2.0f * tan_half) + u * (Y * 2.0f * tan_half);
            const float len = length(d);
            ray.o = eye;
            ray.d = d / len;
            ray.tmin = nearc * len;
            ray.tmax = farc * len;
        }
        return ray;
    }
};

struct PixelSample {
    Vec3 color, albedo, normal;
    float depth = kInf, ao = 1, id = -1;
    float matte = 0; // transparent film: the ground's shadow opacity (ground_matte.h)
    // Transparent film: coverage of a camera ray that left the scene through
    // see-through surfaces (glass, cut-outs, x-ray shells); -1 = not such a ray.
    float alpha = -1;
    // Resin over a transparent film: what such a ray lets through of the
    // backdrop, per channel (FrameBuffers::transmit).
    Vec3 transmit{};
};

Vec3 random_unit(Rng& rng) {
    const float z = 1.0f - 2.0f * rng.uniform();
    const float r = std::sqrt(std::max(0.0f, 1.0f - z * z));
    const float phi = 2.0f * kPi * rng.uniform();
    return {r * std::cos(phi), r * std::sin(phi), z};
}

Vec3 clamp_contrib(Vec3 c, float m) {
    const float mx = max_comp(c);
    return mx > m ? c * (m / mx) : c;
}

// ---- API 0.7 modes: approximations of the Cycles backend's shading
// (cycles_materials.cpp build_mode_graph); same colours and tone levels.

Vec3 mode_background(rs_mode m) {
    if (m == RS_MODE_TOON) return {0.80f, 0.85f, 0.90f};
    if (m == RS_MODE_XRAY) return {0.006f, 0.010f, 0.022f};
    if (m == RS_MODE_AO) return {0.78f, 0.80f, 0.83f};
    return {1, 1, 1};
}

Vec3 default_clay(rs_mode m) {
    if (m == RS_MODE_RESIN) return v3(kDefaultResinTint);
    return m == RS_MODE_XRAY ? Vec3{0.62f, 0.80f, 1.0f} : Vec3{0.80f, 0.77f, 0.71f};
}

// Toon tone of band k per channel (key_light.h, as the Cycles backend).
Vec3 toon_level(uint32_t bands, uint32_t k) {
    const auto l = toon::level(bands, k);
    return {l[0], l[1], l[2]};
}

// Hue and saturation (x 0.8) at full brightness: the x-ray glow tint.
Vec3 bright_hue(Vec3 c) {
    const float mx = max_comp(c), mn = std::min(c.x, std::min(c.y, c.z));
    if (mx <= 1e-6f) return {1, 1, 1};
    const float s = (mx - mn) / mx * 0.8f;
    const Vec3 n = c / mx; // value 1, original saturation
    // Scale the distance from white by the reduced saturation.
    const float s0 = (mx - mn) / mx;
    const float k = s0 > 1e-6f ? s / s0 : 0.0f;
    return Vec3{1, 1, 1} + (n - Vec3{1, 1, 1}) * k;
}

} // namespace

void ReferenceBackend::run(std::function<void(FrameBuffers&, bool)> on_frame) {
    const auto t_start = clock_t_::now();
    RenderSettings st;
    std::shared_ptr<const SceneSnapshot> scene;
    bool geo, mat;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        st = pending_settings_;
        scene = pending_scene_;
        geo = pending_geometry_dirty_;
        mat = pending_materials_dirty_;
        pending_geometry_dirty_ = pending_materials_dirty_ = false;
    }
    try {
        prepare_world(scene, geo, mat);
    } catch (...) {
        // Not built: keep the change pending so the next start() rebuilds.
        std::lock_guard<std::mutex> lock(mutex_);
        pending_geometry_dirty_ |= geo;
        pending_materials_dirty_ |= mat;
        throw;
    }
    const double build_ms = ms_since(t_start);
    {
        std::lock_guard<std::mutex> lock(mutex_);
        stats_.scene_build_ms = build_ms;
        stats_.first_frame_ms = 0;
        stats_.samples = 0;
        stats_.render_ms = 0;
    }
    if (cancel_.load()) return;
    if (st.mode == RS_MODE_MUTED) world_->setup_environment(muted_sky());
    // AO mode is all occlusion. Resin casts no shadows: light soaks through the cast.
    world_->shadows = (st.shadows || st.mode == RS_MODE_AO) && st.mode != RS_MODE_RESIN;
    const World& world = *world_;

    const float scale = (st.preview_scale > 0 && st.preview_scale <= 1) ? st.preview_scale : 1.0f;
    const uint32_t W = std::max(1u, uint32_t(std::lround(st.width * scale)));
    const uint32_t H = std::max(1u, uint32_t(std::lround(st.height * scale)));
    const size_t npix = size_t(W) * H;
    CameraRays cam;
    cam.setup(scene ? scene->camera : Camera{}, W, H);
    rs_mode mode = st.mode;
    if (mode == RS_MODE_MUTED) mode = RS_MODE_PHOTO;
    const bool photo = mode == RS_MODE_PHOTO;
    const bool ao_mode = mode == RS_MODE_AO, toon = mode == RS_MODE_TOON, xray = mode == RS_MODE_XRAY;
    const bool stylised = ao_mode || toon || xray;
    // Resin: Photo's light, every surface a resin layer (cycles_materials.cpp resin_surface).
    const bool resin = mode == RS_MODE_RESIN;
    const float resin_global = std::clamp(st.resin_opacity, 0.0f, 1.0f);
    // Sketch and Blueprint shade like Line (the display stage draws them).
    const bool line_like = mode == RS_MODE_LINE || mode == RS_MODE_SKETCH || mode == RS_MODE_BLUEPRINT;
    // Stylised modes and Resin: every loop step is a surface layer (glass, cut-outs, x-ray shells).
    const int max_depth = photo ? 8 : resin ? 64 : xray ? 96 : stylised ? 24 : 3;
    const float ao_dist = st.ao_distance > 0 ? st.ao_distance : 1.0f;
    const float ao_strength = std::clamp(st.ao_strength > 0 ? st.ao_strength : 1.0f, 0.25f, 4.0f);
    const uint32_t bands = std::clamp(st.toon_bands ? st.toon_bands : 3u, 2u, 5u);
    const Vec3 clay = st.clay_color == std::array<float, 3>{0, 0, 0} ? default_clay(mode) : v3(st.clay_color);
    // The toon key light (key_light.h): a direction, or a point near the camera.
    const keylight::KeyLight kl = toon && scene ? keylight::key_light(*scene, st.toon_light) : keylight::KeyLight{};
    const Vec3 key_dir = normalize(Vec3{float(kl.direction[0]), float(kl.direction[1]), float(kl.direction[2])});
    const Vec3 key_pos{float(kl.position[0]), float(kl.position[1]), float(kl.position[2])};
    // Direction to the key light and how far shadow rays go.
    auto key_at = [&](Vec3 p, float& tmax) {
        if (!kl.point) {
            tmax = kInf;
            return key_dir;
        }
        const Vec3 d = key_pos - p;
        tmax = length(d);
        return tmax > 0 ? d / tmax : key_dir;
    };
    const Vec3 bg_colour = mode_background(mode);
    // AO and Toon ground (RS_RENDER_GROUND): a plane under the model. Over a
    // transparent film it is invisible and leaves only its shadow in alpha
    // (ground_matte.h); Photo then gets one too, as the Cycles backend's
    // shadow catcher (the document ground of an opaque Photo is not modelled).
    const bool shadow_ground = st.transparent && (ao_mode || toon || st.mode == RS_MODE_PHOTO);
    const bool ground = (ao_mode || toon || shadow_ground) && st.ground && !world.inst.empty();
    float ground_z = 0, ground_r = 0;
    Vec3 ground_c{};
    if (ground) {
        const Aabb b = world.tlas.bounds();
        ground_z = scene && scene->environment.ground_mode == 1 ? float(scene->environment.ground_elevation) : b.lo.z - 1e-4f;
        ground_c = (b.lo + b.hi) * 0.5f;
        ground_r = ground::half_size(b.hi.x - b.lo.x, b.hi.y - b.lo.y, b.hi.z - b.lo.z);
    }
    // The colour a surface takes in the override and stylised modes.
    // AO and Toon lay the material or layer colour over the clay colour at
    // color_amount (fade_over_clay, backend.h); ghosts keep their glass colour.
    const float color_amount = (ao_mode || toon) && (st.surface == RS_SURFACE_MATERIAL || st.surface == RS_SURFACE_LAYER)
                                   ? std::clamp(st.color_amount, 0.0f, 1.0f)
                                   : 1.0f;
    auto faded = [&](Vec3 c) {
        if (color_amount >= 1.0f) return c;
        return Vec3{fade_over_clay(clay.x, c.x, color_amount), fade_over_clay(clay.y, c.y, color_amount),
                    fade_over_clay(clay.z, c.z, color_amount)};
    };
    const Vec3 ghost_colour{.68f, .84f, .94f};
    auto surface_colour = [&](const InstRec& ir, const MatRec& m) {
        // Resin: a ghosted layer stays its pale glass whatever the surface, as
        // in the Cycles backend, which keeps its ghost material there.
        if (resin && ir.ghost) return ghost_colour;
        if (st.surface == RS_SURFACE_CLAY) return clay;
        if (st.surface == RS_SURFACE_LAYER) return faded(ir.layer_color);
        return ir.ghost ? ghost_colour : faded(m.base);
    };

    FrameBuffers fb;
    fb.width = W, fb.height = H;
    fb.color.assign(npix * 4, 0.0f);
    fb.albedo.assign(npix * 4, 0.0f);
    fb.normal.assign(npix * 4, 0.0f);
    fb.depth.assign(npix, kInf);
    fb.ao.assign(npix, 1.0f);
    fb.object_id.assign(npix, -1.0f);
    std::vector<float> acc(npix * 4, 0.0f);   // rgb + ao
    std::vector<float> acc_aux(npix * 6, 0.0f); // albedo rgb + normal xyz
    std::vector<float> coverage(st.transparent ? npix : 0);
    const bool tinted = resin && st.transparent; // FrameBuffers::transmit
    std::vector<float> acc_transmit(tinted ? npix * 3 : 0, 0.0f);
    if (tinted) fb.transmit.assign(npix * 3, 0.0f);

    auto trace = [&](uint32_t x, uint32_t y, uint32_t sample) {
        Rng rng((uint64_t(sample) << 32) ^ (uint64_t(y) * W + x));
        const float jx = sample == 0 ? 0.5f : rng.uniform();
        const float jy = sample == 0 ? 0.5f : rng.uniform();
        Ray ray = cam.generate(float(x) + jx, float(y) + jy);
        PixelSample out;
        Vec3 T{1, 1, 1};
        bool last_specular = true;
        bool camera_ray = true; // still the camera ray: only passed straight through surfaces
        for (int depth = 0; depth < max_depth; ++depth) {
            Hit hit;
            const bool hit_scene = world.intersect(ray.o, ray.d, ray.tmin, ray.tmax, hit);
            if (ground) {
                // Ground plane: shaded like an opaque surface of the background
                // colour; no object id (it belongs to the background).
                const float tg = std::fabs(ray.d.z) > 1e-8f ? (ground_z - ray.o.z) / ray.d.z : -1.0f;
                const Vec3 pg = ray.o + ray.d * tg;
                if (tg > ray.tmin && (!hit_scene || tg < hit.t) && tg < ray.tmax &&
                    std::fabs(pg.x - ground_c.x) < ground_r && std::fabs(pg.y - ground_c.y) < ground_r) {
                    const Vec3 n{0, 0, ray.d.z < 0 ? 1.0f : -1.0f};
                    const Vec3 po = pg + n * (5e-5f * std::max(1.0f, max_comp(vmax(pg, -pg))));
                    if (shadow_ground) {
                        // Shadow only: the share of the light the model takes
                        // away (1 - shadowed / unshadowed), black, faded with
                        // distance. AO: the occlusion; Toon: the shade band;
                        // Photo: sun and sky.
                        float lit = 1;
                        auto lum = [](Vec3 v) { return 0.2126f * v.x + 0.7152f * v.y + 0.0722f * v.z; };
                        if (ao_mode) {
                            int open = 0;
                            for (int k = 0; k < 4; ++k)
                                open += !world.occluded(po, cosine_hemisphere(n, rng.uniform(), rng.uniform()), 0.0f, ao_dist, true, true);
                            lit = std::pow(float(open) / 4.0f, ao_strength);
                        } else if (toon) {
                            float kt;
                            const Vec3 key = key_at(po, kt);
                            const Vec3 shade = toon_level(2, 0);
                            if (dot(n, key) > 0 && world.occluded(po, key, 0.0f, kt, true, true))
                                lit = (shade.x + shade.y + shade.z) / 3.0f;
                        } else {
                            float sky = 0, sky_seen = 0; // four sky rays, as the AO ground
                            for (int k = 0; k < 4; ++k) {
                                const Vec3 sd = cosine_hemisphere(n, rng.uniform(), rng.uniform());
                                const float l = lum(world.sky(sd, false)) * (kPi / 4.0f);
                                sky += l;
                                if (!world.occluded(po, sd, 0.0f, kInf, true)) sky_seen += l;
                            }
                            float sun = 0, sun_seen = 0;
                            const float c = dot(n, world.sun_dir);
                            if (world.env.kind == RS_ENV_SUN_SKY && world.env.sun_strength > 0 && c > 0) {
                                sun = lum(world.sun_color) * world.env.sun_strength * c;
                                sun_seen = world.occluded(po, world.sun_dir, 0.0f, kInf, true) ? 0.0f : sun;
                            }
                            lit = sky + sun > 0 ? (sky_seen + sun_seen) / (sky + sun) : 1.0f;
                        }
                        const float fade = ground::shadow_fade(std::hypot(pg.x - ground_c.x, pg.y - ground_c.y), ground_r);
                        out.matte = max_comp(T) * (1.0f - lit) * fade;
                        break;
                    }
                    float shade = 1;
                    if (ao_mode) {
                        int open = 0;
                        for (int k = 0; k < 4; ++k)
                            open += !world.occluded(po, cosine_hemisphere(n, rng.uniform(), rng.uniform()), 0.0f, ao_dist, true, true);
                        shade = std::pow(float(open) / 4.0f, ao_strength);
                        out.color += T * bg_colour * shade;
                    } else {
                        float kt;
                        const Vec3 key = key_at(po, kt);
                        const bool dark = dot(n, key) <= 0 || world.occluded(po, key, 0.0f, kt, true, true);
                        out.color += T * bg_colour * (dark ? toon_level(2, 0) : Vec3{1, 1, 1});
                    }
                    break;
                }
            }
            if (!hit_scene) {
                if (depth == 0 && st.transparent) {
                    out.transmit = {1, 1, 1};
                    break;
                }
                if (camera_ray && st.transparent) {
                    // Through glass, a cut-out or x-ray shells and out of the scene:
                    // no background here either, and only what those surfaces hold
                    // back counts as coverage, so a backdrop shows through them.
                    // Resin layers are tinted: coverage is the mean they hold back
                    // (as Cycles' film), and the tint goes to the transmit buffer.
                    const float through = resin ? (T.x + T.y + T.z) / 3.0f : max_comp(T);
                    out.alpha = std::clamp(1.0f - through, 0.0f, 1.0f);
                    out.transmit = T;
                    break;
                }
                Vec3 bg = line_like ? Vec3{1, 1, 1} : stylised ? bg_colour : world.sky(ray.d, last_specular);
                Vec3 c = T * bg;
                out.color += depth > 0 ? clamp_contrib(c, 32.0f) : c;
                break;
            }
            const InstRec& ir = world.inst[hit.inst];
            const Vec3 p = ray.o + ray.d * hit.t;
            Vec3 ng = normalize(ir.to_object.transpose_vector(ir.blas->geometric_normal(hit.prim)));
            Vec3 ns = normalize(ir.to_object.transpose_vector(ir.blas->normal(hit)));
            if (dot(ng, ray.d) > 0) ng = -ng;
            if (dot(ns, ng) < 0) ns = -ns;
            const float eps = 5e-5f * std::max(1.0f, max_comp(vmax(p, -p)));
            const Vec3 p_out = p + ng * eps;
            const MatRec& m = world.mats[ir.mat];

            // Photo white model: opaque surfaces take the override colour as a
            // matte diffuse; glass, cut-outs, emitters and ghosts keep their own.
            const bool override_surface = photo && st.surface != RS_SURFACE_MATERIAL && !m.own_shader && !ir.ghost;
            Vec3 albedo = line_like ? ir.layer_color
                          : (stylised || resin || override_surface) ? surface_colour(ir, m)
                          : (photo ? m.base : Vec3{0.8f, 0.8f, 0.8f});
            if (depth == 0) {
                out.albedo = albedo;
                out.normal = ns;
                out.depth = hit.t;
                out.id = ir.object_index;
                Vec3 ad = cosine_hemisphere(ns, rng.uniform(), rng.uniform());
                out.ao = world.occluded(p_out, ad, 0.0f, ao_dist, photo || stylised, stylised) ? 0.0f : 1.0f;
                if (line_like) {
                    out.color = ir.layer_color * out.ao;
                    break;
                }
            }
            if (stylised) {
                const Vec3 c = albedo;
                const Ray through{p - ng * eps, ray.d, 0.0f, kInf};
                if (m.alpha < 1.0f && rng.uniform() >= m.alpha) { // cut-out
                    ray = through;
                    continue;
                }
                const bool glass = m.glass || ir.ghost || ir.glazing;
                if (xray) {
                    // See-through shell, glowing at grazing angles.
                    const float f = 1.0f - std::fabs(dot(ns, ray.d));
                    float glow = 0.85f * std::pow(f, 6.0f) + 0.014f;
                    if (glass) glow *= 0.5f;
                    const Vec3 g = st.surface == RS_SURFACE_CLAY ? clay : bright_hue(c);
                    out.color += T * g * glow;
                    T *= std::clamp(0.96f - 0.35f * f * f, 0.0f, 1.0f);
                    ray = through;
                    continue;
                }
                if (glass) { // faint (AO) or light (Toon) tint, mostly see-through
                    Vec3 tint = st.surface == RS_SURFACE_CLAY && !ir.ghost ? Vec3{0.80f, 0.88f, 0.94f} : lerp(c, {1, 1, 1}, 0.5f);
                    if (toon) tint = lerp(tint, {1, 1, 1}, 0.3f);
                    const float a = ao_mode ? 0.15f : 0.3f;
                    out.color += T * tint * a;
                    T *= 1.0f - a;
                    ray = through;
                    continue;
                }
                if (ao_mode) {
                    int open = 0;
                    for (int k = 0; k < 4; ++k)
                        open += !world.occluded(p_out, cosine_hemisphere(ns, rng.uniform(), rng.uniform()), 0.0f, ao_dist, true, true);
                    out.color += T * c * std::pow(float(open) / 4.0f, ao_strength);
                } else { // toon: flat bands from the key light, hard cast shadows
                    float kt;
                    const Vec3 key = key_at(p_out, kt);
                    const float nl = dot(ns, key);
                    uint32_t band = 0;
                    if (dot(ng, key) > 0 && !world.occluded(p_out, key, 0.0f, kt, true, true))
                        for (uint32_t k = 1; k < bands; ++k)
                            if (nl > toon::threshold(bands, k)) band = k;
                    out.color += T * c * toon_level(bands, band);
                }
                break;
            }
            if (resin) {
                // Cut-outs pass straight through; otherwise the clear coat, the
                // tinted see-through part or the plastic body, by the same
                // opacity as the Cycles graph (backend.h). The body's
                // translucency is left out.
                const Ray through{p - ng * eps, ray.d, 0.0f, kInf};
                if (!ir.ghost && m.alpha < 1.0f && rng.uniform() >= m.alpha) {
                    ray = through;
                    continue;
                }
                const float facing = 1.0f - std::fabs(dot(ns, ray.d));
                constexpr float kCoatF0 = 0.04f; // IOR 1.5, as the Cycles coat
                if (rng.uniform() < kCoatF0 + (1.0f - kCoatF0) * std::pow(facing, 5.0f)) {
                    const Vec3 refl = ray.d - ns * (2.0f * dot(ray.d, ns));
                    const Vec3 dir = normalize(refl + random_unit(rng) * 0.0036f); // roughness 0.06
                    if (dot(dir, ng) <= 0) break;
                    ray = {p_out, dir, 0.0f, kInf};
                    last_specular = true;
                    camera_ray = false;
                    continue;
                }
                const float transmission = ir.ghost || ir.glazing ? 1.0f : m.transmission;
                const float opacity =
                    resin_edge_opacity(resin_layer_opacity(resin_opacity(resin_global, transmission)), facing);
                if (rng.uniform() >= opacity) {
                    T *= v3(resin_tint({albedo.x, albedo.y, albedo.z}, resin_pigment(resin_global, transmission)));
                    ray = through;
                    continue;
                }
            }
            if (photo && !override_surface) {
                out.color += T * m.emission;
                if (m.alpha < 1.0f && rng.uniform() >= m.alpha) { // cut-out: pass through
                    ray = {p - ng * eps, ray.d, 0.0f, kInf};
                    continue;
                }
                if (rng.uniform() < m.transmission * (1.0f - m.metallic)) { // thin glass approximation
                    T *= m.base;
                    ray = {p - ng * eps, ray.d, 0.0f, kInf};
                    last_specular = true;
                    continue;
                }
                const float cos_i = std::clamp(dot(ns, -ray.d), 0.0f, 1.0f);
                const float f0 = 0.08f * m.specular;
                const float fres = f0 + (1.0f - f0) * std::pow(1.0f - cos_i, 5.0f);
                const float p_spec = m.metallic + (1.0f - m.metallic) * fres;
                if (rng.uniform() < p_spec) {
                    const Vec3 refl = ray.d - ns * (2.0f * dot(ray.d, ns));
                    const float a = m.roughness * m.roughness;
                    const Vec3 dir = normalize(refl + random_unit(rng) * a);
                    if (dot(dir, ng) <= 0) break;
                    T *= lerp(Vec3{1, 1, 1}, m.base, m.metallic);
                    ray = {p_out, dir, 0.0f, kInf};
                    last_specular = a < 0.02f;
                    camera_ray = false;
                    continue;
                }
            }
            // Diffuse: next-event estimation towards the sun, then a cosine bounce.
            out.color += T * albedo * world.sun_light(p_out, ns, rng, photo || resin);
            Vec3 dir = cosine_hemisphere(ns, rng.uniform(), rng.uniform());
            if (dot(dir, ng) <= 0) break;
            T *= albedo;
            ray = {p_out, dir, 0.0f, kInf};
            last_specular = false;
            camera_ray = false;
            if (max_comp(T) < 1e-3f) break;
        }
        return out;
    };

    // ---- progressive tiled rendering
    constexpr uint32_t kTile = 32;
    const uint32_t tiles_x = (W + kTile - 1) / kTile, tiles_y = (H + kTile - 1) / kTile;
    const uint32_t ntiles = tiles_x * tiles_y;
    const uint32_t max_samples = st.max_samples ? st.max_samples : 0x7fffffffu;
    const uint32_t nthreads = std::max(1u, std::min(threads_, ntiles));

    std::atomic<uint32_t> next_tile{0};
    uint32_t samples_done = 0; // written only by the barrier completion
    bool publish = true, stop = false;
    auto last_publish = clock_t_::now();
    const auto t_render = clock_t_::now();

    auto render_tile = [&](uint32_t tile, uint32_t sample, bool resolve) {
        const uint32_t x0 = (tile % tiles_x) * kTile, y0 = (tile / tiles_x) * kTile;
        const uint32_t x1 = std::min(W, x0 + kTile), y1 = std::min(H, y0 + kTile);
        const float inv_n = 1.0f / float(sample + 1);
        for (uint32_t y = y0; y < y1; ++y) {
            for (uint32_t x = x0; x < x1; ++x) {
                const size_t i = size_t(y) * W + x;
                const PixelSample s = trace(x, y, sample);
                if (st.transparent) coverage[i] += s.alpha >= 0 ? s.alpha : s.id >= 0 ? 1.0f : s.matte;
                if (tinted) {
                    float* t = &acc_transmit[i * 3];
                    t[0] += s.transmit.x, t[1] += s.transmit.y, t[2] += s.transmit.z;
                    if (resolve) {
                        float* o = &fb.transmit[i * 3];
                        o[0] = t[0] * inv_n, o[1] = t[1] * inv_n, o[2] = t[2] * inv_n;
                    }
                }
                float* a = &acc[i * 4];
                a[0] += s.color.x, a[1] += s.color.y, a[2] += s.color.z, a[3] += s.ao;
                float* b = &acc_aux[i * 6];
                b[0] += s.albedo.x, b[1] += s.albedo.y, b[2] += s.albedo.z;
                b[3] += s.normal.x, b[4] += s.normal.y, b[5] += s.normal.z;
                if (sample == 0) {
                    fb.depth[i] = s.depth;
                    fb.object_id[i] = s.id;
                }
                if (resolve) {
                    float* c = &fb.color[i * 4];
                    c[0] = a[0] * inv_n, c[1] = a[1] * inv_n, c[2] = a[2] * inv_n;
                    c[3] = st.transparent ? coverage[i] * inv_n : 1.0f;
                    fb.ao[i] = a[3] * inv_n;
                    float* al = &fb.albedo[i * 4];
                    al[0] = b[0] * inv_n, al[1] = b[1] * inv_n, al[2] = b[2] * inv_n, al[3] = 1.0f;
                    const Vec3 n = normalize(Vec3{b[3], b[4], b[5]});
                    const bool bg = fb.object_id[i] < 0;
                    float* nn = &fb.normal[i * 4];
                    nn[0] = bg ? 0 : n.x, nn[1] = bg ? 0 : n.y, nn[2] = bg ? 0 : n.z, nn[3] = 1.0f;
                }
            }
        }
    };

    auto completion = [&]() noexcept {
        if (cancel_.load()) {
            stop = true;
            return;
        }
        ++samples_done;
        const bool final_pass = samples_done >= max_samples;
        if (publish) {
            fb.samples = samples_done;
            try {
                if (on_frame) on_frame(fb, false);
            } catch (...) {
            }
            last_publish = clock_t_::now();
            std::lock_guard<std::mutex> lock(mutex_);
            if (samples_done == 1) stats_.first_frame_ms = ms_since(t_start);
        }
        {
            std::lock_guard<std::mutex> lock(mutex_);
            stats_.samples = samples_done;
            stats_.render_ms = ms_since(t_render);
        }
        stop = final_pass;
        next_tile.store(0);
        const uint32_t upcoming = samples_done + 1;
        publish = upcoming <= 4 || upcoming >= max_samples ||
                  std::chrono::duration<double, std::milli>(clock_t_::now() - last_publish).count() >= 100.0;
    };
    // Threads are launched first and gated; the barrier is created for the number
    // that actually started, so a failed launch degrades instead of deadlocking
    // or destroying joinable threads (std::terminate).
    std::optional<std::barrier<decltype(completion)>> sync;
    std::mutex gate_mutex;
    std::condition_variable gate_cv;
    int gate = 0; // 0 = wait, 1 = go, -1 = abort

    auto worker = [&]() {
        while (!stop) {
            const uint32_t sample = samples_done;
            const bool resolve = publish;
            for (;;) {
                if (cancel_.load(std::memory_order_relaxed)) break;
                const uint32_t t = next_tile.fetch_add(1);
                if (t >= ntiles) break;
                render_tile(t, sample, resolve);
            }
            sync->arrive_and_wait();
        }
    };
    auto gated_worker = [&]() {
        {
            std::unique_lock<std::mutex> lock(gate_mutex);
            gate_cv.wait(lock, [&] { return gate != 0; });
            if (gate < 0) return;
        }
        worker();
    };
    std::vector<std::thread> pool;
    auto release = [&](int value) {
        {
            std::lock_guard<std::mutex> lock(gate_mutex);
            gate = value;
        }
        gate_cv.notify_all();
    };
    try {
        pool.reserve(nthreads - 1);
        for (uint32_t i = 1; i < nthreads; ++i) pool.emplace_back(gated_worker);
    } catch (...) {
        // Keep going with the threads that did start (possibly just this one).
    }
    try {
        sync.emplace(std::ptrdiff_t(pool.size() + 1), completion);
    } catch (...) {
        release(-1);
        for (auto& t : pool) t.join();
        throw;
    }
    release(1);
    worker();
    for (auto& t : pool) t.join();
}

std::unique_ptr<Backend> create_reference_backend_impl(const BackendCreateInfo& info) {
    return std::make_unique<ReferenceBackend>(info);
}

} // namespace rs::ref

namespace rs {
std::unique_ptr<Backend> create_reference_backend(const BackendCreateInfo& info, std::string* error) {
    try {
        return ref::create_reference_backend_impl(info);
    } catch (const std::exception& e) {
        if (error) *error = e.what();
        return nullptr;
    }
}
} // namespace rs
