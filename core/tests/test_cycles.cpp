// Cycles backend tests (built only with RS_WITH_CYCLES). CPU tests always run;
// HIP tests run when Cycles reports a HIP device and are skipped otherwise.
#include <doctest/doctest.h>

#include "backends/cycles/cycles_backend.h"
#include "key_light.h"
#include "test_util.h"

#include <chrono>
#include <cmath>
#include <string>
#include <thread>
#include <vector>

using namespace rs_test;

namespace {

rs_session* cycles_session(rs_device_kind device = RS_DEVICE_CPU, rs_denoiser_device denoiser = RS_DENOISE_OFF) {
    rs_session_desc d{};
    d.struct_size = sizeof d;
    d.backend = RS_BACKEND_CYCLES;
    d.device = device;
    d.denoiser = denoiser;
    rs_session* s = nullptr;
    if (rs_session_create(&d, &s) != RS_OK) {
        MESSAGE("rs_session_create failed: " << rs_last_error());
        return nullptr;
    }
    return s;
}

rs_session_info info_of(rs_session* s) {
    rs_session_info i{};
    i.struct_size = sizeof i;
    rs_session_get_info(s, &i);
    return i;
}

bool have_hip() {
    uint32_t n = 0;
    rs_device_count(RS_BACKEND_CYCLES, &n);
    for (uint32_t i = 0; i < n; ++i) {
        rs_device_info d{};
        d.struct_size = sizeof d;
        if (rs_device_get(RS_BACKEND_CYCLES, i, &d) == RS_OK && d.kind == RS_DEVICE_HIP) return true;
    }
    return false;
}

struct Frame {
    rs_frame_info info{};
    std::vector<float> color, id, depth, normal, ao, albedo;
    double mean_luminance() const {
        double sum = 0;
        for (size_t i = 0; i < color.size() / 4; ++i)
            sum += 0.2126 * color[i * 4] + 0.7152 * color[i * 4 + 1] + 0.0722 * color[i * 4 + 2];
        return sum / double(color.size() / 4);
    }
};

Frame read_frame(rs_session* s, uint32_t w, uint32_t h) {
    Frame f;
    f.info.struct_size = sizeof f.info;
    f.color.resize(size_t(w) * h * 4);
    f.id.resize(size_t(w) * h);
    f.depth.resize(size_t(w) * h);
    f.ao.resize(size_t(w) * h);
    f.normal.resize(size_t(w) * h * 4);
    f.albedo.resize(size_t(w) * h * 4);
    REQUIRE(rs_frame_read_linear_into(s, f.color.data(), w * 16, w, h, &f.info) == RS_OK);
    uint32_t ch = 0;
    CHECK(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, f.id.data(), w * 4, &ch) == RS_OK);
    CHECK(rs_frame_read_pass(s, RS_PASS_DEPTH, f.depth.data(), w * 4, &ch) == RS_OK);
    CHECK(rs_frame_read_pass(s, RS_PASS_AO, f.ao.data(), w * 4, &ch) == RS_OK);
    CHECK(rs_frame_read_pass(s, RS_PASS_NORMAL, f.normal.data(), w * 16, &ch) == RS_OK);
    CHECK(rs_frame_read_pass(s, RS_PASS_ALBEDO, f.albedo.data(), w * 16, &ch) == RS_OK);
    return f;
}

Frame render(rs_session* s, FrameWaiter& w, uint64_t rev, uint32_t W, uint32_t H, rs_mode mode, uint32_t spp,
             int timeout_ms = 60000) {
    w.reset();
    auto rset = settings(W, H, mode, spp);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(rev, timeout_ms));
    return read_frame(s, W, H);
}

// Fraction of pixels whose object id agrees between two frames.
double id_agreement(const Frame& a, const Frame& b) {
    size_t same = 0;
    for (size_t i = 0; i < a.id.size(); ++i) same += a.id[i] == b.id[i];
    return double(same) / double(a.id.size());
}

} // namespace

TEST_CASE("cycles: document lamps light a dark scene and render switches remove them") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    rs_environment_desc env{};
    env.struct_size = sizeof env;
    env.kind = RS_ENV_UNIFORM;
    env.ground_mode = 2;
    rs_light_desc lamp{};
    lamp.color[0] = lamp.color[1] = lamp.color[2] = 1;
    lamp.location[2] = 4;
    lamp.direction[2] = -1;
    lamp.u[0] = lamp.v[1] = 1;
    lamp.spot_angle = 2;
    lamp.cast_shadows = 1;
    env.lights = &lamp;
    env.light_count = 1;
    for (unsigned kind = 0; kind <= 4; ++kind) {
        CAPTURE(kind);
        lamp.kind = kind;
        lamp.power = kind == 4 ? 4.0f : 400.0f;
        REQUIRE(rs_environment_set(s, &env) == RS_OK);
        REQUIRE(rs_scene_commit(s, kind + 1) == RS_OK);
        const Frame lit = render(s, w, kind + 1, 64, 48, RS_MODE_PHOTO, 4);
        CHECK(lit.mean_luminance() > .001);
    }
    auto opts = settings(64, 48, RS_MODE_PHOTO, 2);
    opts.flags = RS_RENDER_NO_LAMPS | RS_RENDER_GROUND;
    w.reset();
    REQUIRE(rs_render_start(s, &opts) == RS_OK);
    REQUIRE(w.wait_converged(5, 20000));
    CHECK(read_frame(s, 64, 48).mean_luminance() < .0001);
    rs_session_destroy(s);
}

TEST_CASE("cycles: deduplicate glazing portals, toggle ground and ghost without duplicating instances") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_instance_remove(s, 1) == RS_OK);
    MeshData glass;
    glass.add_box(-1, -.01f, 0, 1, .01f, 2);
    auto pane = glass.desc();
    REQUIRE(rs_mesh_set(s, 3, &pane) == RS_OK);
    auto l = layer(.7f, .8f, .9f);
    l.flags = 1;
    REQUIRE(rs_layer_set(s, 2, &l) == RS_OK);
    for (unsigned i = 0; i < 2; ++i) {
        auto inst = instance(3, 0, 2 + i*.04f, 0, 1, 2, 3+i);
        REQUIRE(rs_instance_set(s, 3+i, &inst) == RS_OK);
    }
    auto env = sun_sky();
    env.ground_mode = 2;
    REQUIRE(rs_environment_set(s, &env) == RS_OK);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto first = render(s, w, 1, 64, 48, RS_MODE_PHOTO, 4);
    rs::cycles::CyclesStats stats;
    REQUIRE(rs::cycles::stats(s->backend.get(), &stats));
    CHECK(stats.portals == 1);
    CHECK(stats.objects == 3);
    auto opts = settings(64, 48, RS_MODE_PHOTO, 4);
    opts.flags = RS_RENDER_NO_PORTALS | RS_RENDER_GROUND;
    w.reset();
    REQUIRE(rs_render_start(s, &opts) == RS_OK);
    REQUIRE(w.wait_converged(1));
    REQUIRE(rs::cycles::stats(s->backend.get(), &stats));
    CHECK(stats.portals == 0);
    auto floor = read_frame(s, 64, 48);
    CHECK(std::count(floor.id.begin(), floor.id.end(), 0.0f) > 100);
    opts.flags |= RS_RENDER_TRANSPARENT;
    w.reset();
    REQUIRE(rs_render_start(s, &opts) == RS_OK);
    REQUIRE(w.wait_converged(1));
    auto transparent = read_frame(s, 64, 48);
    CHECK(transparent.color[3] < .01f);
    auto wall = layer(.5f, .5f, .5f);
    wall.flags = 2;
    REQUIRE(rs_layer_set(s, 1, &wall) == RS_OK);
    REQUIRE(rs_scene_commit(s, 2) == RS_OK);
    auto ghost = render(s, w, 2, 64, 48, RS_MODE_PHOTO, 4);
    CHECK(first.color != ghost.color);
    REQUIRE(rs::cycles::stats(s->backend.get(), &stats));
    CHECK(stats.portals == 1);
    CHECK(stats.objects == 3);
    rs_session_destroy(s);
}

TEST_CASE("cycles: backend is compiled in and lists a CPU device") {
    CHECK(rs_backend_available(RS_BACKEND_CYCLES) == 1);
    uint32_t n = 0;
    REQUIRE(rs_device_count(RS_BACKEND_CYCLES, &n) == RS_OK);
    REQUIRE(n >= 1);
    bool cpu = false;
    for (uint32_t i = 0; i < n; ++i) {
        rs_device_info d{};
        d.struct_size = sizeof d;
        REQUIRE(rs_device_get(RS_BACKEND_CYCLES, i, &d) == RS_OK);
        MESSAGE("cycles device " << i << ": " << d.name << " (" << d.id << ")");
        cpu |= d.kind == RS_DEVICE_CPU;
    }
    CHECK(cpu);
}

TEST_CASE("cycles: CPU render of a simple scene is not black and fills every pass") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    const auto si = info_of(s);
    CHECK(si.backend == RS_BACKEND_CYCLES);
    CHECK(si.device == RS_DEVICE_CPU);
    CHECK(si.denoiser == RS_DENOISE_OFF);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 7) == RS_OK);
    const uint32_t W = 64, H = 48;
    for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_CLAY, RS_MODE_LINE}) {
        CAPTURE(int(mode));
        Frame f = render(s, w, 7, W, H, mode, 8);
        CHECK(f.info.width == W);
        CHECK(f.info.samples == 8);
        CHECK(f.info.converged == 1);
        CHECK(f.info.scene_revision == 7);
        CHECK(f.mean_luminance() > 0.02);
        for (float v : f.color) REQUIRE(std::isfinite(v));
        // Both objects (ground index 1, box index 2) and some sky are visible.
        int ground = 0, box = 0, sky = 0;
        for (size_t i = 0; i < f.id.size(); ++i) {
            if (f.id[i] == 1) {
                ++ground;
                CHECK(std::isfinite(f.depth[i]));
                const float* n = &f.normal[i * 4];
                CHECK(std::sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]) == doctest::Approx(1.0).epsilon(0.01));
            } else if (f.id[i] == 2) {
                ++box;
            } else {
                CHECK(f.id[i] == -1);
                CHECK(std::isinf(f.depth[i]));
                CHECK(f.ao[i] == 1.0f);
                ++sky;
            }
            CHECK(f.ao[i] >= 0.0f);
            CHECK(f.ao[i] <= 1.0f);
        }
        CHECK(ground > 100);
        CHECK(box > 50);
        CHECK(sky > 50);
        // The ground is occluded near the box: some AO is below 1.
        int occluded = 0;
        for (size_t i = 0; i < f.id.size(); ++i) occluded += f.id[i] >= 0 && f.ao[i] < 0.5f;
        CHECK(occluded > 0);
        if (mode == RS_MODE_PHOTO) {
            // Albedo pass carries the box material (0.7, 0.3, 0.2) (edge pixels
            // average with the background, so test the majority).
            int match = 0;
            for (size_t i = 0; i < f.id.size(); ++i)
                match += f.id[i] == 2 && std::fabs(f.albedo[i * 4] - 0.7f) < 0.02f &&
                         std::fabs(f.albedo[i * 4 + 2] - 0.2f) < 0.02f;
            CHECK(match > box / 2);
        }
        if (mode == RS_MODE_LINE) {
            // Flat layer colour (0.2, 0.5, 0.9) x AO on the box: blue dominates.
            double r = 0, b = 0;
            for (size_t i = 0; i < f.id.size(); ++i)
                if (f.id[i] == 2) r += f.color[i * 4], b += f.color[i * 4 + 2];
            CHECK(b > 2 * r);
        }
    }
    rs_session_destroy(s);
}

TEST_CASE("cycles: cameras (perspective, lens shift, parallel) match the reference backend") {
    rs_session* c = cycles_session();
    rs_session* r = make_session();
    REQUIRE(c);
    REQUIRE(r);
    FrameWaiter wc, wr;
    wc.attach(c);
    wr.attach(r);
    box_scene(c);
    box_scene(r);
    auto persp = perspective({6, -8, 5}, {0, 0, 1}, 40);
    auto shifted = persp;
    shifted.lens_shift[0] = 0.15;
    shifted.lens_shift[1] = -0.2;
    auto ortho = persp;
    ortho.projection = RS_PROJ_PARALLEL;
    ortho.ortho_height = 7;
    ortho.lens_shift[1] = 0.1;
    const rs_camera_desc cams[] = {persp, shifted, ortho};
    uint64_t rev = 1;
    for (const auto& cam : cams) {
        CAPTURE(rev);
        rs_camera_set(c, &cam);
        rs_camera_set(r, &cam);
        REQUIRE(rs_scene_commit(c, rev) == RS_OK);
        REQUIRE(rs_scene_commit(r, rev) == RS_OK);
        Frame fc = render(c, wc, rev, 160, 120, RS_MODE_CLAY, 1);
        Frame fr = render(r, wr, rev, 160, 120, RS_MODE_CLAY, 1);
        // Cycles jitters the 1-spp sample inside its pixel filter, the reference
        // samples pixel centres: they differ at silhouettes only.
        CHECK(id_agreement(fc, fr) > 0.95);
        // Depth agrees where both see the same object.
        int n = 0, close = 0;
        for (size_t i = 0; i < fc.id.size(); ++i)
            if (fc.id[i] >= 0 && fc.id[i] == fr.id[i]) {
                ++n;
                close += std::fabs(fc.depth[i] - fr.depth[i]) < 0.05f * fr.depth[i];
            }
        CHECK(close > 0.95 * n);
        ++rev;
    }
    rs_session_destroy(c);
    rs_session_destroy(r);
}

TEST_CASE("cycles: cancel stops an unbounded render promptly") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto rset = settings(320, 240, RS_MODE_PHOTO, 0); // 0 = until cancelled
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait([](const rs_frame_info& f) { return f.samples >= 2; }));
    const auto t0 = std::chrono::steady_clock::now();
    REQUIRE(rs_render_cancel(s) == RS_OK);
    const double cancel_ms =
        std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    MESSAGE("cancel took " << cancel_ms << " ms");
    CHECK(cancel_ms < 2000);
    uint32_t frames;
    {
        std::lock_guard<std::mutex> lock(w.m);
        frames = w.frames;
        CHECK(w.last.converged == 0);
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(300));
    {
        std::lock_guard<std::mutex> lock(w.m);
        CHECK(w.frames == frames); // no callback after cancel returned
    }
    // The last frame stays readable, and a new render starts again after cancel.
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    CHECK(rs_frame_read_linear(s, nullptr, 320 * 16, &fi) == RS_OK);
    CHECK(fi.width == 320);
    Frame f = render(s, w, 1, 48, 32, RS_MODE_CLAY, 2);
    CHECK(f.mean_luminance() > 0.02);
    // Destroying a session while it renders must not hang or crash.
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait([](const rs_frame_info& fr) { return fr.width == 320; }));
    rs_session_destroy(s);
}

TEST_CASE("cycles: a scene edit and commit re-renders with the change") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 64, H = 48;
    auto rset = settings(W, H, RS_MODE_PHOTO, 8);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(1));
    Frame a = read_frame(s, W, H);

    // Edit while the render session is active: recolour the box and move it.
    w.reset();
    auto green = material(0.1f, 0.8f, 0.1f);
    REQUIRE(rs_material_set(s, 1, &green) == RS_OK);
    auto moved = instance(2, -2.5, 1, 0, 1, 1, 2);
    REQUIRE(rs_instance_set(s, 2, &moved) == RS_OK);
    REQUIRE(rs_scene_commit(s, 2) == RS_OK); // restarts the running render
    REQUIRE(w.wait_converged(2));
    Frame b = read_frame(s, W, H);
    CHECK(b.info.scene_revision == 2);
    CHECK(id_agreement(a, b) < 0.97); // the box moved
    double ga = 0, gb = 0;
    int na = 0, nb = 0;
    for (size_t i = 0; i < a.id.size(); ++i) {
        if (a.id[i] == 2) ga += a.color[i * 4 + 1] - a.color[i * 4], ++na;
        if (b.id[i] == 2) gb += b.color[i * 4 + 1] - b.color[i * 4], ++nb;
    }
    REQUIRE(na > 0);
    REQUIRE(nb > 0);
    CHECK(ga / na < 0);  // red box before
    CHECK(gb / nb > 0);  // green box after

    // Hiding the layer removes the box; removing the instance keeps it removed.
    w.reset();
    auto hidden = layer(0.2f, 0.5f, 0.9f, 0);
    REQUIRE(rs_layer_set(s, 1, &hidden) == RS_OK);
    REQUIRE(rs_scene_commit(s, 3) == RS_OK);
    REQUIRE(w.wait_converged(3));
    Frame c = read_frame(s, W, H);
    for (float id : c.id) CHECK(id == -1); // ground and box share layer 1

    // Camera-only edit while rendering: same objects, different view.
    w.reset();
    auto shown = layer(0.2f, 0.5f, 0.9f, 1);
    REQUIRE(rs_layer_set(s, 1, &shown) == RS_OK);
    auto cam = perspective({-8, -6, 4}, {0, 0, 1}, 50);
    REQUIRE(rs_camera_set(s, &cam) == RS_OK);
    REQUIRE(rs_scene_commit(s, 4) == RS_OK);
    REQUIRE(w.wait_converged(4));
    Frame d = read_frame(s, W, H);
    CHECK(id_agreement(b, d) < 0.97);
    CHECK(d.mean_luminance() > 0.02);

    rs::cycles::CyclesStats st;
    REQUIRE(rs::cycles::stats(s->backend.get(), &st));
    CHECK(st.objects == 2);
    rs_session_destroy(s);
}

TEST_CASE("cycles: back-to-back camera commits render the last view even when float sockets match") {
    rs_session* s = cycles_session(have_hip() ? RS_DEVICE_HIP : RS_DEVICE_CPU);
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    constexpr uint32_t W = 96, H = 64;
    Frame previous = render(s, w, 1, W, H, RS_MODE_PHOTO, 1);
    for (int i = 0; i < 12; ++i) {
        w.reset();
        const uint64_t rev = 2 + 2 * i;
        // Alternate between the box and an empty patch of sky. Simulate
        // Rhino's second update during scene upload with sub-float jitter.
        auto cam = perspective({6, -8, 5}, {0, 0, i % 2 ? 1.0 : 30.0}, 40);
        REQUIRE(rs_camera_set(s, &cam) == RS_OK);
        REQUIRE(rs_scene_commit(s, rev) == RS_OK);
        std::this_thread::sleep_for(std::chrono::microseconds(150 * (i % 6)));
        cam.eye[0] += 1e-9;
        REQUIRE(rs_camera_set(s, &cam) == RS_OK);
        REQUIRE(rs_scene_commit(s, rev + 1) == RS_OK);
        REQUIRE(w.wait_converged(rev + 1));
        Frame current = read_frame(s, W, H);
        CHECK(id_agreement(previous, current) < 0.95);
        previous = std::move(current);
    }
    rs_session_destroy(s);
}

TEST_CASE("cycles: transparency and shadow flags survive switching modes and reset for old clients") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto st = settings(96, 64, RS_MODE_CLAY, 4);
    st.flags = RS_RENDER_TRANSPARENT | RS_RENDER_NO_SHADOWS;
    for (auto mode : {RS_MODE_CLAY, RS_MODE_LINE, RS_MODE_MUTED, RS_MODE_PHOTO}) {
        w.reset();
        st.mode = mode;
        REQUIRE(rs_render_start(s, &st) == RS_OK);
        REQUIRE(w.wait_converged(1));
        auto f = read_frame(s, 96, 64);
        int sky = 0, solid = 0, shaded = 0;
        for (size_t i = 0; i < f.id.size(); ++i) {
            sky += f.color[4*i+3] < 0.01f;
            solid += f.color[4*i+3] > 0.99f;
            shaded += f.ao[i] < 1.f;
        }
        CHECK(sky > 20);
        CHECK(solid > 20);
        CHECK(shaded == 0);
    }
    w.reset();
    st.struct_size = offsetof(rs_render_settings, flags);
    REQUIRE(rs_render_start(s, &st) == RS_OK);
    REQUIRE(w.wait_converged(1));
    CHECK(read_frame(s,96,64).color[3] == doctest::Approx(1.f));
    rs_session_destroy(s);
}

TEST_CASE("cycles: CPU denoising produces denoised frames") {
    rs_session* s = cycles_session(RS_DEVICE_CPU, RS_DENOISE_CPU);
    REQUIRE(s);
    CHECK(info_of(s).denoiser == RS_DENOISE_CPU);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    Frame f = render(s, w, 1, 64, 48, RS_MODE_PHOTO, 4);
    CHECK(f.info.denoised == 1);
    CHECK(f.mean_luminance() > 0.02);
    for (float v : f.color) REQUIRE(std::isfinite(v));
    rs_session_destroy(s);
}

TEST_CASE("cycles: HIP render and GPU denoise (skipped without a HIP device)") {
    if (!have_hip()) {
        MESSAGE("no HIP device: skipped");
        return;
    }
    rs_session* s = cycles_session(RS_DEVICE_HIP, RS_DENOISE_AUTO);
    REQUIRE(s);
    const auto si = info_of(s);
    MESSAGE("HIP session: " << si.device_name << ", denoiser " << int(si.denoiser));
    CHECK(si.device == RS_DEVICE_HIP);
    CHECK(si.denoiser == RS_DENOISE_GPU);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    Frame f = render(s, w, 1, 128, 96, RS_MODE_PHOTO, 16);
    CHECK(f.info.denoised == 1);
    CHECK(f.mean_luminance() > 0.02);
    int box = 0;
    for (float id : f.id) box += id == 2;
    CHECK(box > 100);
    rs_session_destroy(s);
}

// ---- failure handling and regression tests ---------------------------------

namespace {

// Restores the process-wide fault injection when a test case ends.
struct FaultGuard {
    rs::cycles::TestFaults& f = rs::cycles::test_faults();
    ~FaultGuard() {
        f.alloc_failures = 0;
        f.device_errors = 0;
        f.gpu_unusable = false;
        f.suppress_denoise = false;
    }
};

rs_render_status status_of(rs_session* s) {
    rs_render_status st{};
    st.struct_size = sizeof st;
    REQUIRE(rs_render_get_status(s, &st) == RS_OK);
    return st;
}

bool wait_failed(rs_session* s, int timeout_ms = 30000) {
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    while (std::chrono::steady_clock::now() < deadline) {
        if (status_of(s).failed) return true;
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    return false;
}

uint32_t sessions_of(rs_session* s) {
    rs::cycles::CyclesStats st;
    REQUIRE(rs::cycles::stats(s->backend.get(), &st));
    return st.sessions;
}

uint32_t frames_of(FrameWaiter& w) {
    std::lock_guard<std::mutex> lock(w.m);
    return w.frames;
}

} // namespace

TEST_CASE("cycles: object ids round-trip object indices beyond INT_MAX") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    // Both indices are exact in float, so the pass must return them exactly.
    const uint32_t ground_index = 0xFFFFFF00u, box_index = 0x7FFFFF80u;
    auto g = instance(1, 0, 0, 0, 0, 1, ground_index);
    auto b = instance(2, 0, 0, 0, 1, 1, box_index);
    REQUIRE(rs_instance_set(s, 1, &g) == RS_OK);
    REQUIRE(rs_instance_set(s, 2, &b) == RS_OK);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    Frame f = render(s, w, 1, 64, 48, RS_MODE_CLAY, 1);
    int ground = 0, box = 0, sky = 0, other = 0;
    for (float id : f.id) {
        if (id == float(ground_index)) ++ground;
        else if (id == float(box_index)) ++box;
        else if (id == -1.0f) ++sky;
        else ++other;
    }
    CHECK(ground > 100);
    CHECK(box > 100);
    CHECK(sky > 0);
    CHECK(other == 0);
    rs_session_destroy(s);
}

TEST_CASE("cycles: an allocation failure during frame readback fails the render, not the process") {
    FaultGuard faults;
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    CHECK(status_of(s).failed == 0);
    const uint32_t sessions = sessions_of(s);

    faults.f.alloc_failures = 1;
    auto rset = settings(64, 48, RS_MODE_CLAY, 0);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(wait_failed(s));
    const auto st = status_of(s);
    MESSAGE("render error: " << st.message);
    CHECK(std::string(st.message).find("out of memory") != std::string::npos);
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
    CHECK(frames_of(w) == 0); // the render stopped at the failed readback

    // The next start recovers (fresh session) and renders normally.
    Frame f = render(s, w, 1, 64, 48, RS_MODE_CLAY, 2);
    CHECK(f.mean_luminance() > 0.02);
    CHECK(status_of(s).failed == 0);
    CHECK(sessions_of(s) == sessions + 1);
    rs_session_destroy(s);
}

TEST_CASE("cycles: a device error during rendering is reported and the next start recovers") {
    FaultGuard faults;
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t sessions = sessions_of(s);

    faults.f.device_errors = 1;
    auto rset = settings(64, 48, RS_MODE_CLAY, 0);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(wait_failed(s));
    const auto st = status_of(s);
    MESSAGE("render error: " << st.message);
    CHECK(std::string(st.message).find("injected device error") != std::string::npos);
    const uint32_t frames = frames_of(w);
    std::this_thread::sleep_for(std::chrono::milliseconds(300));
    CHECK(frames_of(w) == frames); // no frames after the failure

    // A commit while the failed render is "active" restarts it on a new session.
    auto cam = perspective({-8, -6, 4}, {0, 0, 1}, 50);
    REQUIRE(rs_camera_set(s, &cam) == RS_OK);
    w.reset();
    REQUIRE(rs_scene_commit(s, 2) == RS_OK);
    REQUIRE(w.wait([](const rs_frame_info& f) { return f.scene_revision == 2 && f.samples >= 1; }));
    CHECK(status_of(s).failed == 0);
    CHECK(sessions_of(s) == sessions + 1);
    Frame f = render(s, w, 2, 64, 48, RS_MODE_PHOTO, 2);
    CHECK(f.mean_luminance() > 0.02);
    CHECK(info_of(s).device == RS_DEVICE_CPU);
    rs_session_destroy(s);
}

TEST_CASE("cycles: frames report denoised only when a denoised result was used") {
    FaultGuard faults;
    rs_session* s = cycles_session(RS_DEVICE_CPU, RS_DENOISE_CPU);
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    faults.f.suppress_denoise = true; // as if OIDN failed or had not run yet
    Frame a = render(s, w, 1, 64, 48, RS_MODE_PHOTO, 2);
    CHECK(a.info.denoised == 0);
    faults.f.suppress_denoise = false;
    Frame b = render(s, w, 1, 64, 48, RS_MODE_PHOTO, 2);
    CHECK(b.info.denoised == 1);
    rs_session_destroy(s);
}

TEST_CASE("cycles: HIP falls back on denoiser and device failures (skipped without a HIP device)") {
    if (!have_hip()) {
        MESSAGE("no HIP device: skipped");
        return;
    }
    FaultGuard faults;
    {
        // A GPU whose denoiser never produces a result: GPU OIDN -> CPU OIDN -> off.
        faults.f.suppress_denoise = true;
        rs_session* s = cycles_session(RS_DEVICE_HIP, RS_DENOISE_AUTO);
        REQUIRE(s);
        faults.f.suppress_denoise = false;
        const auto si = info_of(s);
        CHECK(si.device == RS_DEVICE_HIP);
        CHECK(si.denoiser == RS_DENOISE_OFF);
        rs_session_destroy(s);
    }
    rs_session* s = cycles_session(RS_DEVICE_HIP, RS_DENOISE_AUTO);
    REQUIRE(s);
    REQUIRE(info_of(s).device == RS_DEVICE_HIP);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    Frame a = render(s, w, 1, 64, 48, RS_MODE_CLAY, 4);
    CHECK(a.info.denoised == 1);

    // The GPU fails mid-render and stays unusable: the next start moves to the CPU.
    faults.f.device_errors = 1;
    faults.f.gpu_unusable = true;
    auto rset = settings(64, 48, RS_MODE_CLAY, 0);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(wait_failed(s));
    Frame b = render(s, w, 1, 64, 48, RS_MODE_CLAY, 4);
    CHECK(b.mean_luminance() > 0.02);
    const auto si = info_of(s);
    MESSAGE("after recovery: " << si.device_name << ", denoiser " << int(si.denoiser));
    CHECK(si.device == RS_DEVICE_CPU);
    CHECK(si.denoiser == RS_DENOISE_CPU);
    CHECK(b.info.denoised == 1);
    CHECK(status_of(s).failed == 0);
    rs_session_destroy(s);
}

TEST_CASE("cycles: incremental object updates and preview/motion pass toggling") {
    rs_session* s = cycles_session(RS_DEVICE_CPU, RS_DENOISE_AUTO);
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);

    // 1. Motion render: Photo keeps depth/object ID (haze stays stable while moving) but omits
    //    AO/normal/albedo while still producing a denoised display frame.
    auto opts = settings(64, 48, RS_MODE_PHOTO, 1);
    opts.flags = RS_RENDER_PREVIEW | RS_RENDER_MOTION;
    w.reset();
    REQUIRE(rs_render_start(s, &opts) == RS_OK);
    REQUIRE(w.wait_converged(1, 30000));
    std::vector<uint8_t> disp(64 * 48 * 4);
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    REQUIRE(rs_frame_read_display(s, disp.data(), 64 * 4, &fi) == RS_OK);
    CHECK(fi.denoised == 1);
    float dummy[64 * 48];
    uint32_t ch = 0;
    CHECK(rs_frame_read_pass(s, RS_PASS_AO, dummy, 64 * 4, &ch) == RS_ERR_NOT_FOUND);
    CHECK(rs_frame_read_pass(s, RS_PASS_DEPTH, dummy, 64 * 4, &ch) == RS_OK);
    CHECK(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, dummy, 64 * 4, &ch) == RS_OK);

    // 2. Settled preview: same depth and object ID passes, still skips AO/normal/albedo in Photo.
    opts.flags = RS_RENDER_PREVIEW;
    opts.max_samples = 2;
    w.reset();
    REQUIRE(rs_render_start(s, &opts) == RS_OK);
    REQUIRE(w.wait_converged(1, 30000));
    CHECK(rs_frame_read_pass(s, RS_PASS_DEPTH, dummy, 64 * 4, &ch) == RS_OK);
    CHECK(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, dummy, 64 * 4, &ch) == RS_OK);
    CHECK(rs_frame_read_pass(s, RS_PASS_AO, dummy, 64 * 4, &ch) == RS_ERR_NOT_FOUND);

    // 3. Full passes (EXR path, flags == 0) restores every auxiliary pass cleanly.
    const Frame full1 = render(s, w, 1, 64, 48, RS_MODE_PHOTO, 2);
    rs::cycles::CyclesStats st1{};
    REQUIRE(rs::cycles::stats(s->backend.get(), &st1));
    CHECK(st1.objects == 2);

    // 4. Incremental move of one instance updates the rendered object IDs without rebuilding meshes.
    auto moved = instance(2, 2.5, 0, 0, 1, 1, 2);
    REQUIRE(rs_instance_set(s, 2, &moved) == RS_OK);
    REQUIRE(rs_scene_commit(s, 2) == RS_OK);
    const Frame full2 = render(s, w, 2, 64, 48, RS_MODE_PHOTO, 2);
    rs::cycles::CyclesStats st2{};
    REQUIRE(rs::cycles::stats(s->backend.get(), &st2));
    CHECK(st2.objects == 2);
    CHECK(st2.mesh_builds == st1.mesh_builds);
    CHECK(id_agreement(full1, full2) < 0.99);

    // 5. Removing an instance deletes only that Cycles object.
    REQUIRE(rs_instance_remove(s, 2) == RS_OK);
    REQUIRE(rs_scene_commit(s, 3) == RS_OK);
    const Frame full3 = render(s, w, 3, 64, 48, RS_MODE_PHOTO, 2);
    rs::cycles::CyclesStats st3{};
    REQUIRE(rs::cycles::stats(s->backend.get(), &st3));
    CHECK(st3.objects == 1);
    CHECK(std::count(full3.id.begin(), full3.id.end(), 2.0f) == 0);
    rs_session_destroy(s);
}

// ---- API 0.7 render modes ---------------------------------------------------

namespace {

// Pixel of a world point for a perspective camera (rs_camera_desc, no shift).
std::pair<int, int> project(const rs_camera_desc& c, uint32_t W, uint32_t H, std::array<double, 3> p) {
    auto sub = [](std::array<double, 3> a, std::array<double, 3> b) { return std::array<double, 3>{a[0] - b[0], a[1] - b[1], a[2] - b[2]}; };
    auto dot = [](std::array<double, 3> a, std::array<double, 3> b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; };
    auto cross = [](std::array<double, 3> a, std::array<double, 3> b) {
        return std::array<double, 3>{a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
    };
    auto norm = [&](std::array<double, 3> a) { const double l = std::sqrt(dot(a, a)); return std::array<double, 3>{a[0] / l, a[1] / l, a[2] / l}; };
    const auto f = norm(sub({c.target[0], c.target[1], c.target[2]}, {c.eye[0], c.eye[1], c.eye[2]}));
    const auto r = norm(cross(f, {c.up[0], c.up[1], c.up[2]}));
    const auto u = cross(r, f);
    const auto d = sub(p, {c.eye[0], c.eye[1], c.eye[2]});
    const double z = dot(d, f), t = std::tan(c.fov_y_deg * 3.14159265358979 / 360.0);
    const double x = dot(d, r) / (z * t), y = dot(d, u) / (z * t); // -1..1 vertically
    return {int(W * 0.5 + x * H * 0.5), int(H * 0.5 - y * H * 0.5)};
}

// Mean colour (rgb) of a (2r+1)^2 window.
std::array<double, 3> mean_rgb(const Frame& f, uint32_t W, std::pair<int, int> px, int r = 1) {
    std::array<double, 3> s{};
    int n = 0;
    for (int y = px.second - r; y <= px.second + r; ++y)
        for (int x = px.first - r; x <= px.first + r; ++x) {
            const float* c = &f.color[(size_t(y) * W + size_t(x)) * 4];
            for (int k = 0; k < 3; ++k) s[k] += c[k];
            ++n;
        }
    for (double& v : s) v /= n;
    return s;
}
double lum(const std::array<double, 3>& c) { return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]; }

Frame render_with(rs_session* s, FrameWaiter& w, uint64_t rev, const rs_render_settings& rset, int timeout_ms = 60000) {
    w.reset();
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(rev, timeout_ms));
    return read_frame(s, rset.width, rset.height);
}

const rs_camera_desc kBoxCamera = perspective({6, -8, 5}, {0, 0, 1}, 40);

} // namespace

TEST_CASE("cycles modes: AO darkens an inside corner and follows distance and strength") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 160, H = 120;
    auto rset = settings(W, H, RS_MODE_AO, 16);
    rset.surface = RS_SURFACE_CLAY;
    const auto corner = project(kBoxCamera, W, H, {0.3, -1.05, 0.0}); // ground at the box's front face
    const auto open = project(kBoxCamera, W, H, {-3.0, -2.5, 0.0});   // ground 2 m from the box
    const auto face = project(kBoxCamera, W, H, {0.3, -1.0, 1.2});    // the box face, mid height
    Frame f = render_with(s, w, 1, rset);
    const double c1 = lum(mean_rgb(f, W, corner)), o1 = lum(mean_rgb(f, W, open)), m1 = lum(mean_rgb(f, W, face));
    MESSAGE("AO corner " << c1 << " open " << o1 << " face " << m1);
    rset.ao_distance = 0.1f;
    f = render_with(s, w, 1, rset);
    const double c_short = lum(mean_rgb(f, W, corner));
    MESSAGE("AO corner at 0.1 m " << c_short);
    CHECK(c_short > c1 + 0.03);
    rset.ao_distance = 1;
    rset.ao_strength = 3;
    f = render_with(s, w, 1, rset);
    const double c_strong = lum(mean_rgb(f, W, corner)), o_strong = lum(mean_rgb(f, W, open));
    MESSAGE("AO corner at strength 3 " << c_strong << " open " << o_strong);
    CHECK(c_strong < c1 - 0.03);
    CHECK(o_strong == doctest::Approx(o1).epsilon(0.03)); // unoccluded stays the surface colour
    rs_session_destroy(s);
}

namespace {

// UV sphere with smooth normals.
struct SphereMesh {
    std::vector<float> p, n;
    std::vector<uint32_t> idx;
    SphereMesh(float radius, int seg = 48, int rings = 24) {
        for (int r = 0; r <= rings; ++r) {
            const double th = 3.14159265358979 * r / rings;
            for (int s2 = 0; s2 <= seg; ++s2) {
                const double ph = 2 * 3.14159265358979 * s2 / seg;
                const float x = float(std::sin(th) * std::cos(ph)), y = float(std::sin(th) * std::sin(ph)), z = float(std::cos(th));
                p.insert(p.end(), {x * radius, y * radius, z * radius});
                n.insert(n.end(), {x, y, z});
            }
        }
        for (int r = 0; r < rings; ++r)
            for (int s2 = 0; s2 < seg; ++s2) {
                const uint32_t a = uint32_t(r * (seg + 1) + s2), b = a + uint32_t(seg + 1);
                idx.insert(idx.end(), {a, b, a + 1, a + 1, b, b + 1});
            }
    }
    rs_mesh_desc desc() const {
        rs_mesh_desc d{};
        d.struct_size = sizeof d;
        d.positions = p.data();
        d.normals = n.data();
        d.vertex_count = uint32_t(p.size() / 3);
        d.indices = idx.data();
        d.triangle_count = uint32_t(idx.size() / 3);
        return d;
    }
};

const rs_camera_desc kSphereCamera = perspective({5, -7, 4}, {0, 0, 0.8}, 40);

// Ground (object 1) + unit sphere at (0, 0, 1) (object 3), sun from the left.
void sphere_scene(rs_session* s) {
    MeshData ground;
    ground.add_box(-10, -10, -0.1f, 10, 10, 0);
    const SphereMesh sphere(1.0f);
    auto gd = ground.desc(), sd = sphere.desc();
    rs_mesh_set(s, 1, &gd);
    rs_mesh_set(s, 3, &sd);
    auto m = material(0.7f, 0.3f, 0.2f);
    rs_material_set(s, 1, &m);
    auto l = layer(0.2f, 0.5f, 0.9f);
    rs_layer_set(s, 1, &l);
    auto g = instance(1, 0, 0, 0, 1, 1, 1);
    auto b = instance(3, 0, 0, 1, 1, 1, 3);
    rs_instance_set(s, 1, &g);
    rs_instance_set(s, 3, &b);
    rs_camera_set(s, &kSphereCamera);
    auto env = sun_sky(-0.7, -0.2, 0.6);
    rs_environment_set(s, &env);
}

// Luminance of each toon band on a surface of this colour (rs::toon in
// key_light.h: shade 0.6 of the colour, slightly cool, up to the colour).
std::vector<double> expected_toon_levels(uint32_t n, std::array<double, 3> colour) {
    std::vector<double> out;
    for (uint32_t k = 0; k < n; ++k) {
        const auto l = rs::toon::level(n, k);
        out.push_back(lum({colour[0] * l[0], colour[1] * l[1], colour[2] * l[2]}));
    }
    return out;
}

} // namespace

TEST_CASE("cycles modes: toon gives the requested tone levels and a cast shadow the no-shadows flag removes") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    sphere_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 200, H = 150;
    const double clay = lum({0.80, 0.77, 0.71});
    for (uint32_t bands : {2u, 3u, 5u}) {
        CAPTURE(bands);
        auto rset = settings(W, H, RS_MODE_TOON, 8);
        rset.surface = RS_SURFACE_CLAY;
        rset.toon_bands = bands;
        const Frame f = render_with(s, w, 1, rset);
        const auto levels = expected_toon_levels(bands, {0.80, 0.77, 0.71});
        std::vector<int> hits(bands, 0);
        int total = 0, matched = 0;
        for (size_t i = 0; i < f.id.size(); ++i) {
            if (f.id[i] != 3) continue;
            ++total;
            const double l = 0.2126 * f.color[i * 4] + 0.7152 * f.color[i * 4 + 1] + 0.0722 * f.color[i * 4 + 2];
            for (uint32_t k = 0; k < bands; ++k)
                if (std::fabs(l - levels[k]) < 0.01 * clay) {
                    ++hits[k];
                    ++matched;
                }
        }
        // Flat bands: nearly every sphere pixel sits exactly on one of the
        // levels (the rest are anti-aliased band edges), and every level shows.
        MESSAGE("bands " << bands << ": " << matched << " of " << total << " pixels on a level");
        CHECK(matched > 0.85 * total);
        for (uint32_t k = 0; k < bands; ++k) CHECK(hits[k] > total / 40);
    }
    // Cast shadow on the ground (clay, lit at the top level), gone without shadows.
    const auto shadow_px = project(kSphereCamera, W, H, {1.4, 0.4, 0.0});
    const auto lit_px = project(kSphereCamera, W, H, {-2.0, -1.0, 0.0});
    auto rset = settings(W, H, RS_MODE_TOON, 4);
    rset.surface = RS_SURFACE_CLAY;
    Frame f = render_with(s, w, 1, rset);
    const double shadow = lum(mean_rgb(f, W, shadow_px)), lit = lum(mean_rgb(f, W, lit_px));
    CHECK(lit == doctest::Approx(clay).epsilon(0.01));
    CHECK(shadow == doctest::Approx(expected_toon_levels(3, {0.80, 0.77, 0.71})[0]).epsilon(0.02));
    rset.flags = RS_RENDER_NO_SHADOWS;
    f = render_with(s, w, 1, rset);
    CHECK(lum(mean_rgb(f, W, shadow_px)) == doctest::Approx(clay).epsilon(0.01));
    // The background is a flat pale colour.
    CHECK(f.id[0] == -1);
    CHECK(f.color[0] > 0.7f);
    CHECK(f.color[0] == doctest::Approx(f.color[(size_t(W) * H - 1) * 4]));
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: surface override - clay ignores the material colour, material and layer keep theirs") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s); // material (0.7, 0.3, 0.2), layer (0.2, 0.5, 0.9)
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 96, H = 72;
    auto box_mean = [&](const Frame& f, bool albedo) {
        std::array<double, 3> c{};
        int n = 0;
        for (size_t i = 0; i < f.id.size(); ++i)
            if (f.id[i] == 2) {
                for (int k = 0; k < 3; ++k) c[k] += (albedo ? f.albedo : f.color)[i * 4 + k];
                ++n;
            }
        for (double& v : c) v /= std::max(n, 1);
        return c;
    };
    for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_AO, RS_MODE_TOON}) {
        CAPTURE(int(mode));
        auto rset = settings(W, H, mode, 4);
        rset.surface = RS_SURFACE_MATERIAL;
        const auto mat = box_mean(render_with(s, w, 1, rset), true);
        CHECK(mat[0] > 2.5 * mat[2]); // red-brown material
        rset.surface = RS_SURFACE_CLAY;
        const Frame fc = render_with(s, w, 1, rset);
        const auto clay = box_mean(fc, true);
        CHECK(clay[0] == doctest::Approx(0.80).epsilon(0.02));
        CHECK(clay[2] == doctest::Approx(0.71).epsilon(0.02));
        const auto clay_c = box_mean(fc, false);
        CHECK(clay_c[0] < 1.6 * clay_c[2]); // the shading is neutral too
        rset.clay_color[0] = 0.2f, rset.clay_color[1] = 0.8f, rset.clay_color[2] = 0.3f;
        const auto green = box_mean(render_with(s, w, 1, rset), false);
        CHECK(green[1] > 2 * green[0]);
        rset.clay_color[0] = rset.clay_color[1] = rset.clay_color[2] = 0;
        rset.surface = RS_SURFACE_LAYER;
        const auto lay = box_mean(render_with(s, w, 1, rset), false);
        CHECK(lay[2] > 2 * lay[0]); // blue layer
    }
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: glass stays see-through under clay and layer surfaces") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    // A glass pane on a red layer between the camera and the (blue-layer) box.
    MeshData pane;
    pane.add_box(0.9f, -2.52f, 1.3f, 2.1f, -2.5f, 2.4f);
    auto pd = pane.desc();
    rs_mesh_set(s, 5, &pd);
    auto glass = material(0.9f, 0.9f, 0.9f, 0.05f, 0, 1.0f);
    rs_material_set(s, 5, &glass);
    auto red = layer(0.9f, 0.1f, 0.1f);
    rs_layer_set(s, 5, &red);
    auto pi = instance(5, 0, 0, 0, 5, 5, 5);
    rs_instance_set(s, 5, &pi);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 160, H = 120;
    const auto through = project(kBoxCamera, W, H, {1.52, -2.51, 1.86}); // in front of the box face
    for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_AO, RS_MODE_TOON}) {
        CAPTURE(int(mode));
        auto rset = settings(W, H, mode, 16);
        rset.surface = RS_SURFACE_LAYER;
        const Frame f = render_with(s, w, 1, rset);
        const auto c = mean_rgb(f, W, through);
        MESSAGE("through the pane " << c[0] << " " << c[1] << " " << c[2]);
        CHECK(c[2] > 1.15 * c[0]); // the blue box shows through, not the red pane layer
    }
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: x-ray shows geometry behind a wall") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    MeshData wall, box;
    wall.add_box(-3, -2.05f, 0, 3, -2, 3);
    box.add_box(-1, -1, 0, 1, 1, 2);
    auto wd = wall.desc(), bd = box.desc();
    rs_mesh_set(s, 1, &wd);
    rs_mesh_set(s, 2, &bd);
    auto wi = instance(1, 0, 0, 0, 1, 1, 1), bi = instance(2, 0, 0, 0, 1, 1, 2);
    rs_instance_set(s, 1, &wi);
    rs_instance_set(s, 2, &bi);
    const auto cam = perspective({0, -8, 1.5}, {0, 0, 1}, 40);
    rs_camera_set(s, &cam);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 160, H = 120;
    const auto behind_box = project(cam, W, H, {0.0, -2.0, 1.5});
    const auto behind_sky = project(cam, W, H, {2.4, -2.0, 2.6});
    auto rset = settings(W, H, RS_MODE_XRAY, 4);
    Frame f = render_with(s, w, 1, rset);
    CHECK(f.id[size_t(behind_box.second) * W + behind_box.first] == 1);
    CHECK(f.id[size_t(behind_sky.second) * W + behind_sky.first] == 1);
    const double a = lum(mean_rgb(f, W, behind_box)), b = lum(mean_rgb(f, W, behind_sky));
    MESSAGE("x-ray wall over the box " << a << ", over the background " << b);
    CHECK(a > 1.3 * b);
    CHECK(f.color[0] < 0.05f); // dark background
    // Photo: the opaque wall hides the box, both pixels match.
    rset.mode = RS_MODE_PHOTO;
    rset.max_samples = 16;
    f = render_with(s, w, 1, rset);
    CHECK(lum(mean_rgb(f, W, behind_box)) == doctest::Approx(lum(mean_rgb(f, W, behind_sky))).epsilon(0.1));
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: soft edges round the shading near an edge and nowhere else") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    const auto cam = perspective({3, -5, 1.2}, {1, -1, 1}, 30);
    rs_camera_set(s, &cam);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 200, H = 150;
    const auto near_edge = project(cam, W, H, {0.95, -1.0, 1.0}); // front face, 5 cm from the x = 1 edge
    const auto centre = project(cam, W, H, {0.0, -1.0, 1.0});
    for (rs_surface surface : {RS_SURFACE_MATERIAL, RS_SURFACE_CLAY}) {
        CAPTURE(int(surface));
        auto rset = settings(W, H, RS_MODE_PHOTO, 8);
        rset.surface = surface;
        const Frame hard = render_with(s, w, 1, rset);
        rset.flags = RS_RENDER_SOFT_EDGES;
        rset.edge_radius = 0.1f;
        const Frame soft = render_with(s, w, 1, rset);
        auto nx = [&](const Frame& f, std::pair<int, int> px) { return f.normal[(size_t(px.second) * W + px.first) * 4]; };
        // The front face normal is (0, -1, 0); near the edge it bends towards +x.
        CHECK(std::fabs(nx(hard, near_edge)) < 0.02);
        CHECK(nx(soft, near_edge) > 0.1);
        CHECK(std::fabs(nx(soft, centre)) < 0.02);
        // Shading changes near the edge, not in the middle of the face.
        const double dc = std::fabs(lum(mean_rgb(soft, W, centre)) - lum(mean_rgb(hard, W, centre)));
        const double de = std::fabs(lum(mean_rgb(soft, W, near_edge)) - lum(mean_rgb(hard, W, near_edge)));
        MESSAGE("soft edges: shading change at the centre " << dc << ", near the edge " << de);
        CHECK(de > 2 * dc);
    }
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: every mode and surface gives a distinct picture and switching back restores it") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 64, H = 48;
    struct V {
        rs_mode mode;
        rs_surface surface;
    };
    const V variants[] = {{RS_MODE_PHOTO, RS_SURFACE_MATERIAL}, {RS_MODE_PHOTO, RS_SURFACE_CLAY},
                          {RS_MODE_AO, RS_SURFACE_MATERIAL},    {RS_MODE_AO, RS_SURFACE_CLAY},
                          {RS_MODE_TOON, RS_SURFACE_MATERIAL},  {RS_MODE_TOON, RS_SURFACE_LAYER},
                          {RS_MODE_XRAY, RS_SURFACE_MATERIAL},  {RS_MODE_SKETCH, RS_SURFACE_MATERIAL},
                          {RS_MODE_RESIN, RS_SURFACE_MATERIAL}, {RS_MODE_RESIN, RS_SURFACE_CLAY},
                          {RS_MODE_PHOTO, RS_SURFACE_MATERIAL}};
    std::vector<Frame> frames;
    for (const V& v : variants) {
        auto rset = settings(W, H, v.mode, 4);
        rset.surface = v.surface;
        frames.push_back(render_with(s, w, 1, rset));
        for (float c : frames.back().color) REQUIRE(std::isfinite(c));
    }
    auto diff = [](const Frame& a, const Frame& b) {
        double d = 0;
        for (size_t i = 0; i < a.color.size(); i += 4)
            for (int k = 0; k < 3; ++k) d += std::fabs(a.color[i + k] - b.color[i + k]);
        return d / double(a.color.size() / 4 * 3);
    };
    for (size_t i = 0; i + 1 < std::size(variants); ++i)
        for (size_t j = i + 1; j + 1 < std::size(variants); ++j) {
            CAPTURE(i);
            CAPTURE(j);
            CHECK(diff(frames[i], frames[j]) > 0.02);
        }
    // Photo after every other mode (Resin last) renders like the first Photo frame.
    CHECK(diff(frames.front(), frames.back()) < 0.03);
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: Photo renders the same after a clay or layer surface and back") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 64, H = 48;
    auto photo = [&](rs_surface surface) {
        auto rset = settings(W, H, RS_MODE_PHOTO, 8);
        rset.surface = surface;
        return render_with(s, w, 1, rset);
    };
    auto mean = [](const Frame& f) {
        double d = 0;
        for (size_t i = 0; i < f.color.size(); i += 4)
            for (int k = 0; k < 3; ++k) d += f.color[i + k];
        return d / double(f.color.size() / 4 * 3);
    };
    const double first = mean(photo(RS_SURFACE_MATERIAL));
    REQUIRE(first > 0.01);
    for (rs_surface other : {RS_SURFACE_CLAY, RS_SURFACE_LAYER}) {
        CAPTURE(other);
        photo(other);
        const double back = mean(photo(RS_SURFACE_MATERIAL));
        MESSAGE("photo material " << first << ", after surface " << int(other) << " and back " << back);
        CHECK(back == doctest::Approx(first).epsilon(0.05));
    }
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: colour amount lays the material or layer colour over the clay colour") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 160, H = 120;
    // The box (material 1, layer 1; the ground slab has the default material).
    const auto open = project(kBoxCamera, W, H, {0.3, -1.0, 1.2}); // the box face, mid height: unoccluded
    // Material: a constant colour (folded in C++); layer: the object info
    // colour (gamma nodes in the graph). Both use the same formula.
    for (rs_surface surface : {RS_SURFACE_MATERIAL, RS_SURFACE_LAYER}) {
        CAPTURE(int(surface));
        auto rset = settings(W, H, RS_MODE_AO, 16);
        rset.surface = surface;
        const auto full = mean_rgb(render_with(s, w, 1, rset), W, open);
        rset.color_amount = 1;
        const auto one = mean_rgb(render_with(s, w, 1, rset), W, open);
        rset.color_amount = 0.5f;
        const auto half = mean_rgb(render_with(s, w, 1, rset), W, open);
        rset.surface = RS_SURFACE_CLAY;
        rset.color_amount = 0;
        const auto clay = mean_rgb(render_with(s, w, 1, rset), W, open);
        MESSAGE("full " << full[0] << "," << full[1] << "," << full[2] << " half " << half[0] << "," << half[1] << ","
                        << half[2] << " clay " << clay[0] << "," << clay[1] << "," << clay[2]);
        for (int k = 0; k < 3; ++k) {
            CAPTURE(k);
            CHECK(one[k] == doctest::Approx(full[k]).epsilon(0.01)); // 1 is the full colour, as before
            // The occlusion scales clay and colour alike, and the display-value
            // blend is homogeneous, so the fade of the two renders is the expectation.
            CHECK(half[k] == doctest::Approx(rs::fade_over_clay(float(clay[k]), float(full[k]), 0.5f)).epsilon(0.04));
            if (std::fabs(clay[k] - full[k]) > 0.2) {
                CHECK(half[k] > std::min(full[k], clay[k]) + 0.05);
                CHECK(half[k] < std::max(full[k], clay[k]) - 0.05);
            }
        }
    }
    // A change of the amount alone rebuilds the shaders; Photo ignores it.
    auto rset = settings(W, H, RS_MODE_TOON, 8);
    rset.color_amount = 0.3f;
    const auto toon_faded = mean_rgb(render_with(s, w, 1, rset), W, open);
    rset.color_amount = 1;
    const auto toon_full = mean_rgb(render_with(s, w, 1, rset), W, open);
    CHECK(toon_faded[1] > toon_full[1] + 0.1); // the red material's green rises towards the clay
    rset = settings(W, H, RS_MODE_PHOTO, 4);
    const auto photo = mean_rgb(render_with(s, w, 1, rset), W, open);
    rset.color_amount = 0.3f;
    const auto photo_faded = mean_rgb(render_with(s, w, 1, rset), W, open);
    for (int k = 0; k < 3; ++k) CHECK(photo_faded[k] == doctest::Approx(photo[k]).epsilon(0.02));
    rs_session_destroy(s);
}

// ---- RS_MODE_RESIN ----

namespace {

// A green wall (left half: an opaque material; right half: the same colour as
// glass) in front of a white box, lit by sun and sky. Returns the camera.
rs_camera_desc resin_wall_scene(rs_session* s) {
    MeshData wall, pane, box;
    wall.add_box(-3, -2.05f, 0, 0, -2, 3);
    pane.add_box(0, -2.05f, 0, 3, -2, 3);
    box.add_box(-2.5f, -1, 0, -0.5f, 1, 2);
    auto wd = wall.desc(), pd = pane.desc(), bd = box.desc();
    rs_mesh_set(s, 1, &wd);
    rs_mesh_set(s, 2, &pd);
    rs_mesh_set(s, 3, &bd);
    auto green = material(0.25f, 0.75f, 0.35f), glass = material(0.25f, 0.75f, 0.35f, 0.05f, 0, 1.0f),
         white = material(0.9f, 0.9f, 0.9f);
    rs_material_set(s, 1, &green);
    rs_material_set(s, 2, &glass);
    rs_material_set(s, 3, &white);
    auto wi = instance(1, 0, 0, 0, 1, 1, 1), pi = instance(2, 0, 0, 0, 2, 1, 2), bi = instance(3, 0, 0, 0, 3, 1, 3);
    rs_instance_set(s, 1, &wi);
    rs_instance_set(s, 2, &pi);
    rs_instance_set(s, 3, &bi);
    const auto cam = perspective({0, -8, 1.5}, {0, 0, 1.5}, 40);
    rs_camera_set(s, &cam);
    auto env = sun_sky(0.3, -0.7, 0.65);
    rs_environment_set(s, &env);
    return cam;
}

double mean_alpha(const Frame& f, uint32_t W, std::pair<int, int> px, int r = 1) {
    double a = 0;
    int n = 0;
    for (int y = px.second - r; y <= px.second + r; ++y)
        for (int x = px.first - r; x <= px.first + r; ++x, ++n) a += f.color[(size_t(y) * W + size_t(x)) * 4 + 3];
    return a / n;
}

} // namespace

TEST_CASE("cycles modes: resin lets the view through by its opacity, clearer for glass, tinted by the resin") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    const auto cam = resin_wall_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 160, H = 120;
    const auto wall_sky = project(cam, W, H, {-2.0, -2.06, 2.7});  // opaque material, sky behind
    const auto glass_sky = project(cam, W, H, {2.0, -2.06, 2.7});  // glass, sky behind
    const auto wall_box = project(cam, W, H, {-1.5, -2.06, 1.0});  // opaque material, the box behind
    // Over a transparent film, alpha is what the resin holds back.
    double last_wall = -1, last_glass = -1;
    for (float opacity : {0.2f, 0.5f, 0.8f, 1.0f}) {
        CAPTURE(opacity);
        auto rset = settings(W, H, RS_MODE_RESIN, 16);
        rset.flags = RS_RENDER_TRANSPARENT;
        rset.resin_opacity = opacity;
        const Frame f = render_with(s, w, 1, rset);
        for (float c : f.color) REQUIRE(std::isfinite(c));
        const double wall = mean_alpha(f, W, wall_sky), glass = mean_alpha(f, W, glass_sky);
        MESSAGE("resin opacity " << opacity << ": wall holds back " << wall << ", glass " << glass);
        CHECK(wall > last_wall + 0.05); // lower opacity lets more through
        CHECK(glass > last_glass);
        CHECK(glass < wall);            // glass is clearer at every opacity,
        if (opacity >= 0.5f) CHECK(glass < wall - 0.15); // clearly so once the resin is dense
        if (opacity < 1.0f) CHECK(wall < 0.95); // some of the view always comes through below 1
        if (opacity == 1.0f) {
            CHECK(wall > 0.98);         // solid plastic hides what is behind
            CHECK(glass < 0.6);         // glass still lets the view through
        }
        last_wall = wall, last_glass = glass;
    }
    // On the sky background: the white box seen through the wall is green.
    auto rset = settings(W, H, RS_MODE_RESIN, 16);
    rset.resin_opacity = 0.3f;
    Frame f = render_with(s, w, 1, rset);
    const auto box = mean_rgb(f, W, wall_box), sky = mean_rgb(f, W, wall_sky);
    MESSAGE("resin 0.3: box through the wall " << box[0] << "," << box[1] << "," << box[2] << ", sky through it " << sky[0]
                                                << "," << sky[1] << "," << sky[2]);
    CHECK(box[1] > 1.2 * box[0]);
    CHECK(box[1] > 1.2 * box[2]);
    rset.resin_opacity = 1.0f;
    f = render_with(s, w, 1, rset);
    const auto solid_box = mean_rgb(f, W, wall_box), solid_sky = mean_rgb(f, W, wall_sky);
    MESSAGE("resin 1: wall over the box " << lum(solid_box) << ", over the sky " << lum(solid_sky));
    // The solid wall looks the same over the box and over the sky. (How much
    // of the box shows at lower opacity is measured through alpha, above and in
    // the frosted case below: a white box and the sky are too alike in colour.)
    CHECK(lum(solid_box) == doctest::Approx(lum(solid_sky)).epsilon(0.1));
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: resin is frosted, so an edge seen through it is soft") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    const auto cam = resin_wall_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 160, H = 120;
    // The top front edge of the box, a metre behind the wall. Over a transparent
    // film the rows below it hold back more (wall and box) than the rows above
    // (wall only).
    const auto left = project(cam, W, H, {-2.1, -1.0, 2.0}), right = project(cam, W, H, {-0.9, -1.0, 2.0});
    REQUIRE(left.second == right.second);
    REQUIRE(right.first - left.first >= 20);
    auto row_alpha = [&](const Frame& f, int dy) {
        double a = 0;
        for (int x = left.first; x <= right.first; ++x) a += f.color[(size_t(left.second + dy) * W + size_t(x)) * 4 + 3];
        return a / (right.first - left.first + 1);
    };
    auto rset = settings(W, H, RS_MODE_RESIN, 128);
    rset.flags = RS_RENDER_TRANSPARENT;
    rset.resin_opacity = 0.3f;
    const Frame f = render_with(s, w, 1, rset);
    // Image rows grow downwards: +dy is below the edge, over the box. The haze
    // (kResinHaze through both faces of the wall) reaches about 9 rows.
    const double above = (row_alpha(f, -13) + row_alpha(f, -12)) / 2, below = row_alpha(f, 3);
    const double step = below - above, centre = row_alpha(f, 1) - row_alpha(f, -1);
    const double tail = (row_alpha(f, -4) + row_alpha(f, -3)) / 2 - above;
    MESSAGE("resin 0.3: the box edge through the wall steps " << step << ", " << centre << " of it in the 2 rows at the edge and "
                                                             << tail << " more than 3 rows above it");
    CHECK(step > 0.08);
    // A sharp edge would make nearly the whole step at the edge and none above it.
    CHECK(centre < 0.6 * step);
    CHECK(tail > 0.1 * step);
    rs_session_destroy(s);
}

TEST_CASE("cycles modes: a backdrop seen through resin takes the resin's colour") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    const auto cam = resin_wall_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 160, H = 120;
    const auto wall = project(cam, W, H, {-2.0, -2.06, 2.7}); // the wall, nothing behind it
    const std::pair<int, int> empty{int(W / 2), 4};           // above the wall
    auto rset = settings(W, H, RS_MODE_RESIN, 32);
    rset.flags = RS_RENDER_TRANSPARENT;
    rset.surface = RS_SURFACE_CLAY;
    rset.clay_color[0] = 0.871f, rset.clay_color[1] = 0.352f, rset.clay_color[2] = 0.030f; // amber
    rset.resin_opacity = 0.5f;
    const Frame f = render_with(s, w, 1, rset);
    for (float c : f.color) REQUIRE(std::isfinite(c));
    // The same frame without and with a white backdrop (the look does not restart the render).
    auto display = [&](rs_backdrop backdrop) {
        rs_look_desc look = rs::default_look();
        look.backdrop = backdrop;
        for (int c = 0; c < 3; ++c) look.backdrop_color[c] = 1.f;
        REQUIRE(rs_look_set(s, &look) == RS_OK);
        std::vector<uint8_t> px(size_t(W) * H * 4);
        rs_frame_info fi{};
        fi.struct_size = sizeof fi;
        REQUIRE(rs_frame_read_display(s, px.data(), W * 4, &fi) == RS_OK);
        return px;
    };
    auto mean = [&](const std::vector<uint8_t>& px, std::pair<int, int> at) {
        std::array<double, 4> m{};
        for (int y = at.second - 1; y <= at.second + 1; ++y)
            for (int x = at.first - 1; x <= at.first + 1; ++x)
                for (int c = 0; c < 4; ++c) m[size_t(c)] += px[(size_t(y) * W + size_t(x)) * 4 + size_t(c)] / 9.0;
        return m;
    };
    const auto bare = mean(display(RS_BACKDROP_NONE), wall);
    const auto sheet = display(RS_BACKDROP_SOLID);
    const auto on_sheet = mean(sheet, wall), open = mean(sheet, empty);
    MESSAGE("amber resin on white: " << on_sheet[0] << "," << on_sheet[1] << "," << on_sheet[2] << "; alone "
                                     << bare[0] << "," << bare[1] << "," << bare[2] << " alpha " << bare[3]);
    for (int c = 0; c < 4; ++c) CHECK(open[size_t(c)] > 254.9); // nothing in front: the sheet itself
    CHECK(on_sheet[3] > 254.9);
    CHECK(bare[3] > 60);  // the wall holds part of the sheet back,
    CHECK(bare[3] < 235); // and lets part of it through
    // That part is amber: red most, blue least, and blue well below the grey an
    // alpha-only composite would add (bare + 255 x (1 - alpha)).
    const double grey_blue = bare[2] + (255.0 - bare[3]);
    CHECK(on_sheet[0] > on_sheet[1] + 15);
    CHECK(on_sheet[1] > on_sheet[2] + 30);
    CHECK(on_sheet[2] + 15 < grey_blue);
    // The sheet adds to the wall's own colour instead of greying it.
    CHECK(on_sheet[0] - on_sheet[2] > bare[0] - bare[2] + 20);
    rs_session_destroy(s);
}

// ---- RS_RENDER_AO_OVERLAY ----

TEST_CASE("cycles: the AO overlay reaches preview renders and leaves the render itself unchanged") {
    rs_session* s = cycles_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 160, H = 120;
    rs_look_desc look = rs::default_look();
    look.auto_exposure = 0;
    REQUIRE(rs_look_set(s, &look) == RS_OK);
    const auto corner = project(kBoxCamera, W, H, {0.3, -1.05, 0.0});
    const auto open = project(kBoxCamera, W, H, {-3.0, -2.5, 0.0});
    auto display = [&] {
        std::vector<uint8_t> px(size_t(W) * H * 4);
        rs_frame_info fi{};
        fi.struct_size = sizeof fi;
        REQUIRE(rs_frame_read_display(s, px.data(), W * 4, &fi) == RS_OK);
        return px;
    };
    auto green = [&](const std::vector<uint8_t>& px, std::pair<int, int> p) { return int(px[(size_t(p.second) * W + p.first) * 4 + 1]); };
    for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_TOON}) {
        CAPTURE(mode);
        auto rset = settings(W, H, mode, 16);
        rset.flags |= RS_RENDER_PREVIEW;
        w.reset();
        REQUIRE(rs_render_start(s, &rset) == RS_OK);
        REQUIRE(w.wait_converged(1));
        // Off by default: a Photo or Toon preview traces no AO rays.
        std::vector<float> ao(size_t(W) * H);
        uint32_t ch = 0;
        CHECK(rs_frame_read_pass(s, RS_PASS_AO, ao.data(), W * 4, &ch) != RS_OK);
        const auto off = display();
        std::vector<float> lin_off(size_t(W) * H * 4), lin_on(lin_off.size());
        rs_frame_info fi{};
        fi.struct_size = sizeof fi;
        REQUIRE(rs_frame_read_linear(s, lin_off.data(), W * 16, &fi) == RS_OK);

        rset.flags |= RS_RENDER_AO_OVERLAY;
        rset.ao_distance = 1.5f;
        w.reset();
        REQUIRE(rs_render_start(s, &rset) == RS_OK);
        REQUIRE(w.wait_converged(1));
        CHECK(rs_frame_read_pass(s, RS_PASS_AO, ao.data(), W * 4, &ch) == RS_OK);
        REQUIRE(rs_frame_read_linear(s, lin_on.data(), W * 16, &fi) == RS_OK);
        CHECK(lin_on == lin_off); // the AO pass and its distance change nothing else
        const auto on = display();
        MESSAGE("corner " << green(off, corner) << " -> " << green(on, corner) << ", open " << green(off, open) << " -> "
                          << green(on, open));
        CHECK(green(on, corner) < green(off, corner) * 0.9); // relative: Toon's corner is in shadow
        CHECK(green(on, open) >= green(off, open) - 3);
        CHECK(on[1] == off[1]); // the sky in the corner
        REQUIRE(rs_render_cancel(s) == RS_OK);
    }
    rs_session_destroy(s);
}

// ---- shadow-only ground over a transparent background ----

namespace {

// Mean colour over the pixels that show the sphere (object 3) in both frames.
std::array<double, 3> model_mean(const Frame& f, const Frame& other) {
    std::array<double, 3> s{};
    size_t n = 0;
    for (size_t i = 0; i < f.id.size(); ++i)
        if (f.id[i] == 3 && other.id[i] == 3 && f.color[i * 4 + 3] > 0.999f) {
            for (int k = 0; k < 3; ++k) s[k] += f.color[i * 4 + k];
            ++n;
        }
    REQUIRE(n > 500);
    for (double& v : s) v /= double(n);
    return s;
}

// Colour, object id, depth and (when the mode renders it) normal.
Frame read_ground_frame(rs_session* s, FrameWaiter& w, uint64_t rev, const rs_render_settings& rset) {
    w.reset();
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(rev, 60000));
    const uint32_t W = rset.width, H = rset.height;
    Frame f;
    f.info.struct_size = sizeof f.info;
    f.color.resize(size_t(W) * H * 4);
    f.id.resize(size_t(W) * H);
    f.depth.resize(size_t(W) * H);
    REQUIRE(rs_frame_read_linear_into(s, f.color.data(), W * 16, W, H, &f.info) == RS_OK);
    REQUIRE(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, f.id.data(), W * 4, nullptr) == RS_OK);
    REQUIRE(rs_frame_read_pass(s, RS_PASS_DEPTH, f.depth.data(), W * 4, nullptr) == RS_OK);
    f.normal.resize(size_t(W) * H * 4);
    if (rs_frame_read_pass(s, RS_PASS_NORMAL, f.normal.data(), W * 16, nullptr) != RS_OK) f.normal.clear();
    return f;
}

} // namespace

TEST_CASE("cycles: the generated ground over a transparent film leaves only its shadow, in alpha") {
    // A sphere with nothing under it: RS_RENDER_GROUND generates the ground.
    rs_session* s = cycles_session(RS_DEVICE_CPU, RS_DENOISE_CPU);
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    sphere_scene(s);
    REQUIRE(rs_instance_remove(s, 1) == RS_OK);
    // Photo's ground is the document's (automatic: at the model's base), so
    // the opaque render has the same ground to compare with.
    auto env = sun_sky(-0.7, -0.2, 0.6);
    env.ground_mode = 2;
    rs_environment_set(s, &env);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 200, H = 150;
    const auto shadow_px = project(kSphereCamera, W, H, {1.4, 0.4, 0.0}); // the sun's cast shadow
    const auto contact_px = project(kSphereCamera, W, H, {1.05, -0.35, 0.0}); // beside the sphere's foot
    const auto lit_px = project(kSphereCamera, W, H, {-2.5, -1.5, 0.0});
    for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_AO, RS_MODE_TOON}) {
        CAPTURE(int(mode));
        auto rset = settings(W, H, mode, mode == RS_MODE_TOON ? 8 : 32);
        rset.surface = RS_SURFACE_CLAY;
        rset.flags = RS_RENDER_GROUND;
        const Frame opaque = read_ground_frame(s, w, 1, rset);
        rset.flags = RS_RENDER_GROUND | RS_RENDER_TRANSPARENT;
        const Frame t = read_ground_frame(s, w, 1, rset);
        if (mode == RS_MODE_PHOTO) CHECK(t.info.denoised);

        // Opaque: the ground is there as before.
        CHECK(mean_alpha(opaque, W, lit_px) == doctest::Approx(1.0));
        CHECK(lum(mean_rgb(opaque, W, lit_px)) > 0.3);

        // Transparent: the unshadowed ground is gone...
        CHECK(mean_alpha(t, W, lit_px) < 0.03);
        CHECK(lum(mean_rgb(t, W, lit_px)) < 0.002);
        // ...and the shadow stays as black with partial alpha.
        const auto dark_px = mode == RS_MODE_AO ? contact_px : shadow_px;
        const double a = mean_alpha(t, W, dark_px);
        MESSAGE("shadow alpha " << a);
        CHECK(a > 0.1);
        CHECK(a < 0.95);
        CHECK(lum(mean_rgb(t, W, dark_px)) < 0.002);

        // The model looks as it does on the opaque ground.
        const auto mt = model_mean(t, opaque), mo = model_mean(opaque, t);
        for (int k = 0; k < 3; ++k) CHECK(mt[k] == doctest::Approx(mo[k]).epsilon(0.03));

        // The ground is in no pass: no object id, depth, normal or albedo.
        size_t ground_px = 0;
        for (size_t i = 0; i < t.id.size(); ++i) {
            CHECK((t.id[i] == -1.0f || t.id[i] == 3.0f));
            if (t.id[i] != -1.0f) continue;
            ++ground_px;
            if (!std::isinf(t.depth[i])) FAIL_CHECK("ground depth at " << i);
            if (!t.normal.empty() && (t.normal[i * 4] != 0 || t.normal[i * 4 + 1] != 0 || t.normal[i * 4 + 2] != 0))
                FAIL_CHECK("ground normal at " << i);
        }
        CHECK(ground_px > size_t(W) * H / 2);

        // Live preview: few samples, preview flag, the same picture in outline.
        rset.flags |= RS_RENDER_PREVIEW;
        rset.max_samples = 2;
        const Frame p = read_ground_frame(s, w, 1, rset);
        MESSAGE("preview alpha lit " << mean_alpha(p, W, lit_px) << " shadow " << mean_alpha(p, W, dark_px));
        CHECK(mean_alpha(p, W, lit_px) < 0.05);
        CHECK(mean_alpha(p, W, dark_px) > 0.05);
    }
    // Photo without a document ground: over a transparent film the ground
    // switch still gives the model a shadow-only ground.
    env.ground_mode = 0;
    rs_environment_set(s, &env);
    REQUIRE(rs_scene_commit(s, 2) == RS_OK);
    auto rset = settings(W, H, RS_MODE_PHOTO, 16);
    rset.flags = RS_RENDER_GROUND | RS_RENDER_TRANSPARENT;
    const Frame t = read_ground_frame(s, w, 2, rset);
    CHECK(mean_alpha(t, W, lit_px) < 0.03);
    CHECK(mean_alpha(t, W, shadow_px) > 0.1);
    rset.flags = RS_RENDER_TRANSPARENT;
    CHECK(mean_alpha(read_ground_frame(s, w, 2, rset), W, shadow_px) < 0.01);
    rs_session_destroy(s);
}
