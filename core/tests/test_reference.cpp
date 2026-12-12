#include <doctest/doctest.h>

#include "backends/reference/reference_backend.h"
#include "test_util.h"

#include <vector>

using namespace rs_test;

TEST_CASE("BVH: binned SAH tree is valid and finds every triangle") {
    MeshData m;
    for (int i = 0; i < 200; ++i) m.add_box(float(i % 20), float(i / 20), 0, float(i % 20) + 0.5f, float(i / 20) + 0.5f, 0.5f);
    auto mesh = std::make_shared<rs::Mesh>();
    mesh->positions = m.positions;
    mesh->indices = m.indices;
    auto bvh = rs::ref::MeshBvh::build(mesh);
    CHECK(bvh->tris.size() == m.indices.size() / 3);
    // Every leaf primitive appears exactly once and children are inside parents.
    std::vector<int> seen(bvh->tris.size(), 0);
    for (const auto& n : bvh->bvh.nodes) {
        if (n.count) {
            for (uint32_t i = 0; i < n.count; ++i) seen[bvh->bvh.prims[n.first + i]]++;
        } else {
            for (uint32_t c = n.first; c < n.first + 2; ++c) {
                const auto& ch = bvh->bvh.nodes[c].box;
                CHECK(ch.lo.x >= n.box.lo.x);
                CHECK(ch.hi.z <= n.box.hi.z);
            }
        }
    }
    for (int s : seen) CHECK(s == 1);
    // Rays straight down onto each box top hit at z = 0.5.
    for (int i = 0; i < 200; ++i) {
        rs::ref::Hit h;
        const rs::ref::Vec3 o{float(i % 20) + 0.25f, float(i / 20) + 0.25f, 5.0f};
        REQUIRE(bvh->intersect(o, {0, 0, -1}, 0, h, 0));
        CHECK(h.t == doctest::Approx(4.5f));
        CHECK(bvh->occluded(o, {0, 0, -1}, 0, 100));
        CHECK_FALSE(bvh->occluded(o, {0, 0, 1}, 0, 100));
    }
}

TEST_CASE("a box scene renders non-black in every mode") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const rs_mode modes[] = {RS_MODE_PHOTO, RS_MODE_CLAY, RS_MODE_LINE, RS_MODE_PAPER, RS_MODE_MUTED};
    std::vector<float> lin(48 * 32 * 4);
    std::vector<uint8_t> disp(48 * 32 * 4);
    std::vector<float> id(48 * 32);
    for (rs_mode mode : modes) {
        CAPTURE(int(mode));
        w.reset();
        auto rset = settings(48, 32, mode, 4);
        REQUIRE(rs_render_start(s, &rset) == RS_OK);
        REQUIRE(w.wait_converged(1));
        rs_frame_info fi{};
        fi.struct_size = sizeof fi;
        REQUIRE(rs_frame_read_linear(s, lin.data(), 48 * 16, &fi) == RS_OK);
        REQUIRE(rs_frame_read_display(s, disp.data(), 48 * 4, &fi) == RS_OK);
        double sum = 0, box_sum = 0;
        int finite = 0;
        for (size_t i = 0; i < lin.size(); i += 4) {
            sum += lin[i] + lin[i + 1] + lin[i + 2];
            finite += std::isfinite(lin[i]) && std::isfinite(lin[i + 1]) && std::isfinite(lin[i + 2]);
        }
        CHECK(finite == 48 * 32);
        CHECK(sum > 1.0);
        long dsum = 0;
        for (size_t i = 0; i < disp.size(); i += 4) dsum += disp[i] + disp[i + 1] + disp[i + 2];
        CHECK(dsum > 48 * 32 * 3 * 10);
        // The box (object 2) is in frame and lit.
        REQUIRE(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, id.data(), 48 * 4, nullptr) == RS_OK);
        int box_px = 0;
        for (size_t i = 0; i < id.size(); ++i)
            if (id[i] == 2.0f) {
                ++box_px;
                box_sum += lin[i * 4] + lin[i * 4 + 1] + lin[i * 4 + 2];
            }
        CHECK(box_px > 50);
        CHECK(box_sum > 0.0);
    }
    rs_session_destroy(s);
}

namespace {
// Counts pixels per row/column whose object id is `id`.
struct Coverage {
    int x0 = 1 << 30, x1 = -1, y0 = 1 << 30, y1 = -1, count = 0;
};
Coverage coverage(const std::vector<float>& ids, int w, int h, float id) {
    Coverage c;
    for (int y = 0; y < h; ++y)
        for (int x = 0; x < w; ++x)
            if (ids[size_t(y) * w + x] == id) {
                c.x0 = std::min(c.x0, x), c.x1 = std::max(c.x1, x);
                c.y0 = std::min(c.y0, y), c.y1 = std::max(c.y1, y);
                ++c.count;
            }
    return c;
}
} // namespace

TEST_CASE("parallel camera framing and lens shift") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    // A 2 x 2 m square seen from straight above (looking down -Z, up = +Y).
    MeshData quad;
    quad.add_box(-1, -1, -0.1f, 1, 1, 0);
    auto qd = quad.desc();
    rs_mesh_set(s, 1, &qd);
    auto qi = instance(1, 0, 0, 0, 0, 0, 7);
    rs_instance_set(s, 1, &qi);
    rs_camera_desc cam = perspective({0, 0, 10}, {0, 0, 0});
    cam.up[0] = 0, cam.up[1] = 1, cam.up[2] = 0;
    cam.projection = RS_PROJ_PARALLEL;
    cam.ortho_height = 4; // frame is 4 m tall
    REQUIRE(rs_camera_set(s, &cam) == RS_OK);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const int W = 96, H = 64; // frame is 6 m wide
    std::vector<float> ids(size_t(W) * H);
    auto render_ids = [&](uint64_t rev) {
        w.reset();
        auto rset = settings(W, H, RS_MODE_CLAY, 1);
        REQUIRE(rs_render_start(s, &rset) == RS_OK);
        REQUIRE(w.wait_converged(rev));
        rs_frame_info pi{};
        pi.struct_size = sizeof pi;
        REQUIRE(rs_frame_read_pass_into(s, RS_PASS_OBJECT_ID, ids.data(), W * 4, W, H, nullptr, &pi) == RS_OK);
        REQUIRE(pi.width == uint32_t(W));
        REQUIRE(pi.scene_revision == rev);
    };
    render_ids(1);
    Coverage c = coverage(ids, W, H, 7.0f);
    // 2 m of a 4 m frame height = 32 px tall; 2 m of 6 m width = 32 px wide, centred.
    CHECK(c.y1 - c.y0 + 1 == 32);
    CHECK(c.x1 - c.x0 + 1 == 32);
    CHECK(c.y0 == 16);
    CHECK(c.x0 == 32);
    CHECK(c.count == 32 * 32);

    // Depth is the distance along the view direction: 10 m.
    std::vector<float> depth(size_t(W) * H);
    REQUIRE(rs_frame_read_pass(s, RS_PASS_DEPTH, depth.data(), W * 4, nullptr) == RS_OK);
    CHECK(depth[size_t(H / 2) * W + W / 2] == doctest::Approx(10.0f).epsilon(1e-4));

    // Lens shift of +0.25 frame heights moves the frame up, so the square moves down 16 px.
    cam.lens_shift[1] = 0.25;
    rs_camera_set(s, &cam);
    rs_scene_commit(s, 2);
    render_ids(2);
    c = coverage(ids, W, H, 7.0f);
    CHECK(c.y0 == 32);
    CHECK(c.x0 == 32);

    // Perspective with a 2x zoom-out: fov so the frame is 4 m tall at 10 m distance.
    cam = perspective({0, 0, 10}, {0, 0, 0}, 2.0 * std::atan(2.0 / 10.0) * 180.0 / 3.14159265358979);
    cam.up[0] = 0, cam.up[1] = 1, cam.up[2] = 0;
    rs_camera_set(s, &cam);
    rs_scene_commit(s, 3);
    render_ids(3);
    c = coverage(ids, W, H, 7.0f);
    CHECK(c.y1 - c.y0 + 1 == 32);
    CHECK(c.y0 == 16);
    rs_session_destroy(s);
}

TEST_CASE("1000 instances of one mesh share one mesh BVH") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    MeshData chair = chair_mesh();
    auto cd = chair.desc();
    rs_mesh_set(s, 5, &cd);
    for (uint32_t i = 0; i < 1000; ++i) {
        auto inst = instance(5, (i % 40) * 1.0, (i / 40) * 1.0, 0, 0, 0, i, i * 0.1);
        REQUIRE(rs_instance_set(s, 1000 + i, &inst) == RS_OK);
    }
    auto cam = perspective({20, -30, 20}, {20, 12, 0});
    rs_camera_set(s, &cam);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto rset = settings(64, 48, RS_MODE_CLAY, 1);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(1));
    auto* ref = rs::ref::as_reference(s->backend.get());
    REQUIRE(ref);
    auto st = ref->stats();
    CHECK(st.mesh_bvh_count == 1);
    CHECK(st.mesh_bvh_builds == 1);
    CHECK(st.instance_count == 1000);
    CHECK(st.triangle_count == chair.indices.size() / 3);

    // Moving instances and the camera reuses the cached mesh BVH.
    auto moved = instance(5, -3, -3, 0, 0, 0, 1);
    rs_instance_set(s, 1000, &moved);
    cam = perspective({21, -30, 20}, {20, 12, 0});
    rs_camera_set(s, &cam);
    REQUIRE(rs_scene_commit(s, 2) == RS_OK);
    REQUIRE(w.wait_converged(2));
    st = ref->stats();
    CHECK(st.mesh_bvh_builds == 1);
    CHECK(st.mesh_bvh_count == 1);

    // Hiding a layer removes its instances from the top-level BVH.
    auto hidden = rs_test::layer(1, 1, 1, 0);
    rs_layer_set(s, 0, &hidden);
    REQUIRE(rs_scene_commit(s, 3) == RS_OK);
    REQUIRE(w.wait_converged(3));
    st = ref->stats();
    CHECK(st.instance_count == 0);
    rs_session_destroy(s);
}

TEST_CASE("rapid commits restart cleanly; single-threaded backend works") {
    for (uint32_t threads : {1u, 0u}) {
        CAPTURE(threads);
        rs_session* s = make_session(threads);
        REQUIRE(s);
        FrameWaiter w;
        w.attach(s);
        REQUIRE(rs_test::build_test_scene(s, 10, 10) == RS_OK);
        REQUIRE(rs_scene_commit(s, 1) == RS_OK);
        auto rset = settings(160, 90, RS_MODE_PHOTO, 3);
        REQUIRE(rs_render_start(s, &rset) == RS_OK);
        for (uint64_t rev = 2; rev < 40; ++rev) {
            auto cam = perspective({30.0 + double(rev) * 0.1, -72, 17}, {-2, -22, 0});
            REQUIRE(rs_camera_set(s, &cam) == RS_OK);
            if (rev % 7 == 0) {
                auto inst = instance(3, double(rev) * 0.01, -5, 0, 5, 3, 9999);
                REQUIRE(rs_instance_set(s, 50000 + rev, &inst) == RS_OK);
            }
            REQUIRE(rs_scene_commit(s, rev) == RS_OK);
        }
        REQUIRE(w.wait_converged(39));
        rs_frame_info fi{};
        fi.struct_size = sizeof fi;
        REQUIRE(rs_frame_read_display(s, nullptr, 0, &fi) == RS_OK);
        CHECK(fi.scene_revision == 39);
        CHECK(fi.samples == 3);
        rs_session_destroy(s);
    }
}

TEST_CASE("BVH build is robust to tiny centroid extents (bin scale overflow)") {
    auto mesh = std::make_shared<rs::Mesh>();
    for (uint32_t i = 0; i < 200; ++i) {
        const float x = float(i) * 1e-40f; // denormals: extent 2e-38 makes 16/extent overflow float
        const float v[9] = {x, 0, 0, x, 1, 0, x, 0, 1};
        mesh->positions.insert(mesh->positions.end(), v, v + 9);
        mesh->indices.insert(mesh->indices.end(), {3 * i, 3 * i + 1, 3 * i + 2});
    }
    auto bvh = rs::ref::MeshBvh::build(mesh);
    REQUIRE(bvh->tris.size() == 200);
    std::vector<int> seen(bvh->tris.size(), 0);
    for (const auto& n : bvh->bvh.nodes)
        for (uint32_t i = 0; i < n.count; ++i) seen[bvh->bvh.prims[n.first + i]]++;
    for (int c : seen) CHECK(c == 1);
    rs::ref::Hit h;
    CHECK(bvh->intersect({-1, 0.2f, 0.2f}, {1, 0, 0}, 0, h, 0));
    CHECK(h.t == doctest::Approx(1.0f));
}

TEST_CASE("coincident surfaces resolve by instance id, independent of load order") {
    auto center_id = [](bool incremental) {
        rs_session* s = make_session();
        FrameWaiter w;
        w.attach(s);
        MeshData quad;
        quad.add_box(-1, -1, -0.1f, 1, 1, 0);
        auto qd = quad.desc();
        rs_mesh_set(s, 1, &qd);
        rs_mesh_set(s, 2, &qd);
        rs_camera_desc cam = perspective({0, 0, 10}, {0, 0, 0});
        cam.up[0] = 0, cam.up[1] = 1, cam.up[2] = 0;
        rs_camera_set(s, &cam);
        auto a = instance(1, 0, 0, 0, 0, 0, 111); // instance id 10
        auto b = instance(2, 0, 0, 0, 0, 0, 222); // instance id 20, identical surface
        uint64_t rev = 1;
        if (incremental) {
            rs_instance_set(s, 20, &b);
            rs_scene_commit(s, rev++);
            auto rset = settings(16, 16, RS_MODE_CLAY, 1);
            rs_render_start(s, &rset);
            w.wait_converged(1);
            rs_instance_set(s, 10, &a);
        } else {
            rs_instance_set(s, 10, &a);
            rs_instance_set(s, 20, &b);
        }
        rs_scene_commit(s, rev);
        auto rset = settings(16, 16, RS_MODE_CLAY, 1);
        rs_render_start(s, &rset);
        REQUIRE(w.wait_converged(rev));
        std::vector<float> ids(16 * 16);
        REQUIRE(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, ids.data(), 16 * 4, nullptr) == RS_OK);
        rs_session_destroy(s);
        return ids;
    };
    const auto fresh = center_id(false), incr = center_id(true);
    CHECK(fresh[8 * 16 + 8] == 111.0f); // lower instance id wins the tie
    CHECK(fresh == incr);
}
