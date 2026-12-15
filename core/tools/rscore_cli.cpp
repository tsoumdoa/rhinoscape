// rscore-cli: headless harness for the render core. Renders a synthetic test
// scene, or a scene file (--scene, see docs/scene-file.md), in a list of modes
// with any render settings, look and lighting from the C API, writes PNGs and
// prints timings. Links the core objects directly so it can report BVH stats.
// Run without arguments to render the synthetic scene in line and photo with
// the reference backend; run with --help for the full option list (usage()).
//
// PNGs are written as <out>/rscore_<backend>-<device>_<mode>[_<name>].png, and
// with --dump-passes also ..._<mode>[_<name>]_<pass>.png for each pass the
// backend produced (depth, normal, albedo, ao, objectid).
// Exit codes: 0 success, 1 render / file failure, 2 bad arguments.
#include "png_write.h"
#include "scene_file.h"
#include "test_scene.h"

#include "backends/reference/reference_backend.h"
#include "session.h"
#include "device_select.h"
#ifdef RS_WITH_CYCLES
#include "backends/cycles/cycles_backend.h"
#endif

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <mutex>
#include <optional>
#include <sstream>
#include <string>
#include <vector>

namespace {

using clk = std::chrono::steady_clock;
double ms(clk::time_point a, clk::time_point b) { return std::chrono::duration<double, std::milli>(b - a).count(); }

struct Waiter {
    std::mutex m;
    std::condition_variable cv;
    bool first = false, done = false;
    clk::time_point t_first;
    uint32_t samples = 0;
};

void RS_CALL on_frame(void* user, const rs_frame_info* info) {
    auto* w = static_cast<Waiter*>(user);
    std::lock_guard<std::mutex> lock(w->m);
    if (!w->first) {
        w->first = true;
        w->t_first = clk::now();
    }
    w->samples = info->samples;
    if (info->converged) w->done = true;
    w->cv.notify_all();
}

struct ModeName {
    rs_mode mode;
    const char* name;
};
constexpr ModeName kModes[] = {{RS_MODE_PHOTO, "photo"}, {RS_MODE_CLAY, "clay"},       {RS_MODE_LINE, "line"},
                               {RS_MODE_MUTED, "muted"}, {RS_MODE_AO, "ao"},           {RS_MODE_TOON, "toon"},
                               {RS_MODE_SKETCH, "sketch"}, {RS_MODE_BLUEPRINT, "blueprint"}, {RS_MODE_XRAY, "xray"},
                               {RS_MODE_RESIN, "resin"}};

const char* mode_name(rs_mode m) {
    for (const auto& k : kModes)
        if (k.mode == m) return k.name;
    return "?";
}

const char* device_short(rs_device_kind d) {
    switch (d) {
    case RS_DEVICE_CPU: return "cpu";
    case RS_DEVICE_HIP: return "hip";
    case RS_DEVICE_HIPRT: return "hiprt";
    case RS_DEVICE_CUDA: return "cuda";
    case RS_DEVICE_OPTIX: return "optix";
    case RS_DEVICE_ONEAPI: return "oneapi";
    case RS_DEVICE_METAL: return "metal";
    default: return "auto";
    }
}
const char* denoiser_name(rs_denoiser_device d) {
    switch (d) {
    case RS_DENOISE_OFF: return "off";
    case RS_DENOISE_CPU: return "OIDN CPU";
    case RS_DENOISE_GPU: return "OIDN GPU";
    default: return "auto";
    }
}

int list_devices() {
    for (rs_backend_kind b : {RS_BACKEND_REFERENCE, RS_BACKEND_CYCLES}) {
        if (!rs_backend_available(b)) continue;
        uint32_t n = 0;
        rs_device_count(b, &n);
        std::printf("%s:\n", b == RS_BACKEND_CYCLES ? "cycles" : "reference");
        for (uint32_t i = 0; i < n; ++i) {
            rs_device_info d{};
            d.struct_size = sizeof d;
            if (rs_device_get(b, i, &d) != RS_OK) continue;
            std::printf("  [%u] %-6s %s  (id %s)\n", i, device_short(d.kind), d.name, d.id);
        }
    }
    return 0;
}

const char* const kUsage =
    "usage: rscore-cli [options]\n"
    "Scene and session:\n"
    "  --scene FILE.rsscene         render this scene file instead of the synthetic scene\n"
    "  --grid XxY                   synthetic scene: chair grid (default 40x50)\n"
    "  --camera ex,ey,ez,tx,ty,tz   override the camera eye and target\n"
    "  --backend reference|cycles|auto   (default reference)\n"
    "  --device auto|cpu|hip|hiprt|cuda|optix|oneapi|metal\n"
    "  --denoiser auto|off|cpu|gpu  --threads N  --list-devices\n"
    "Output:\n"
    "  --modes M1,M2,...            photo,clay,line,muted,ao,toon,sketch,blueprint,xray,resin\n"
    "                               (default line,photo)\n"
    "  --samples N  --width W  --height H   (default 32, 1280x720; with --scene and no --height the\n"
    "                               height follows the file's viewport aspect)\n"
    "  --out DIR  --name SUFFIX     files are <DIR>/rscore_<backend>-<device>_<mode>[_<SUFFIX>].png\n"
    "  --dump-passes                also write the depth, normal, albedo, ao and objectid passes\n"
    "  --look-repeat N              re-run the display stage N times on the final frame, print the median\n"
    "  --timeout SECONDS            give up on a render after this long (default 600)\n"
    "Render settings:\n"
    "  --surface material|clay|layer  --clay-color r,g,b  --ao-distance D  --ao-strength S\n"
    "  --toon-bands N  --toon-light sun|camera  --edge-radius R  --color-amount A\n"
    "  --resin-opacity A            resin: 0..1, clear jelly to solid plastic (default 0.5)\n"
    "  --transparent  --no-shadows  --no-lamps  --no-portals  --ground  --soft-edges  --preview\n"
    "  --ao-overlay                 contact shading over Photo, Muted and Toon (--ao-distance, --ao-strength)\n"
    "Look (defaults per mode when none is given; each one given overrides that default):\n"
    "  --exposure EV  --no-auto-exposure  --view agx|standard  --white-balance K  --contrast C\n"
    "  --saturation S  --vignette V  --grain G  --haze H  --glare G  --line-weight W  --outline O\n"
    "  --backdrop r,g,b (solid) | r,g,b,r2,g2,b2 (gradient, top to bottom; use with --transparent)\n"
    "Lighting (applied after the scene; default: the scene's own environment):\n"
    "  --sun x,y,z (towards the sun; selects sun+sky)  --sun-strength S  --sky-strength S\n"
    "  --sun-angle DEG  --uniform r,g,b (uniform sky)  --hdri PATH  --hdri-rotation DEG\n";

int usage(const std::string& msg = {}) {
    if (!msg.empty()) std::fprintf(stderr, "rscore-cli: %s\n", msg.c_str());
    std::fputs(kUsage, stderr);
    return 2;
}

// Strict number parsing: the whole string must be one finite number.
bool parse_double(const char* s, double& out) {
    if (!s || !*s) return false;
    char* end = nullptr;
    out = std::strtod(s, &end);
    return end && *end == '\0' && std::isfinite(out);
}
bool parse_float(const char* s, float& out) {
    double d;
    if (!parse_double(s, d)) return false;
    out = float(d);
    return true;
}
bool parse_u32(const char* s, uint32_t& out) {
    if (!s || !*s || *s == '-') return false;
    char* end = nullptr;
    const unsigned long long v = std::strtoull(s, &end, 10);
    if (!end || *end != '\0' || v > 0xFFFFFFFFull) return false;
    out = uint32_t(v);
    return true;
}
// Comma-separated list of finite numbers.
bool parse_list(const char* s, std::vector<double>& out) {
    out.clear();
    if (!s) return false;
    std::stringstream ss(s);
    std::string item;
    while (std::getline(ss, item, ',')) {
        double d;
        if (!parse_double(item.c_str(), d)) return false;
        out.push_back(d);
    }
    return !out.empty();
}

struct LookOptions {
    std::optional<float> exposure, white_balance, contrast, saturation, vignette, grain, haze, glare, line_weight,
        outline;
    std::optional<rs_view_transform> view;
    bool no_auto_exposure = false;
    uint32_t backdrop = RS_BACKDROP_NONE;
    float backdrop_color[3] = {}, backdrop_color2[3] = {};
};

rs_look_desc make_look(rs_mode mode, const LookOptions& o) {
    rs_look_desc look = rs::default_look();
    if (mode == RS_MODE_LINE) { // today's per-mode default
        look.view = RS_VIEW_STANDARD;
        look.auto_exposure = 0;
    }
    if (o.view) look.view = *o.view;
    if (o.no_auto_exposure) look.auto_exposure = 0;
    if (o.exposure) look.exposure_ev = *o.exposure;
    if (o.white_balance) look.white_balance_k = *o.white_balance;
    if (o.contrast) look.contrast = *o.contrast;
    if (o.saturation) look.saturation = *o.saturation;
    if (o.vignette) look.vignette = *o.vignette;
    if (o.grain) look.grain = *o.grain;
    if (o.haze) look.haze = *o.haze;
    if (o.glare) look.glare = *o.glare;
    if (o.line_weight) look.line_weight = *o.line_weight;
    if (o.outline) look.outline = *o.outline;
    look.backdrop = o.backdrop;
    for (int i = 0; i < 3; ++i) look.backdrop_color[i] = o.backdrop_color[i], look.backdrop_color2[i] = o.backdrop_color2[i];
    return look;
}

struct LightOptions {
    std::optional<std::array<double, 3>> sun;
    std::optional<std::array<float, 3>> uniform;
    std::optional<float> sun_strength, sky_strength, sun_angle, hdri_rotation;
    std::optional<std::string> hdri;
    bool any() const {
        return sun || uniform || sun_strength || sky_strength || sun_angle || hdri_rotation || hdri;
    }
};

// Applies the lighting overrides to `env` (the scene's environment). The
// kind follows the most specific option: --hdri, else --uniform, else --sun.
void apply_lighting(rs_scene::Environment& env, const LightOptions& o) {
    auto& d = env.desc;
    if (o.hdri) {
        d.kind = RS_ENV_HDRI;
        env.hdri_path = *o.hdri;
    } else if (o.uniform) {
        d.kind = RS_ENV_UNIFORM;
        for (int i = 0; i < 3; ++i) d.sky_color[i] = (*o.uniform)[i];
    } else if (o.sun) {
        d.kind = RS_ENV_SUN_SKY;
    }
    if (o.sun)
        for (int i = 0; i < 3; ++i) d.sun_direction[i] = (*o.sun)[i];
    if (o.sun_strength) d.sun_strength = *o.sun_strength;
    if (o.sky_strength) d.strength = *o.sky_strength;
    if (o.sun_angle) d.sun_angle_deg = *o.sun_angle;
    if (o.hdri_rotation) d.hdri_rotation_deg = *o.hdri_rotation;
}

const char* env_kind_name(rs_env_kind k) {
    switch (k) {
    case RS_ENV_UNIFORM: return "uniform";
    case RS_ENV_SUN_SKY: return "sun+sky";
    case RS_ENV_HDRI: return "hdri";
    }
    return "?";
}

// ---- pass dumps ----

uint8_t to8(float v) { return uint8_t(std::clamp(v, 0.0f, 1.0f) * 255.0f + 0.5f); }
float srgb(float v) {
    v = std::max(v, 0.0f);
    return v <= 0.0031308f ? v * 12.92f : 1.055f * std::pow(v, 1 / 2.4f) - 0.055f;
}
uint32_t hash32(uint32_t x) {
    x ^= x >> 16, x *= 0x7feb352dU, x ^= x >> 15, x *= 0x846ca68bU, x ^= x >> 16;
    return x;
}

// Writes every pass the backend produced as <base>_<pass>.png. Returns false
// if a PNG could not be written; passes the backend did not produce are skipped.
bool dump_passes(rs_session* s, uint32_t w, uint32_t h, const std::string& base) {
    struct P { rs_pass pass; const char* name; };
    const P passes[] = {{RS_PASS_DEPTH, "depth"}, {RS_PASS_NORMAL, "normal"}, {RS_PASS_ALBEDO, "albedo"},
                        {RS_PASS_AO, "ao"}, {RS_PASS_OBJECT_ID, "objectid"}};
    std::vector<float> buf(size_t(w) * h * 4);
    std::vector<uint8_t> px(size_t(w) * h * 4);
    const size_t stride = size_t(w) * 4 * sizeof(float); // room for 4 channels per row
    bool ok = true;
    std::string written, skipped;
    for (const auto& p : passes) {
        uint32_t ch = 0;
        rs_frame_info fi{};
        fi.struct_size = sizeof fi;
        const rs_status st = rs_frame_read_pass_into(s, p.pass, buf.data(), stride, w, h, &ch, &fi);
        if (st != RS_OK || ch == 0) {
            skipped += std::string(skipped.empty() ? "" : ", ") + p.name;
            continue;
        }
        const uint32_t fw = fi.width, fh = fi.height;
        auto at = [&](uint32_t x, uint32_t y) { return &buf[size_t(y) * w * 4 + size_t(x) * ch]; };
        float lo = INFINITY, hi = -INFINITY;
        if (p.pass == RS_PASS_DEPTH)
            for (uint32_t y = 0; y < fh; ++y)
                for (uint32_t x = 0; x < fw; ++x)
                    if (const float d = *at(x, y); std::isfinite(d)) lo = std::min(lo, d), hi = std::max(hi, d);
        for (uint32_t y = 0; y < fh; ++y)
            for (uint32_t x = 0; x < fw; ++x) {
                const float* v = at(x, y);
                uint8_t* o = &px[(size_t(y) * fw + x) * 4];
                o[3] = 255;
                switch (p.pass) {
                case RS_PASS_DEPTH: { // near white .. far dark grey, background black
                    const float d = v[0];
                    const float t = std::isfinite(d) ? (hi > lo ? (d - lo) / (hi - lo) : 0.0f) : -1.0f;
                    o[0] = o[1] = o[2] = t < 0 ? 0 : to8(1.0f - 0.9f * t);
                    break;
                }
                case RS_PASS_NORMAL: { // world normal * 0.5 + 0.5, background black
                    const bool bg = v[0] == 0 && v[1] == 0 && v[2] == 0;
                    for (int k = 0; k < 3; ++k) o[k] = bg ? 0 : to8(v[k] * 0.5f + 0.5f);
                    break;
                }
                case RS_PASS_ALBEDO: // linear colour, sRGB-encoded
                    for (int k = 0; k < 3; ++k) o[k] = to8(srgb(v[k]));
                    break;
                case RS_PASS_AO: // occlusion factor as a plain grey value
                    o[0] = o[1] = o[2] = to8(v[0]);
                    break;
                case RS_PASS_OBJECT_ID: { // hashed colour per id, background black
                    if (v[0] < 0) {
                        o[0] = o[1] = o[2] = 0;
                    } else {
                        const uint32_t hsh = hash32(uint32_t(int64_t(v[0])) + 1);
                        for (int k = 0; k < 3; ++k) o[k] = uint8_t(64 + ((hsh >> (8 * k)) & 0xFF) * 191 / 255);
                    }
                    break;
                }
                }
            }
        const std::string path = base + "_" + p.name + ".png";
        if (!rs_png::write_rgba(path, px.data(), fw, fh, size_t(fw) * 4)) {
            std::fprintf(stderr, "error: cannot write %s\n", path.c_str());
            ok = false;
        } else {
            written += std::string(written.empty() ? "" : ", ") + p.name;
        }
        if (p.pass == RS_PASS_DEPTH && hi >= lo)
            std::printf("      depth range %.3f .. %.3f\n", double(lo), double(hi));
    }
    std::printf("      passes written: %s%s%s\n", written.empty() ? "none" : written.c_str(),
                skipped.empty() ? "" : "; not produced: ", skipped.c_str());
    return ok;
}

// Destroys the session on every exit path (clears the callback first).
struct SessionGuard {
    rs_session* s = nullptr;
    ~SessionGuard() {
        if (!s) return;
        rs_set_frame_callback(s, nullptr, nullptr);
        rs_render_cancel(s);
        rs_session_destroy(s);
    }
};

} // namespace

int main(int argc, char** argv) {
    rs_backend_kind backend = RS_BACKEND_REFERENCE;
    rs_device_kind device = RS_DEVICE_AUTO;
    rs_denoiser_device denoiser = RS_DENOISE_AUTO;
    uint32_t samples = 32, width = 1280, height = 720, threads = 0, gx = 40, gy = 50;
    bool height_given = false;
    std::string out_dir = ".", modes_arg = "line,photo", scene_path, name_suffix;
    double cam_override[6] = {};
    bool have_cam = false, dump = false;
    uint32_t look_repeat = 0;
    double timeout_s = 600;
    rs_render_settings base_settings = rs_test::settings(1, 1, RS_MODE_PHOTO, 1);
    LookOptions lo;
    LightOptions li;
    std::vector<double> list;

    for (int i = 1; i < argc; ++i) {
        const std::string a = argv[i];
        auto next = [&]() -> const char* { return i + 1 < argc ? argv[++i] : nullptr; };
        // Options that take a value: fetch it once, fail clearly if it is missing.
        auto value = [&](const char*& v) {
            v = next();
            return v != nullptr;
        };
        const char* v = nullptr;
        auto bad = [&](const char* what) { return usage("bad value for " + a + (v ? std::string(": ") + v : "") + " (" + what + ")"); };
        auto f32 = [&](std::optional<float>& dst) -> bool {
            float f;
            if (!value(v) || !parse_float(v, f)) return false;
            dst = f;
            return true;
        };
        if (a == "--help" || a == "-h") {
            std::fputs(kUsage, stdout);
            return 0;
        } else if (a == "--list-devices") {
            return list_devices();
        } else if (a == "--backend") {
            if (!value(v)) return bad("reference|cycles|auto");
            const std::string b = v;
            if (b == "reference") backend = RS_BACKEND_REFERENCE;
            else if (b == "cycles") backend = RS_BACKEND_CYCLES;
            else if (b == "auto") backend = RS_BACKEND_AUTO;
            else return bad("reference|cycles|auto");
        } else if (a == "--device") {
            if (!value(v)) return bad("device name");
            const auto d = rs::parse_device_kind(v);
            if (!d) return bad("auto|cpu|hip|hiprt|cuda|optix|oneapi|metal");
            device = *d;
        } else if (a == "--denoiser") {
            if (!value(v)) return bad("auto|off|cpu|gpu");
            const std::string d = v;
            if (d == "auto") denoiser = RS_DENOISE_AUTO;
            else if (d == "off") denoiser = RS_DENOISE_OFF;
            else if (d == "cpu") denoiser = RS_DENOISE_CPU;
            else if (d == "gpu") denoiser = RS_DENOISE_GPU;
            else return bad("auto|off|cpu|gpu");
        } else if (a == "--samples") {
            if (!value(v) || !parse_u32(v, samples) || samples == 0) return bad("integer >= 1");
        } else if (a == "--width") {
            if (!value(v) || !parse_u32(v, width) || width == 0) return bad("integer >= 1");
        } else if (a == "--height") {
            if (!value(v) || !parse_u32(v, height) || height == 0) return bad("integer >= 1");
            height_given = true;
        } else if (a == "--threads") {
            if (!value(v) || !parse_u32(v, threads)) return bad("integer >= 0");
        } else if (a == "--out") {
            if (!value(v)) return bad("directory");
            out_dir = v;
        } else if (a == "--modes") {
            if (!value(v)) return bad("mode list");
            modes_arg = v;
        } else if (a == "--scene") {
            if (!value(v)) return bad("file");
            scene_path = v;
        } else if (a == "--name") {
            if (!value(v) || !*v) return bad("non-empty suffix");
            name_suffix = v;
        } else if (a == "--dump-passes") {
            dump = true;
        } else if (a == "--look-repeat") {
            if (!value(v) || !parse_u32(v, look_repeat)) return bad("count");
        } else if (a == "--timeout") {
            if (!value(v) || !parse_double(v, timeout_s) || timeout_s <= 0) return bad("seconds > 0");
        } else if (a == "--camera") {
            if (!value(v) || !parse_list(v, list) || list.size() != 6) return bad("ex,ey,ez,tx,ty,tz");
            std::copy(list.begin(), list.end(), cam_override);
            have_cam = true;
        } else if (a == "--grid") {
            char tail = 0;
            if (!value(v) || std::sscanf(v, "%ux%u%c", &gx, &gy, &tail) != 2) return bad("XxY");
        }
        // ---- render settings
        else if (a == "--surface") {
            if (!value(v)) return bad("material|clay|layer");
            const std::string m = v;
            if (m == "material") base_settings.surface = RS_SURFACE_MATERIAL;
            else if (m == "clay") base_settings.surface = RS_SURFACE_CLAY;
            else if (m == "layer") base_settings.surface = RS_SURFACE_LAYER;
            else return bad("material|clay|layer");
        } else if (a == "--clay-color") {
            if (!value(v) || !parse_list(v, list) || list.size() != 3) return bad("r,g,b in 0..1");
            for (int k = 0; k < 3; ++k) base_settings.clay_color[k] = float(list[k]);
        } else if (a == "--ao-distance") {
            if (!value(v) || !parse_float(v, base_settings.ao_distance)) return bad("world units");
        } else if (a == "--ao-strength") {
            if (!value(v) || !parse_float(v, base_settings.ao_strength)) return bad("0.25..4");
        } else if (a == "--toon-bands") {
            if (!value(v) || !parse_u32(v, base_settings.toon_bands)) return bad("2..5");
        } else if (a == "--toon-light") {
            if (!value(v)) return bad("sun|camera");
            const std::string m = v;
            if (m == "sun") base_settings.toon_light = RS_TOON_LIGHT_SUN;
            else if (m == "camera") base_settings.toon_light = RS_TOON_LIGHT_CAMERA;
            else return bad("sun|camera");
        } else if (a == "--edge-radius") {
            if (!value(v) || !parse_float(v, base_settings.edge_radius)) return bad("metres, at most 0.1");
        } else if (a == "--color-amount") {
            if (!value(v) || !parse_float(v, base_settings.color_amount)) return bad("0..1");
        } else if (a == "--resin-opacity") {
            if (!value(v) || !parse_float(v, base_settings.resin_opacity)) return bad("0..1");
        } else if (a == "--transparent") base_settings.flags |= RS_RENDER_TRANSPARENT;
        else if (a == "--no-shadows") base_settings.flags |= RS_RENDER_NO_SHADOWS;
        else if (a == "--no-lamps") base_settings.flags |= RS_RENDER_NO_LAMPS;
        else if (a == "--no-portals") base_settings.flags |= RS_RENDER_NO_PORTALS;
        else if (a == "--ground") base_settings.flags |= RS_RENDER_GROUND;
        else if (a == "--soft-edges") base_settings.flags |= RS_RENDER_SOFT_EDGES;
        else if (a == "--ao-overlay") base_settings.flags |= RS_RENDER_AO_OVERLAY;
        else if (a == "--preview") base_settings.flags |= RS_RENDER_PREVIEW;
        // ---- look
        else if (a == "--exposure") { if (!f32(lo.exposure)) return bad("EV"); }
        else if (a == "--white-balance") { if (!f32(lo.white_balance)) return bad("kelvin 1000..40000"); }
        else if (a == "--contrast") { if (!f32(lo.contrast)) return bad("> 0, 1 = neutral"); }
        else if (a == "--saturation") { if (!f32(lo.saturation)) return bad(">= 0, 1 = neutral"); }
        else if (a == "--vignette") { if (!f32(lo.vignette)) return bad("0..1"); }
        else if (a == "--grain") { if (!f32(lo.grain)) return bad("0..1"); }
        else if (a == "--haze") { if (!f32(lo.haze)) return bad("0..1"); }
        else if (a == "--glare") { if (!f32(lo.glare)) return bad("0..1"); }
        else if (a == "--line-weight") { if (!f32(lo.line_weight)) return bad("0.25..4"); }
        else if (a == "--outline") { if (!f32(lo.outline)) return bad("opacity 0..1, < 0 = none"); }
        else if (a == "--no-auto-exposure") lo.no_auto_exposure = true;
        else if (a == "--view") {
            if (!value(v)) return bad("agx|standard");
            const std::string m = v;
            if (m == "agx") lo.view = RS_VIEW_AGX;
            else if (m == "standard") lo.view = RS_VIEW_STANDARD;
            else return bad("agx|standard");
        } else if (a == "--backdrop") {
            if (!value(v) || !parse_list(v, list) || (list.size() != 3 && list.size() != 6))
                return bad("r,g,b or r,g,b,r2,g2,b2");
            lo.backdrop = list.size() == 3 ? RS_BACKDROP_SOLID : RS_BACKDROP_GRADIENT;
            for (int k = 0; k < 3; ++k) {
                lo.backdrop_color[k] = float(list[k]);
                lo.backdrop_color2[k] = list.size() == 6 ? float(list[k + 3]) : 0.0f;
            }
        }
        // ---- lighting
        else if (a == "--sun") {
            if (!value(v) || !parse_list(v, list) || list.size() != 3) return bad("x,y,z towards the sun");
            li.sun = std::array<double, 3>{list[0], list[1], list[2]};
        } else if (a == "--uniform") {
            if (!value(v) || !parse_list(v, list) || list.size() != 3) return bad("r,g,b");
            li.uniform = std::array<float, 3>{float(list[0]), float(list[1]), float(list[2])};
        } else if (a == "--sun-strength") { if (!f32(li.sun_strength)) return bad("number"); }
        else if (a == "--sky-strength") { if (!f32(li.sky_strength)) return bad("number"); }
        else if (a == "--sun-angle") { if (!f32(li.sun_angle)) return bad("degrees"); }
        else if (a == "--hdri-rotation") { if (!f32(li.hdri_rotation)) return bad("degrees"); }
        else if (a == "--hdri") {
            if (!value(v) || !*v) return bad("path");
            li.hdri = std::string(v);
        } else {
            return usage("unknown option " + a);
        }
    }
    if (li.hdri && li.uniform) return usage("--hdri and --uniform are mutually exclusive");

    std::vector<rs_mode> modes;
    {
        std::stringstream ss(modes_arg);
        std::string m;
        while (std::getline(ss, m, ',')) {
            const auto it = std::find_if(std::begin(kModes), std::end(kModes), [&](const ModeName& k) { return m == k.name; });
            if (it == std::end(kModes)) return usage("unknown mode '" + m + "' in --modes");
            modes.push_back(it->mode);
        }
        if (modes.empty()) return usage("--modes is empty");
    }
    if (lo.backdrop != RS_BACKDROP_NONE && !(base_settings.flags & RS_RENDER_TRANSPARENT))
        std::fprintf(stderr, "note: --backdrop only shows where the render is not opaque; add --transparent\n");

    // Load the scene file before creating the session so a bad file fails fast.
    rs_scene::Scene scene;
    const bool use_file = !scene_path.empty();
    double load_ms = 0;
    if (use_file) {
        const auto t = clk::now();
        std::string err;
        if (!rs_scene::load(std::filesystem::path(scene_path), scene, err)) {
            std::fprintf(stderr, "error: %s\n", err.c_str());
            return 1;
        }
        load_ms = ms(t, clk::now());
        if (!height_given && scene.has_camera && scene.camera.frustum_aspect > 0)
            height = std::max(1u, uint32_t(std::lround(width / scene.camera.frustum_aspect)));
    }

    std::error_code ec;
    std::filesystem::create_directories(out_dir, ec);
    if (ec) {
        std::fprintf(stderr, "error: cannot create output directory %s: %s\n", out_dir.c_str(), ec.message().c_str());
        return 1;
    }

    rs_session_desc sd{};
    sd.struct_size = sizeof sd;
    sd.backend = backend;
    sd.device = device;
    sd.denoiser = denoiser;
    sd.threads = threads;
    SessionGuard guard;
    const auto t0 = clk::now();
    if (rs_session_create(&sd, &guard.s) != RS_OK) {
        std::fprintf(stderr, "error: session create failed: %s\n", rs_last_error());
        return 1;
    }
    rs_session* s = guard.s;
    rs_session_info si{};
    si.struct_size = sizeof si;
    rs_session_get_info(s, &si);
    const std::string tag = std::string(si.backend == RS_BACKEND_CYCLES ? "cycles" : "reference") + "-" +
                            device_short(si.device);
    std::printf("backend: %s, device: %s, denoiser: %s (session create %.1f ms)\n",
                si.backend == RS_BACKEND_CYCLES ? "cycles" : "reference", si.device_name, denoiser_name(si.denoiser),
                ms(t0, clk::now()));
#ifdef RS_WITH_CYCLES
    {
        rs::cycles::CyclesStats cs;
        if (rs::cycles::stats(s->backend.get(), &cs) && cs.warmup_ms > 0)
            std::printf("      cycles: GPU kernel load + warm-up render %.1f ms (inside session create)\n", cs.warmup_ms);
    }
#endif

    // ---- stage the scene
    const auto t_build0 = clk::now();
    rs_scene::Environment env; // the environment the lighting overrides start from
    rs_camera_desc cam{};
    bool have_scene_cam = false;
    if (use_file) {
        std::string err;
        if (!rs_scene::stage(s, scene, err)) {
            std::fprintf(stderr, "error: staging %s failed: %s\n", scene_path.c_str(), err.c_str());
            return 1;
        }
        if (scene.has_environment) {
            env = scene.environment;
        } else {
            env.desc = rs_test::sun_sky(); // used only if lighting options are given
            env.desc.strength = 1;
        }
        if (scene.has_camera) {
            cam = scene.camera.desc;
            have_scene_cam = true;
        } else if (!have_cam) {
            // No camera in the file: frame the visible geometry from the south-east.
            double blo[3], bhi[3];
            if (rs_scene::bounds(scene, blo, bhi)) {
                const double c[3] = {(blo[0] + bhi[0]) / 2, (blo[1] + bhi[1]) / 2, (blo[2] + bhi[2]) / 2};
                const double r = 0.5 * std::sqrt((bhi[0] - blo[0]) * (bhi[0] - blo[0]) + (bhi[1] - blo[1]) * (bhi[1] - blo[1]) +
                                                 (bhi[2] - blo[2]) * (bhi[2] - blo[2]));
                const double dist = std::max(r, 1e-3) / std::sin(20.0 * 3.14159265358979 / 180.0) * 1.1;
                const double dir[3] = {0.5, -0.75, 0.43};
                const double dl = std::sqrt(dir[0] * dir[0] + dir[1] * dir[1] + dir[2] * dir[2]);
                cam = rs_test::perspective({c[0] + dir[0] / dl * dist, c[1] + dir[1] / dl * dist, c[2] + dir[2] / dl * dist},
                                           {c[0], c[1], c[2]}, 40);
                cam.far_clip = 0; // unlimited
                if (rs_camera_set(s, &cam) != RS_OK) {
                    std::fprintf(stderr, "error: default camera rejected: %s\n", rs_last_error());
                    return 1;
                }
                std::printf("note: %s has no camera; framing the visible geometry\n", scene_path.c_str());
            } else {
                std::printf("note: %s has no camera and no visible geometry\n", scene_path.c_str());
            }
        }
    } else {
        if (rs_test::build_test_scene(s, gx, gy) != RS_OK) {
            std::fprintf(stderr, "error: scene build failed: %s\n", rs_last_error());
            return 1;
        }
        env.desc = rs_test::sun_sky(0.5, -0.4, 0.55); // as build_test_scene
    }
    if (have_cam) {
        if (!have_scene_cam) cam = rs_test::perspective({0, 0, 0}, {0, 1, 0}, 40);
        for (int k = 0; k < 3; ++k) cam.eye[k] = cam_override[k], cam.target[k] = cam_override[k + 3];
        if (rs_camera_set(s, &cam) != RS_OK) {
            std::fprintf(stderr, "error: --camera rejected: %s\n", rs_last_error());
            return 1;
        }
    }
    if (li.any()) {
        apply_lighting(env, li);
        const auto e = env.api_desc();
        if (rs_environment_set(s, &e) != RS_OK) {
            std::fprintf(stderr, "error: lighting override rejected: %s\n", rs_last_error());
            return 1;
        }
        std::printf("lighting: %s, sky strength %.3g, sun (%.3g, %.3g, %.3g) strength %.3g angle %.3g deg%s%s\n",
                    env_kind_name(env.desc.kind), double(env.desc.strength), env.desc.sun_direction[0],
                    env.desc.sun_direction[1], env.desc.sun_direction[2], double(env.desc.sun_strength),
                    double(env.desc.sun_angle_deg), env.desc.kind == RS_ENV_HDRI ? ", hdri " : "",
                    env.desc.kind == RS_ENV_HDRI ? env.hdri_path.c_str() : "");
    }
    const auto t_build1 = clk::now();
    if (rs_scene_commit(s, 1) != RS_OK) {
        std::fprintf(stderr, "error: scene commit failed: %s\n", rs_last_error());
        return 1;
    }
    const auto t_commit = clk::now();
    if (use_file) {
        const auto c = rs_scene::count(scene);
        std::printf("scene: %s: %u meshes (%llu triangles), %u instances (%llu instanced triangles), %u materials "
                    "(%u textures), %u layers, %u lights, camera %s, environment %s\n",
                    scene_path.c_str(), c.meshes, (unsigned long long)c.triangles, c.instances,
                    (unsigned long long)c.instanced_triangles, c.materials, c.textures, c.layers, c.lights,
                    scene.has_camera ? "yes" : "no",
                    scene.has_environment ? env_kind_name(scene.environment.desc.kind) : "no (backend default)");
        std::printf("       loaded in %.1f ms, staged in %.1f ms, commit %.2f ms\n", load_ms, ms(t_build0, t_build1),
                    ms(t_build1, t_commit));
        scene = rs_scene::Scene{}; // the session holds its own copy now
    } else {
        std::printf("scene: %u chair instances + ground + 4 boxes; staged in %.1f ms, commit %.2f ms (session create %.1f ms)\n",
                    gx * gy, ms(t_build0, t_build1), ms(t_build1, t_commit), ms(t0, t_build0));
    }

    // ---- render each mode
    Waiter waiter;
    rs_set_frame_callback(s, on_frame, &waiter);
    std::vector<uint8_t> pixels(size_t(width) * height * 4);
    const auto timeout = std::chrono::duration<double>(timeout_s);
    for (rs_mode mode : modes) {
        const rs_look_desc look = make_look(mode, lo);
        if (rs_look_set(s, &look) != RS_OK) {
            std::fprintf(stderr, "error: look rejected: %s\n", rs_last_error());
            return 1;
        }
        {
            std::lock_guard<std::mutex> lock(waiter.m);
            waiter.first = waiter.done = false;
            waiter.samples = 0;
        }
        rs_render_settings rset = base_settings;
        rset.width = width;
        rset.height = height;
        rset.mode = mode;
        rset.max_samples = samples;
        const auto t_start = clk::now();
        if (rs_render_start(s, &rset) != RS_OK) {
            std::fprintf(stderr, "error: [%s] render start failed: %s\n", mode_name(mode), rs_last_error());
            return 1;
        }
        // Wait for convergence, polling the render status so a failed render
        // (no more frames) or one that never converges ends the run.
        std::string failure;
        {
            std::unique_lock<std::mutex> lock(waiter.m);
            while (!waiter.done) {
                waiter.cv.wait_for(lock, std::chrono::milliseconds(250), [&] { return waiter.done; });
                if (waiter.done) break;
                rs_render_status rst{};
                rst.struct_size = sizeof rst;
                if (rs_render_get_status(s, &rst) == RS_OK && rst.failed) {
                    failure = std::string("render failed: ") + rst.message;
                    break;
                }
                if (clk::now() - t_start > timeout) {
                    char buf[160];
                    std::snprintf(buf, sizeof buf, "render did not converge within %.0f s (%u of %u samples%s)",
                                  timeout_s, waiter.samples, samples, waiter.first ? "" : ", no frame yet");
                    failure = buf;
                    break;
                }
            }
        }
        const auto t_end = clk::now();
        rs_render_cancel(s);
        if (failure.empty()) {
            rs_render_status rst{};
            rst.struct_size = sizeof rst;
            if (rs_render_get_status(s, &rst) == RS_OK && rst.failed) failure = std::string("render failed: ") + rst.message;
        }
        if (!failure.empty()) {
            std::fprintf(stderr, "error: [%s] %s\n", mode_name(mode), failure.c_str());
            return 1;
        }
        rs_frame_info fi{};
        fi.struct_size = sizeof fi;
        const auto t_look0 = clk::now();
        const rs_status rd = rs_frame_read_display_into(s, pixels.data(), size_t(width) * 4, width, height, &fi);
        const auto t_look1 = clk::now();
        if (rd != RS_OK || fi.width == 0 || fi.height == 0) {
            std::fprintf(stderr, "error: [%s] no frame to read: %s\n", mode_name(mode), rs_last_error());
            return 1;
        }
        std::string stem = "rscore_" + tag + "_" + mode_name(mode);
        if (!name_suffix.empty()) stem += "_" + name_suffix;
        const std::string base = (std::filesystem::path(out_dir) / stem).string();
        const std::string path = base + ".png";
        if (!rs_png::write_rgba(path, pixels.data(), fi.width, fi.height, size_t(width) * 4)) {
            std::fprintf(stderr, "error: cannot write %s\n", path.c_str());
            return 1;
        }

        const double total = ms(t_start, t_end), first = ms(t_start, waiter.t_first);
        std::printf("[%s] %ux%u  first frame %.1f ms  total %.1f ms for %u spp%s  (%.2f spp/s, %.1f Mpix-samples/s)  look %.1f ms  -> %s\n",
                    mode_name(mode), fi.width, fi.height, first, total, fi.samples, fi.denoised ? " +denoise" : "",
                    fi.samples / (total * 1e-3), double(fi.width) * fi.height * fi.samples / (total * 1e3),
                    ms(t_look0, t_look1), path.c_str());
        if (look_repeat > 0) {
            // Steady-state display cost: what every further progressive frame pays.
            std::vector<double> t(look_repeat);
            for (uint32_t r = 0; r < look_repeat; ++r) {
                const auto r0 = clk::now();
                rs_look_set(s, &look);
                t[r] = ms(r0, clk::now());
            }
            std::sort(t.begin(), t.end());
            std::printf("      display stage: median %.1f ms, min %.1f ms over %u runs\n", t[t.size() / 2], t[0], look_repeat);
        }
        if (dump && !dump_passes(s, width, height, base)) return 1;
        if (auto* ref = rs::ref::as_reference(s->backend.get())) {
            auto st = ref->stats();
            std::printf("      reference: scene/BVH build %.1f ms, %u mesh BVHs (%llu unique tris), %u instances, "
                        "%u mesh BVH builds so far, tracing %.2f spp/s\n",
                        st.scene_build_ms, st.mesh_bvh_count, (unsigned long long)st.triangle_count,
                        st.instance_count, st.mesh_bvh_builds,
                        st.render_ms > 0 ? st.samples / (st.render_ms * 1e-3) : 0.0);
        }
#ifdef RS_WITH_CYCLES
        rs::cycles::CyclesStats cs;
        if (rs::cycles::stats(s->backend.get(), &cs))
            std::printf("      cycles: scene sync %.1f ms, %u objects, %u meshes (%u mesh builds so far)\n", cs.last_sync_ms,
                        cs.objects, cs.meshes, cs.mesh_builds);
#endif
    }
    return 0;
}
