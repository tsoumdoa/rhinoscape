#include <doctest/doctest.h>

#include "backends/reference/reference_backend.h"
#include "test_util.h"

#include <cmath>
#include <cstring>
#include <limits>
#include <string>
#include <thread>
#include <vector>

using namespace rs_test;

TEST_CASE("library: version, last error, backends, devices") {
    CHECK(rs_api_version() == ((uint32_t(RS_API_VERSION_MAJOR) << 16) | RS_API_VERSION_MINOR));
    REQUIRE(rs_last_error() != nullptr);
    CHECK(rs_backend_available(RS_BACKEND_REFERENCE) == 1);
    CHECK(rs_backend_available(RS_BACKEND_AUTO) == 1);
    CHECK(rs_backend_available(rs_backend_kind(42)) == 0);

    uint32_t n = 0;
    REQUIRE(rs_device_count(RS_BACKEND_REFERENCE, &n) == RS_OK);
    CHECK(n == 1);
    CHECK(rs_device_count(RS_BACKEND_REFERENCE, nullptr) == RS_ERR_INVALID_ARG);
    CHECK(std::string(rs_last_error()).size() > 0);
    rs_device_info di{};
    di.struct_size = sizeof di;
    REQUIRE(rs_device_get(RS_BACKEND_REFERENCE, 0, &di) == RS_OK);
    CHECK(di.kind == RS_DEVICE_CPU);
    CHECK(di.struct_size == sizeof di);
    CHECK(rs_device_get(RS_BACKEND_REFERENCE, 1, &di) == RS_ERR_NOT_FOUND);
    di.struct_size = 4;
    CHECK(rs_device_get(RS_BACKEND_REFERENCE, 0, &di) == RS_ERR_INVALID_ARG);
#ifndef RS_WITH_CYCLES
    CHECK(rs_backend_available(RS_BACKEND_CYCLES) == 0);
    CHECK(rs_device_count(RS_BACKEND_CYCLES, &n) == RS_ERR_UNSUPPORTED);
#endif
}

TEST_CASE("session lifecycle and bad input never crash") {
    rs_session* s = reinterpret_cast<rs_session*>(uintptr_t(1));
    CHECK(rs_session_create(nullptr, &s) == RS_ERR_INVALID_ARG);
    CHECK(s == nullptr);
    rs_session_desc d{};
    d.struct_size = 3;
    CHECK(rs_session_create(&d, &s) == RS_ERR_INVALID_ARG);
    d.struct_size = sizeof d;
    CHECK(rs_session_create(&d, nullptr) == RS_ERR_INVALID_ARG);
    d.backend = rs_backend_kind(9);
    CHECK(rs_session_create(&d, &s) == RS_ERR_INVALID_ARG);
#ifndef RS_WITH_CYCLES
    d.backend = RS_BACKEND_CYCLES;
    CHECK(rs_session_create(&d, &s) == RS_ERR_UNSUPPORTED);
#endif
    d.backend = RS_BACKEND_AUTO;
    d.device = RS_DEVICE_HIP; // falls back to CPU on the reference backend
    REQUIRE(rs_session_create(&d, &s) == RS_OK);
    REQUIRE(s != nullptr);

    rs_session_info info{};
    info.struct_size = sizeof info;
    REQUIRE(rs_session_get_info(s, &info) == RS_OK);
#ifndef RS_WITH_CYCLES
    CHECK(info.backend == RS_BACKEND_REFERENCE);
    CHECK(info.device == RS_DEVICE_CPU);
#endif
    CHECK(std::strlen(info.device_name) > 0);

    // Null session everywhere.
    CHECK(rs_session_get_info(nullptr, &info) == RS_ERR_INVALID_ARG);
    CHECK(rs_scene_clear(nullptr) == RS_ERR_INVALID_ARG);
    CHECK(rs_scene_commit(nullptr, 1) == RS_ERR_INVALID_ARG);
    CHECK(rs_render_cancel(nullptr) == RS_ERR_INVALID_ARG);
    rs_render_status rst{};
    rst.struct_size = sizeof rst;
    CHECK(rs_render_get_status(nullptr, &rst) == RS_ERR_INVALID_ARG);
    CHECK(rs_render_get_status(s, nullptr) == RS_ERR_INVALID_ARG);
    REQUIRE(rs_render_get_status(s, &rst) == RS_OK);
    CHECK(rst.failed == 0);
    CHECK(rst.message[0] == '\0');
    CHECK(rs_frame_read_display(nullptr, nullptr, 0, nullptr) == RS_ERR_INVALID_ARG);
    rs_session_destroy(nullptr);

    // Null / short structs.
    CHECK(rs_mesh_set(s, 1, nullptr) == RS_ERR_INVALID_ARG);
    CHECK(rs_instance_set(s, 1, nullptr) == RS_ERR_INVALID_ARG);
    CHECK(rs_material_set(s, 1, nullptr) == RS_ERR_INVALID_ARG);
    CHECK(rs_layer_set(s, 1, nullptr) == RS_ERR_INVALID_ARG);
    CHECK(rs_camera_set(s, nullptr) == RS_ERR_INVALID_ARG);
    CHECK(rs_environment_set(s, nullptr) == RS_ERR_INVALID_ARG);
    CHECK(rs_render_start(s, nullptr) == RS_ERR_INVALID_ARG);
    CHECK(rs_look_set(s, nullptr) == RS_ERR_INVALID_ARG);
    rs_camera_desc cam = perspective({0, -5, 0}, {0, 0, 0});
    cam.struct_size = 8;
    CHECK(rs_camera_set(s, &cam) == RS_ERR_INVALID_ARG);

    // Bad meshes.
    MeshData box;
    box.add_box(0, 0, 0, 1, 1, 1);
    rs_mesh_desc md = box.desc();
    md.indices = nullptr;
    CHECK(rs_mesh_set(s, 1, &md) == RS_ERR_INVALID_ARG);
    md = box.desc();
    std::vector<uint32_t> bad_idx = box.indices;
    bad_idx[5] = 999;
    md.indices = bad_idx.data();
    CHECK(rs_mesh_set(s, 1, &md) == RS_ERR_INVALID_ARG);
    std::vector<float> nan_pos = box.positions;
    nan_pos[4] = std::nanf("");
    md = box.desc();
    md.positions = nan_pos.data();
    CHECK(rs_mesh_set(s, 1, &md) == RS_ERR_INVALID_ARG);
    md = box.desc();
    CHECK(rs_mesh_set(s, 1, &md) == RS_OK);
    CHECK(rs_mesh_remove(s, 77) == RS_ERR_NOT_FOUND);
    CHECK(rs_instance_remove(s, 77) == RS_ERR_NOT_FOUND);

    // Bad cameras.
    cam = perspective({0, 0, 0}, {0, 0, 0});
    CHECK(rs_camera_set(s, &cam) == RS_ERR_INVALID_ARG); // eye == target
    cam = perspective({0, 0, 5}, {0, 0, 0});
    CHECK(rs_camera_set(s, &cam) == RS_ERR_INVALID_ARG); // up parallel to view
    cam = perspective({0, -5, 0}, {0, 0, 0}, 0.0);
    CHECK(rs_camera_set(s, &cam) == RS_ERR_INVALID_ARG);
    cam = perspective({0, -5, 0}, {0, 0, 0});
    cam.projection = RS_PROJ_PARALLEL;
    cam.ortho_height = -1;
    CHECK(rs_camera_set(s, &cam) == RS_ERR_INVALID_ARG);

    // Environments: HDRI unsupported on the reference backend (AUTO picks
    // Cycles when it is compiled in); zero sun invalid.
    rs_environment_desc env = sun_sky();
    env.kind = RS_ENV_HDRI;
    CHECK(rs_environment_set(s, &env) == (info.backend == RS_BACKEND_REFERENCE ? RS_ERR_UNSUPPORTED : RS_OK));
    env = sun_sky(0, 0, 0);
    CHECK(rs_environment_set(s, &env) == RS_ERR_INVALID_ARG);
    env = sun_sky();
    env.light_count = 1;
    CHECK(rs_environment_set(s, &env) == RS_ERR_INVALID_ARG);
    rs_light_desc lamp{};
    env.lights = &lamp;
    lamp.kind = 5;
    CHECK(rs_environment_set(s, &env) == RS_ERR_INVALID_ARG);
    lamp.kind = 0;
    lamp.power = -1;
    CHECK(rs_environment_set(s, &env) == RS_ERR_INVALID_ARG);
    env.struct_size = offsetof(rs_environment_desc, lights);
    CHECK(rs_environment_set(s, &env) == RS_OK);
    auto legacy = layer(1, 1, 1);
    legacy.struct_size = offsetof(rs_layer_desc, flags);
    CHECK(rs_layer_set(s, 1, &legacy) == RS_OK);

    // Bad render settings and look.
    rs_render_settings rset = settings(0, 10, RS_MODE_CLAY, 1);
    CHECK(rs_render_start(s, &rset) == RS_ERR_INVALID_ARG);
    rset = settings(10, 10, rs_mode(17), 1);
    CHECK(rs_render_start(s, &rset) == RS_ERR_INVALID_ARG);
    for (float amount : {-0.1f, 1.01f, std::nanf(""), std::numeric_limits<float>::infinity()}) {
        CAPTURE(amount);
        rset = settings(10, 10, RS_MODE_AO, 1);
        rset.color_amount = amount;
        CHECK(rs_render_start(s, &rset) == RS_ERR_INVALID_ARG);
        CHECK(std::string(rs_last_error()).find("color_amount") != std::string::npos);
        rset = settings(10, 10, RS_MODE_RESIN, 1);
        rset.resin_opacity = amount;
        CHECK(rs_render_start(s, &rset) == RS_ERR_INVALID_ARG);
        CHECK(std::string(rs_last_error()).find("resin_opacity") != std::string::npos);
    }
    rset = settings(10, 10, rs_mode(RS_MODE_RESIN + 1), 1); // the first mode past the last
    CHECK(rs_render_start(s, &rset) == RS_ERR_INVALID_ARG);
    rs_look_desc look = rs::default_look();
    look.white_balance_k = 0;
    CHECK(rs_look_set(s, &look) == RS_ERR_INVALID_ARG);
    look = rs::default_look();
    look.contrast = std::nanf("");
    CHECK(rs_look_set(s, &look) == RS_ERR_INVALID_ARG);

    // No frame yet.
    uint8_t px[16];
    CHECK(rs_frame_read_display(s, px, 16, nullptr) == RS_ERR_NOT_FOUND);
    float pf[16];
    CHECK(rs_frame_read_linear(s, pf, 64, nullptr) == RS_ERR_NOT_FOUND);
    CHECK(rs_frame_read_pass(s, RS_PASS_DEPTH, pf, 64, nullptr) == RS_ERR_NOT_FOUND);

    rs_session_destroy(s);
}

TEST_CASE("commit semantics and change flags") {
    rs_session* s = make_session();
    REQUIRE(s);
    box_scene(s);
    CHECK(s->committed == nullptr); // staged only
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto r1 = s->committed;
    REQUIRE(r1);
    CHECK(r1->revision == 1);
    CHECK(r1->full_reset);
    CHECK(r1->geometry_changed);
    CHECK(r1->materials_changed);
    CHECK(r1->camera_changed);
    CHECK(r1->environment_changed);
    CHECK(r1->meshes.size() == 2);
    CHECK(r1->instances.size() == 2);

    // Camera only.
    auto cam = perspective({7, -8, 5}, {0, 0, 1});
    rs_camera_set(s, &cam);
    REQUIRE(rs_scene_commit(s, 2) == RS_OK);
    auto r2 = s->committed;
    CHECK(r2->revision == 2);
    CHECK_FALSE(r2->full_reset);
    CHECK_FALSE(r2->geometry_changed);
    CHECK_FALSE(r2->materials_changed);
    CHECK(r2->camera_changed);
    CHECK_FALSE(r2->environment_changed);
    // Unchanged meshes are shared between revisions, not copied.
    CHECK(r2->meshes.at(1).get() == r1->meshes.at(1).get());
    CHECK(r2->meshes.at(2).get() == r1->meshes.at(2).get());
    // The earlier snapshot is immutable and still valid.
    CHECK(r1->camera.eye[0] == doctest::Approx(6));

    // Setting identical values is not a change.
    rs_camera_set(s, &cam);
    auto g = instance(1, 0, 0, 0, 0, 1, 1);
    rs_instance_set(s, 1, &g);
    auto m = material(0.7f, 0.3f, 0.2f);
    rs_material_set(s, 1, &m);
    REQUIRE(rs_scene_commit(s, 3) == RS_OK);
    auto r3 = s->committed;
    CHECK_FALSE(r3->geometry_changed);
    CHECK_FALSE(r3->materials_changed);
    CHECK_FALSE(r3->camera_changed);
    CHECK_FALSE(r3->environment_changed);

    // Material change.
    m.base_color[0] = 0.1f;
    rs_material_set(s, 1, &m);
    rs_scene_commit(s, 4);
    CHECK(s->committed->materials_changed);
    CHECK_FALSE(s->committed->geometry_changed);

    // Layer colour -> materials; layer visibility -> geometry.
    auto l = layer(0.9f, 0.1f, 0.1f);
    rs_layer_set(s, 1, &l);
    rs_scene_commit(s, 5);
    CHECK(s->committed->materials_changed);
    CHECK_FALSE(s->committed->geometry_changed);
    l.visible = 0;
    rs_layer_set(s, 1, &l);
    rs_scene_commit(s, 6);
    CHECK(s->committed->geometry_changed);

    // Instance move -> geometry; mesh 2 still shared, staged edits invisible until commit.
    auto b = instance(2, 1, 0, 0, 1, 1, 2);
    rs_instance_set(s, 2, &b);
    CHECK(s->committed->instances.at(2).transform[3] == doctest::Approx(0));
    rs_scene_commit(s, 7);
    CHECK(s->committed->geometry_changed);
    CHECK(s->committed->instances.at(2).transform[3] == doctest::Approx(1));
    CHECK(s->committed->meshes.at(2).get() == r1->meshes.at(2).get());

    // Mesh replace -> new mesh object, others shared.
    MeshData box;
    box.add_box(-1, -1, 0, 1, 1, 3);
    auto bd = box.desc();
    rs_mesh_set(s, 2, &bd);
    rs_scene_commit(s, 8);
    CHECK(s->committed->geometry_changed);
    CHECK(s->committed->meshes.at(2).get() != r1->meshes.at(2).get());
    CHECK(s->committed->meshes.at(1).get() == r1->meshes.at(1).get());

    // Environment.
    auto env = sun_sky(0.1, 0.2, 0.9);
    rs_environment_set(s, &env);
    rs_scene_commit(s, 9);
    CHECK(s->committed->environment_changed);
    CHECK_FALSE(s->committed->camera_changed);

    // Clear -> full reset.
    rs_scene_clear(s);
    rs_scene_commit(s, 10);
    CHECK(s->committed->full_reset);
    CHECK(s->committed->meshes.empty());
    CHECK(s->committed->instances.empty());
    rs_session_destroy(s);
}

TEST_CASE("a replacement snapshot with the same revision cannot republish stale pixels") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto cfg = settings(64, 48, RS_MODE_LINE, 1);
    REQUIRE(rs_render_start(s, &cfg) == RS_OK);
    REQUIRE(w.wait_converged(1));
    REQUIRE(rs_render_cancel(s) == RS_OK);
    const auto count = w.frames;
    rs_frame_info info{};
    info.struct_size = sizeof info;
    REQUIRE(rs_scene_clear(s) == RS_OK);
    REQUIRE(rs_frame_read_display(s, nullptr, 0, &info) == RS_OK);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto look = rs::default_look();
    REQUIRE(rs_look_set(s, &look) == RS_OK);
    CHECK(w.frames == count);
    CHECK(rs_frame_read_display(s, nullptr, 0, &info) == RS_ERR_NOT_FOUND);
    CHECK(rs_frame_read_linear(s, nullptr, 0, &info) == RS_ERR_NOT_FOUND);
    rs_session_destroy(s);
}

TEST_CASE("frames report the committed revision; commits restart, look does not") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 41) == RS_OK);
    auto rset = settings(64, 48, RS_MODE_CLAY, 8);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(41));

    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    std::vector<uint8_t> a(64 * 48 * 4), b(64 * 48 * 4);
    REQUIRE(rs_frame_read_display(s, a.data(), 64 * 4, &fi) == RS_OK);
    CHECK(fi.scene_revision == 41);
    CHECK(fi.samples == 8);
    CHECK(fi.converged == 1);
    CHECK(fi.width == 64);
    CHECK(fi.height == 48);
    CHECK(fi.elapsed_ms >= 0);
    CHECK(fi.struct_size == sizeof fi);

    // Size query with null pixels.
    rs_frame_info q{};
    q.struct_size = sizeof q;
    CHECK(rs_frame_read_display(s, nullptr, 0, &q) == RS_OK);
    CHECK(q.width == 64);
    CHECK(rs_frame_read_display(s, a.data(), 10, &q) == RS_ERR_INVALID_ARG); // stride too small

    // Look: re-runs on the last frame, no new render.
    auto* ref = rs::ref::as_reference(s->backend.get());
    REQUIRE(ref);
    const uint32_t frames_before = w.frames;
    rs_look_desc look = rs::default_look();
    look.exposure_ev = 2;
    REQUIRE(rs_look_set(s, &look) == RS_OK);
    REQUIRE(rs_frame_read_display(s, b.data(), 64 * 4, &fi) == RS_OK);
    CHECK(fi.samples == 8);
    CHECK(w.frames == frames_before + 1); // look_set fires the callback once, same frame
    CHECK(w.last.samples == 8);
    CHECK(w.last.scene_revision == 41);
    CHECK_FALSE(ref->running());
    long sum_a = 0, sum_b = 0;
    for (size_t i = 0; i < a.size(); i += 4) sum_a += a[i], sum_b += b[i];
    CHECK(sum_b > sum_a);

    // Commit with a change restarts and frames carry the new revision.
    auto cam = perspective({6, -9, 5}, {0, 0, 1});
    rs_camera_set(s, &cam);
    REQUIRE(rs_scene_commit(s, 42) == RS_OK);
    REQUIRE(w.wait_converged(42));
    rs_frame_read_linear(s, nullptr, 0, &fi);
    CHECK(fi.scene_revision == 42);

    // A no-change commit keeps the image but reports the new revision on later frames.
    REQUIRE(rs_scene_commit(s, 43) == RS_OK);
    rs_frame_read_linear(s, nullptr, 0, &fi);
    CHECK(fi.scene_revision == 42); // the last frame was produced before 43

    // Passes.
    std::vector<float> pass(64 * 48 * 4);
    uint32_t ch = 0;
    REQUIRE(rs_frame_read_pass(s, RS_PASS_DEPTH, pass.data(), 64 * 4, &ch) == RS_OK);
    CHECK(ch == 1);
    CHECK(pass[24 * 64 + 32] > 0);
    REQUIRE(rs_frame_read_pass(s, RS_PASS_NORMAL, pass.data(), 64 * 16, &ch) == RS_OK);
    CHECK(ch == 4);
    REQUIRE(rs_frame_read_pass(s, RS_PASS_ALBEDO, pass.data(), 64 * 16, &ch) == RS_OK);
    REQUIRE(rs_frame_read_pass(s, RS_PASS_AO, pass.data(), 64 * 4, &ch) == RS_OK);
    REQUIRE(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, pass.data(), 64 * 4, &ch) == RS_OK);
    CHECK(rs_frame_read_pass(s, rs_pass(99), pass.data(), 64 * 4, &ch) == RS_ERR_INVALID_ARG);
    CHECK(rs_frame_read_pass(s, RS_PASS_NORMAL, pass.data(), 64 * 4, &ch) == RS_ERR_INVALID_ARG);
    rs_session_destroy(s);
}

TEST_CASE("render without a commit, cancel is prompt and blocking, destroy while rendering") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    auto rset = settings(32, 32, RS_MODE_CLAY, 2);
    REQUIRE(rs_render_start(s, &rset) == RS_OK); // empty scene, no commit
    REQUIRE(w.wait([](const rs_frame_info& f) { return f.converged != 0; }));

    REQUIRE(rs_test::build_test_scene(s, 40, 50) == RS_OK);
    REQUIRE(rs_scene_commit(s, 2) == RS_OK);
    rset = settings(640, 360, RS_MODE_PHOTO, 0); // until cancelled
    w.reset();
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait([](const rs_frame_info& f) { return f.samples >= 1 && f.scene_revision == 2; }));
    auto* ref = rs::ref::as_reference(s->backend.get());
    REQUIRE(ref->running());
    const auto t0 = std::chrono::steady_clock::now();
    REQUIRE(rs_render_cancel(s) == RS_OK);
    const double cancel_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    CHECK_FALSE(ref->running());
    MESSAGE("cancel took " << cancel_ms << " ms");
    CHECK(cancel_ms < 250.0);
    const uint32_t frames = w.frames;
    std::this_thread::sleep_for(std::chrono::milliseconds(50));
    CHECK(w.frames == frames); // no frames after cancel returned

    // Commit while not rendering must not start a render.
    auto cam = perspective({20, -60, 15}, {0, -20, 0});
    rs_camera_set(s, &cam);
    rs_scene_commit(s, 3);
    CHECK_FALSE(ref->running());

    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait([](const rs_frame_info& f) { return f.scene_revision == 3; }));
    rs_session_destroy(s); // must stop the render thread cleanly
}

TEST_CASE("commit rejects instances with unknown meshes and keeps the previous scene") {
    rs_session* s = make_session();
    REQUIRE(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto before = s->committed;
    auto bad = instance(999, 0, 0, 0, 77, 88, 3); // unknown mesh, material and layer
    REQUIRE(rs_instance_set(s, 3, &bad) == RS_OK); // staging is not validated
    CHECK(rs_scene_commit(s, 2) == RS_ERR_NOT_FOUND);
    CHECK(std::string(rs_last_error()).find("unknown mesh 999") != std::string::npos);
    CHECK(s->committed == before);
    CHECK(s->committed->revision == 1);
    // Fix it: unknown material/layer ids are fine (defaults); flags still report the change.
    MeshData m;
    m.add_box(0, 0, 0, 1, 1, 1);
    auto md = m.desc();
    rs_mesh_set(s, 999, &md);
    REQUIRE(rs_scene_commit(s, 2) == RS_OK);
    CHECK(s->committed->geometry_changed);
    CHECK(s->committed->instances.size() == 3);
    // Removing a mesh still in use fails the commit too.
    rs_mesh_remove(s, 999);
    CHECK(rs_scene_commit(s, 3) == RS_ERR_NOT_FOUND);
    CHECK(s->committed->revision == 2);
    rs_instance_remove(s, 3);
    CHECK(rs_scene_commit(s, 3) == RS_OK);
    rs_session_destroy(s);
}

TEST_CASE("capacity-checked reads refuse frames that do not fit") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto rset = settings(32, 24, RS_MODE_CLAY, 1);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(1));
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    std::vector<uint8_t> small(32 * 24 * 4, 0xAB);
    REQUIRE(rs_frame_read_display_into(s, small.data(), 32 * 4, 32, 24, &fi) == RS_OK);
    CHECK(fi.width == 32);

    // The app queried 32x24, then the render restarts taller (simulates the race).
    rset = settings(32, 48, RS_MODE_CLAY, 1);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait([](const rs_frame_info& f) { return f.height == 48 && f.converged; }));
    std::fill(small.begin(), small.end(), uint8_t(0xAB));
    CHECK(rs_frame_read_display_into(s, small.data(), 32 * 4, 32, 24, &fi) == RS_ERR_FRAME_SIZE);
    CHECK(fi.height == 48); // tells the caller the new size
    CHECK(std::string(rs_last_error()).find("does not fit") != std::string::npos);
    for (uint8_t v : small) REQUIRE(v == 0xAB); // nothing written
    std::vector<float> lin(32 * 24 * 4);
    CHECK(rs_frame_read_linear_into(s, lin.data(), 32 * 16, 32, 24, &fi) == RS_ERR_FRAME_SIZE);
    uint32_t ch = 0;
    CHECK(rs_frame_read_pass_into(s, RS_PASS_NORMAL, lin.data(), 32 * 16, 32, 24, &ch, &fi) == RS_ERR_FRAME_SIZE);
    CHECK(ch == 4);
    // Stride smaller than the stated capacity is a caller error.
    CHECK(rs_frame_read_linear_into(s, lin.data(), 32 * 4, 32, 24, &fi) == RS_ERR_INVALID_ARG);
    // A big enough buffer works; a smaller frame in a larger buffer is fine too.
    std::vector<uint8_t> big(64 * 64 * 4);
    CHECK(rs_frame_read_display_into(s, big.data(), 64 * 4, 64, 64, &fi) == RS_OK);
    CHECK(fi.height == 48);
    // Size query with null destination.
    CHECK(rs_frame_read_pass_into(s, RS_PASS_DEPTH, nullptr, 0, 0, 0, &ch, &fi) == RS_OK);
    CHECK(ch == 1);
    rs_session_destroy(s);
}

TEST_CASE("a struct_size that ends inside an appended field does not read half of it") {
    rs_session* s = make_session();
    REQUIRE(s);

    // Render settings: every byte of the 0.7 tail is 0xFF, which no field accepts.
    auto rset = settings(16, 16, RS_MODE_TOON, 1);
    std::memset(reinterpret_cast<unsigned char*>(&rset) + offsetof(rs_render_settings, surface), 0xFF,
                sizeof rset - offsetof(rs_render_settings, surface));
    rset.struct_size = sizeof rset;
    CHECK(rs_render_start(s, &rset) == RS_ERR_INVALID_ARG); // whole fields are read and refused
    rset.struct_size = uint32_t(offsetof(rs_render_settings, surface)); // the 0.6 struct
    CHECK(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(rs_render_cancel(s) == RS_OK);
    for (size_t cut : {offsetof(rs_render_settings, surface) + 1, offsetof(rs_render_settings, surface) + 3}) {
        CAPTURE(cut);
        rset.struct_size = uint32_t(cut); // ends inside `surface`: taken as the 0.6 struct
        CHECK(rs_render_start(s, &rset) == RS_OK);
        CHECK(s->settings.surface == RS_SURFACE_MATERIAL);
        CHECK(s->settings.toon_bands == 3);
        REQUIRE(rs_render_cancel(s) == RS_OK);
    }
    // A whole field followed by half of the next: the whole one counts, the half does not.
    rset.surface = RS_SURFACE_CLAY;
    rset.struct_size = uint32_t(offsetof(rs_render_settings, clay_color) + 5);
    CHECK(rs_render_start(s, &rset) == RS_OK);
    CHECK(s->settings.surface == RS_SURFACE_CLAY);
    CHECK(s->settings.clay_color[0] == 0.0f);
    CHECK(s->settings.color_amount == 1.0f);
    REQUIRE(rs_render_cancel(s) == RS_OK);

    // color_amount: zero is the default (full colour), a value is kept, and a
    // struct that ends inside it does not read it.
    rset = settings(16, 16, RS_MODE_AO, 1);
    rset.color_amount = 0;
    CHECK(rs_render_start(s, &rset) == RS_OK);
    CHECK(s->settings.color_amount == 1.0f);
    REQUIRE(rs_render_cancel(s) == RS_OK);
    rset.color_amount = 0.5f;
    CHECK(rs_render_start(s, &rset) == RS_OK);
    CHECK(s->settings.color_amount == 0.5f);
    REQUIRE(rs_render_cancel(s) == RS_OK);
    std::memset(&rset.color_amount, 0xFF, sizeof rset.color_amount); // a NaN, refused when read
    rset.struct_size = uint32_t(offsetof(rs_render_settings, color_amount) + 2);
    CHECK(rs_render_start(s, &rset) == RS_OK);
    CHECK(s->settings.color_amount == 1.0f);
    REQUIRE(rs_render_cancel(s) == RS_OK);
    rset.struct_size = sizeof rset;
    CHECK(rs_render_start(s, &rset) == RS_ERR_INVALID_ARG);

    // resin_opacity: zero is the default, a value is kept, and a struct that
    // ends inside it does not read it.
    rset = settings(16, 16, RS_MODE_RESIN, 1);
    rset.resin_opacity = 0;
    CHECK(rs_render_start(s, &rset) == RS_OK);
    CHECK(s->settings.mode == RS_MODE_RESIN);
    CHECK(s->settings.resin_opacity == rs::kDefaultResinOpacity);
    REQUIRE(rs_render_cancel(s) == RS_OK);
    rset.resin_opacity = 0.25f;
    CHECK(rs_render_start(s, &rset) == RS_OK);
    CHECK(s->settings.resin_opacity == 0.25f);
    REQUIRE(rs_render_cancel(s) == RS_OK);
    rset.resin_opacity = 1;
    CHECK(rs_render_start(s, &rset) == RS_OK);
    CHECK(s->settings.resin_opacity == 1.0f);
    REQUIRE(rs_render_cancel(s) == RS_OK);
    std::memset(&rset.resin_opacity, 0xFF, sizeof rset.resin_opacity); // a NaN, refused when read
    rset.struct_size = uint32_t(offsetof(rs_render_settings, resin_opacity) + 3);
    CHECK(rs_render_start(s, &rset) == RS_OK);
    CHECK(s->settings.resin_opacity == rs::kDefaultResinOpacity);
    REQUIRE(rs_render_cancel(s) == RS_OK);
    rset.struct_size = sizeof rset;
    CHECK(rs_render_start(s, &rset) == RS_ERR_INVALID_ARG);

    // Look: a backdrop kind cut in half is not a backdrop.
    rs_look_desc look = rs::default_look();
    look.outline = 0.5f;
    look.backdrop = RS_BACKDROP_GRADIENT;
    look.struct_size = uint32_t(offsetof(rs_look_desc, backdrop) + 1);
    CHECK(rs_look_set(s, &look) == RS_OK);
    CHECK(s->look.outline == 0.5f);
    CHECK(s->look.backdrop == RS_BACKDROP_NONE);
    look.struct_size = sizeof look;
    CHECK(rs_look_set(s, &look) == RS_OK);
    CHECK(s->look.backdrop == RS_BACKDROP_GRADIENT);
    rs_session_destroy(s);
}
