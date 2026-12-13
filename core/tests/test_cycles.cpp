// Cycles backend tests (built only with RS_WITH_CYCLES). CPU tests always run;
// HIP tests run when Cycles reports a HIP device and are skipped otherwise.
#include <doctest/doctest.h>

#include "backends/cycles/cycles_backend.h"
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
    for (auto mode : {RS_MODE_CLAY, RS_MODE_LINE, RS_MODE_PAPER, RS_MODE_MUTED, RS_MODE_PHOTO}) {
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
