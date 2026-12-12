// rscore-cli: builds a synthetic test scene, renders each mode to PNG and
// prints timings. Links the core objects directly so it can report BVH stats.
//
//   rscore-cli [--backend reference|cycles|auto] [--device auto|cpu|hip]
//              [--denoiser auto|off|cpu|gpu] [--samples N] [--width W] [--height H]
//              [--modes clay,line,photo] [--out DIR] [--grid XxY] [--threads N]
//              [--camera ex,ey,ez,tx,ty,tz] [--list-devices]
// PNGs are written as <out>/rscore_<backend>-<device>_<mode>.png.
#include "png_write.h"
#include "test_scene.h"

#include "backends/reference/reference_backend.h"
#include "session.h"
#ifdef RS_WITH_CYCLES
#include "backends/cycles/cycles_backend.h"
#endif

#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <mutex>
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

const char* mode_name(rs_mode m) {
    switch (m) {
    case RS_MODE_PHOTO: return "photo";
    case RS_MODE_CLAY: return "clay";
    case RS_MODE_LINE: return "line";
    case RS_MODE_PAPER: return "paper";
    case RS_MODE_MUTED: return "muted";
    }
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

int usage() {
    std::fprintf(stderr,
                 "usage: rscore-cli [--backend reference|cycles|auto] [--device auto|cpu|hip]\n"
                 "                  [--denoiser auto|off|cpu|gpu] [--samples N] [--width W] [--height H]\n"
                 "                  [--modes clay,line,photo,paper,muted] [--out DIR] [--grid XxY] [--threads N]\n"
                 "                  [--camera ex,ey,ez,tx,ty,tz] [--list-devices]\n");
    return 2;
}

} // namespace

int main(int argc, char** argv) {
    rs_backend_kind backend = RS_BACKEND_REFERENCE;
    rs_device_kind device = RS_DEVICE_AUTO;
    rs_denoiser_device denoiser = RS_DENOISE_AUTO;
    uint32_t samples = 32, width = 1280, height = 720, threads = 0, gx = 40, gy = 50;
    std::string out_dir = ".", modes_arg = "clay,line,photo";
    double cam_override[6] = {};
    bool have_cam = false;
    for (int i = 1; i < argc; ++i) {
        std::string a = argv[i];
        auto next = [&]() -> const char* { return i + 1 < argc ? argv[++i] : nullptr; };
        const char* v = nullptr;
        if (a == "--backend" && (v = next())) {
            std::string b = v;
            if (b == "reference") backend = RS_BACKEND_REFERENCE;
            else if (b == "cycles") backend = RS_BACKEND_CYCLES;
            else if (b == "auto") backend = RS_BACKEND_AUTO;
            else return usage();
        } else if (a == "--device" && (v = next())) {
            std::string d = v;
            if (d == "auto") device = RS_DEVICE_AUTO;
            else if (d == "cpu") device = RS_DEVICE_CPU;
            else if (d == "hip") device = RS_DEVICE_HIP;
            else return usage();
        } else if (a == "--denoiser" && (v = next())) {
            std::string d = v;
            if (d == "auto") denoiser = RS_DENOISE_AUTO;
            else if (d == "off") denoiser = RS_DENOISE_OFF;
            else if (d == "cpu") denoiser = RS_DENOISE_CPU;
            else if (d == "gpu") denoiser = RS_DENOISE_GPU;
            else return usage();
        } else if (a == "--list-devices") {
            return list_devices();
        } else if (a == "--samples" && (v = next())) samples = uint32_t(std::atoi(v));
        else if (a == "--width" && (v = next())) width = uint32_t(std::atoi(v));
        else if (a == "--height" && (v = next())) height = uint32_t(std::atoi(v));
        else if (a == "--threads" && (v = next())) threads = uint32_t(std::atoi(v));
        else if (a == "--out" && (v = next())) out_dir = v;
        else if (a == "--modes" && (v = next())) modes_arg = v;
        else if (a == "--camera" && (v = next())) {
            if (std::sscanf(v, "%lf,%lf,%lf,%lf,%lf,%lf", &cam_override[0], &cam_override[1], &cam_override[2],
                            &cam_override[3], &cam_override[4], &cam_override[5]) != 6)
                return usage();
            have_cam = true;
        } else if (a == "--grid" && (v = next())) {
            if (std::sscanf(v, "%ux%u", &gx, &gy) != 2) return usage();
        } else return usage();
    }
    if (samples == 0 || width == 0 || height == 0) return usage();
    std::vector<rs_mode> modes;
    {
        std::stringstream ss(modes_arg);
        std::string m;
        while (std::getline(ss, m, ',')) {
            if (m == "photo") modes.push_back(RS_MODE_PHOTO);
            else if (m == "clay") modes.push_back(RS_MODE_CLAY);
            else if (m == "line") modes.push_back(RS_MODE_LINE);
            else if (m == "paper") modes.push_back(RS_MODE_PAPER);
            else if (m == "muted") modes.push_back(RS_MODE_MUTED);
            else return usage();
        }
    }
    std::filesystem::create_directories(out_dir);

    rs_session_desc sd{};
    sd.struct_size = sizeof sd;
    sd.backend = backend;
    sd.device = device;
    sd.denoiser = denoiser;
    sd.threads = threads;
    rs_session* s = nullptr;
    const auto t0 = clk::now();
    if (rs_session_create(&sd, &s) != RS_OK) {
        std::fprintf(stderr, "session create failed: %s\n", rs_last_error());
        return 1;
    }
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

    const auto t_build0 = clk::now();
    if (rs_test::build_test_scene(s, gx, gy) != RS_OK) {
        std::fprintf(stderr, "scene build failed: %s\n", rs_last_error());
        return 1;
    }
    if (have_cam) {
        auto cam = rs_test::perspective({cam_override[0], cam_override[1], cam_override[2]},
                                        {cam_override[3], cam_override[4], cam_override[5]}, 40);
        rs_camera_set(s, &cam);
    }
    const auto t_build1 = clk::now();
    rs_scene_commit(s, 1);
    const auto t_commit = clk::now();
    std::printf("scene: %u chair instances + ground + 4 boxes; staged in %.1f ms, commit %.2f ms (session create %.1f ms)\n",
                gx * gy, ms(t_build0, t_build1), ms(t_build1, t_commit), ms(t0, t_build0));

    Waiter waiter;
    rs_set_frame_callback(s, on_frame, &waiter);
    std::vector<uint8_t> pixels(size_t(width) * height * 4);
    for (rs_mode mode : modes) {
        rs_look_desc look = rs::default_look();
        if (mode == RS_MODE_LINE) {
            look.view = RS_VIEW_STANDARD;
            look.auto_exposure = 0;
        }
        rs_look_set(s, &look);
        {
            std::lock_guard<std::mutex> lock(waiter.m);
            waiter.first = waiter.done = false;
            waiter.samples = 0;
        }
        auto rset = rs_test::settings(width, height, mode, samples);
        const auto t_start = clk::now();
        if (rs_render_start(s, &rset) != RS_OK) {
            std::fprintf(stderr, "render start failed: %s\n", rs_last_error());
            return 1;
        }
        {
            std::unique_lock<std::mutex> lock(waiter.m);
            waiter.cv.wait(lock, [&] { return waiter.done; });
        }
        const auto t_end = clk::now();
        rs_render_cancel(s);
        rs_frame_info fi{};
        fi.struct_size = sizeof fi;
        const auto t_look0 = clk::now();
        rs_frame_read_display(s, pixels.data(), size_t(width) * 4, &fi);
        const auto t_look1 = clk::now();
        const std::string path = (std::filesystem::path(out_dir) / ("rscore_" + tag + "_" + mode_name(mode) + ".png")).string();
        rs_png::write_rgba(path, pixels.data(), fi.width, fi.height, size_t(width) * 4);

        const double total = ms(t_start, t_end), first = ms(t_start, waiter.t_first);
        std::printf("[%s] %ux%u  first frame %.1f ms  total %.1f ms for %u spp%s  (%.2f spp/s, %.1f Mpix-samples/s)  look %.1f ms  -> %s\n",
                    mode_name(mode), fi.width, fi.height, first, total, fi.samples, fi.denoised ? " +denoise" : "",
                    fi.samples / (total * 1e-3), double(fi.width) * fi.height * fi.samples / (total * 1e3),
                    ms(t_look0, t_look1), path.c_str());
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
    rs_session_destroy(s);
    return 0;
}
