#include <doctest/doctest.h>

#include "backends/reference/reference_backend.h"
#include "ground_matte.h"
#include "key_light.h"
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
    const rs_mode modes[] = {RS_MODE_PHOTO, RS_MODE_CLAY, RS_MODE_LINE, RS_MODE_MUTED};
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

// ---- API 0.7 render modes (reference approximations) ------------------------

namespace {

constexpr uint32_t kW = 96, kH = 72;

struct RefFrame {
    std::vector<float> color, id;
    std::array<double, 3> at(std::pair<int, int> px, int r = 1) const {
        std::array<double, 3> s{};
        int n = 0;
        for (int y = px.second - r; y <= px.second + r; ++y)
            for (int x = px.first - r; x <= px.first + r; ++x, ++n)
                for (int k = 0; k < 3; ++k) s[k] += color[(size_t(y) * kW + size_t(x)) * 4 + k];
        for (double& v : s) v /= n;
        return s;
    }
};

double luma(const std::array<double, 3>& c) { return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]; }

// Pixel of a world point for the box scene's camera (eye (6,-8,5), target (0,0,1), 40 deg).
std::pair<int, int> box_px(std::array<double, 3> p) {
    const double e[3] = {6, -8, 5}, t[3] = {0, 0, 1};
    double f[3] = {t[0] - e[0], t[1] - e[1], t[2] - e[2]};
    double l = std::sqrt(f[0] * f[0] + f[1] * f[1] + f[2] * f[2]);
    for (double& v : f) v /= l;
    double r[3] = {f[1], -f[0], 0}; // f x up(0,0,1)
    l = std::sqrt(r[0] * r[0] + r[1] * r[1]);
    r[0] /= l, r[1] /= l;
    const double u[3] = {r[1] * f[2] - r[2] * f[1], r[2] * f[0] - r[0] * f[2], r[0] * f[1] - r[1] * f[0]};
    const double d[3] = {p[0] - e[0], p[1] - e[1], p[2] - e[2]};
    const double z = d[0] * f[0] + d[1] * f[1] + d[2] * f[2], tn = std::tan(40 * 3.14159265358979 / 360.0);
    const double x = (d[0] * r[0] + d[1] * r[1]) / (z * tn), y = (d[0] * u[0] + d[1] * u[1] + d[2] * u[2]) / (z * tn);
    return {int(kW * 0.5 + x * kH * 0.5), int(kH * 0.5 - y * kH * 0.5)};
}

RefFrame ref_render(rs_session* s, FrameWaiter& w, uint64_t rev, const rs_render_settings& rset) {
    w.reset();
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(rev));
    RefFrame f;
    f.color.resize(size_t(kW) * kH * 4);
    f.id.resize(size_t(kW) * kH);
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    REQUIRE(rs_frame_read_linear(s, f.color.data(), kW * 16, &fi) == RS_OK);
    REQUIRE(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, f.id.data(), kW * 4, nullptr) == RS_OK);
    return f;
}

} // namespace

TEST_CASE("reference modes: AO, toon and x-ray approximate the Cycles modes") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    auto env = sun_sky(0.6, 0.3, 0.6); // shadow falls to the camera's side of the box
    rs_environment_set(s, &env);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const float clay = 0.8f; // the warm default clay's red channel
    const auto corner = box_px({0.3, -1.05, 0.0}), open = box_px({-3.0, -2.5, 0.0}), face = box_px({0.3, -1.0, 1.2});

    SUBCASE("AO darkens an inside corner, follows distance and strength, white background") {
        auto rset = settings(kW, kH, RS_MODE_AO, 32);
        rset.surface = RS_SURFACE_CLAY;
        RefFrame f = ref_render(s, w, 1, rset);
        const double c1 = f.at(corner)[0], o1 = f.at(open)[0];
        CHECK(o1 == doctest::Approx(clay).epsilon(0.03));
        CHECK(c1 < o1 - 0.1);
        CHECK(f.at({2, 2}, 0)[0] == doctest::Approx(0.78)); // the light grey paper behind the model
        rset.ao_distance = 0.1f;
        CHECK(ref_render(s, w, 1, rset).at(corner)[0] > c1 + 0.05);
        rset.ao_distance = 1;
        rset.ao_strength = 3;
        CHECK(ref_render(s, w, 1, rset).at(corner)[0] < c1 - 0.05);
    }
    SUBCASE("toon: flat levels and a cast shadow the no-shadows flag removes") {
        auto rset = settings(kW, kH, RS_MODE_TOON, 8);
        rset.surface = RS_SURFACE_CLAY;
        rset.toon_bands = 3;
        const auto shade = box_px({-1.6, -0.9, 0.0}), lit = box_px({2.5, -2.5, 0.0});
        RefFrame f = ref_render(s, w, 1, rset);
        CHECK(f.at(lit, 0)[0] == doctest::Approx(clay).epsilon(0.01));
        CHECK(f.at(shade, 0)[0] == doctest::Approx(rs::toon::level(3, 0)[0] * clay).epsilon(0.01)); // key_light.h
        rset.flags |= RS_RENDER_NO_SHADOWS;
        CHECK(ref_render(s, w, 1, rset).at(shade, 0)[0] == doctest::Approx(clay).epsilon(0.01));
    }
    SUBCASE("surface override: clay ignores the material colour, material keeps it, layer uses the layer") {
        for (rs_mode mode : {RS_MODE_AO, RS_MODE_TOON, RS_MODE_PHOTO}) {
            CAPTURE(int(mode));
            auto rset = settings(kW, kH, mode, 16);
            rset.surface = RS_SURFACE_MATERIAL;
            const auto m = ref_render(s, w, 1, rset).at(face);
            rset.surface = RS_SURFACE_CLAY;
            const auto c = ref_render(s, w, 1, rset).at(face);
            rset.surface = RS_SURFACE_LAYER;
            const auto l = ref_render(s, w, 1, rset).at(face);
            CHECK(m[0] > 2 * m[2]);           // the box material is red
            CHECK(c[2] > 0.6 * c[0]);         // clay is near neutral
            CHECK(l[2] > 2 * l[0]);           // the layer is blue
        }
    }
    SUBCASE("x-ray shows geometry behind the box") {
        auto rset = settings(kW, kH, RS_MODE_XRAY, 4);
        auto box_change = [&](rs_mode mode) {
            rset.mode = mode;
            const RefFrame before = ref_render(s, w, 1, rset);
            MeshData hidden;
            hidden.add_box(-1.7f, 1.1f, 0, -0.7f, 2.1f, 1);
            auto hd = hidden.desc();
            rs_mesh_set(s, 3, &hd);
            auto hi = instance(3, 0, 0, 0, 1, 1, 3);
            rs_instance_set(s, 3, &hi);
            REQUIRE(rs_scene_commit(s, 2) == RS_OK);
            const RefFrame after = ref_render(s, w, 2, rset);
            REQUIRE(rs_instance_remove(s, 3) == RS_OK);
            REQUIRE(rs_scene_commit(s, 1) == RS_OK);
            // Mean colour change over the pixels where the front box is.
            double d = 0;
            int n = 0;
            for (size_t i = 0; i < before.id.size(); ++i)
                if (before.id[i] == 2.0f && after.id[i] == 2.0f) {
                    for (int k = 0; k < 3; ++k) d += std::fabs(after.color[i * 4 + k] - before.color[i * 4 + k]);
                    ++n;
                }
            REQUIRE(n > 100);
            return d / n;
        };
        const double xray = box_change(RS_MODE_XRAY), photo = box_change(RS_MODE_PHOTO);
        MESSAGE("x-ray change " << xray << " photo change " << photo);
        CHECK(xray > 0.003);
        CHECK(xray > 5 * photo);

        // Resin: less opacity shows more of what is behind; glass shows more
        // than an opaque material; at 1 an opaque material hides it.
        // The box alone over a transparent film: its alpha is what it holds back.
        REQUIRE(rs_instance_remove(s, 1) == RS_OK); // the ground
        REQUIRE(rs_scene_commit(s, 2) == RS_OK);
        rset = settings(kW, kH, RS_MODE_RESIN, 32);
        rset.flags = RS_RENDER_TRANSPARENT;
        auto held_back = [&](float opacity) {
            rset.resin_opacity = opacity;
            const RefFrame f = ref_render(s, w, 2, rset);
            double a = 0;
            int n = 0;
            for (size_t i = 0; i < f.id.size(); ++i)
                if (f.id[i] == 2.0f) a += f.color[i * 4 + 3], ++n;
            REQUIRE(n > 100);
            return a / n;
        };
        const double r02 = held_back(0.2f), r06 = held_back(0.6f), r1 = held_back(1.0f);
        {
            // A white backdrop behind the red box at 0.3 shows through it red:
            // it adds to the box's own colour, where an alpha-only composite
            // would add the same grey to every channel.
            held_back(0.3f);
            auto mean_display = [&](rs_backdrop backdrop) {
                rs_look_desc look = rs::default_look();
                look.backdrop = backdrop;
                for (int c = 0; c < 3; ++c) look.backdrop_color[c] = 1.f;
                REQUIRE(rs_look_set(s, &look) == RS_OK);
                std::vector<uint8_t> px(size_t(kW) * kH * 4);
                std::vector<float> id(size_t(kW) * kH);
                uint32_t ch = 0;
                rs_frame_info fi{};
                fi.struct_size = sizeof fi;
                REQUIRE(rs_frame_read_display(s, px.data(), kW * 4, &fi) == RS_OK);
                REQUIRE(rs_frame_read_pass(s, RS_PASS_OBJECT_ID, id.data(), kW * 4, &ch) == RS_OK);
                std::array<double, 4> m{};
                int n = 0;
                for (size_t i = 0; i < id.size(); ++i)
                    if (id[i] == 2.0f) {
                        for (size_t c = 0; c < 4; ++c) m[c] += px[i * 4 + c];
                        ++n;
                    }
                REQUIRE(n > 100);
                for (double& v : m) v /= n;
                return m;
            };
            const auto bare = mean_display(RS_BACKDROP_NONE), sheet = mean_display(RS_BACKDROP_SOLID);
            rs_look_desc plain = rs::default_look();
            REQUIRE(rs_look_set(s, &plain) == RS_OK);
            MESSAGE("red resin on white: " << sheet[0] << "," << sheet[1] << "," << sheet[2] << "; alone " << bare[0] << ","
                                           << bare[1] << "," << bare[2] << " alpha " << bare[3]);
            CHECK(sheet[3] > 254.9);
            CHECK(bare[3] < 235);
            CHECK(sheet[0] > sheet[2] + 30);
            CHECK(sheet[0] - sheet[2] > bare[0] - bare[2] + 15);
        }
        auto glass = material(0.7f, 0.3f, 0.2f, 0.05f, 0, 1.0f);
        rs_material_set(s, 1, &glass);
        REQUIRE(rs_scene_commit(s, 2) == RS_OK);
        const double g06 = held_back(0.6f), g1 = held_back(1.0f);
        auto red = material(0.7f, 0.3f, 0.2f);
        rs_material_set(s, 1, &red);
        auto g = instance(1, 0, 0, 0, 0, 1, 1);
        rs_instance_set(s, 1, &g);
        REQUIRE(rs_scene_commit(s, 1) == RS_OK);
        MESSAGE("resin holds back 0.2 " << r02 << " 0.6 " << r06 << " 1 " << r1 << "; glass 0.6 " << g06 << " 1 " << g1);
        CHECK(r02 < r06 - 0.05);
        CHECK(r06 < r1 - 0.05);
        CHECK(r1 > 0.95); // solid at 1, but for the coat reflecting the empty film
        CHECK(g06 < r06 - 0.1);
        CHECK(g1 < 0.8); // glass still lets the view through at 1
    }
    SUBCASE("glass stays see-through under every surface in AO and toon") {
        MeshData pane;
        pane.add_box(-0.6f, -2.02f, 0.6f, 0.9f, -2.0f, 1.8f);
        auto pd = pane.desc();
        rs_mesh_set(s, 4, &pd);
        auto gm = material(0.2f, 0.4f, 0.9f, 0.05f, 0, 0.9f);
        rs_material_set(s, 2, &gm);
        auto pi = instance(4, 0, 0, 0, 2, 1, 4);
        rs_instance_set(s, 4, &pi);
        REQUIRE(rs_scene_commit(s, 2) == RS_OK);
        const auto through = box_px({0.15, -2.01, 1.2});
        for (rs_mode mode : {RS_MODE_AO, RS_MODE_TOON})
            for (rs_surface surface : {RS_SURFACE_MATERIAL, RS_SURFACE_CLAY}) {
                CAPTURE(int(mode));
                CAPTURE(int(surface));
                auto rset = settings(kW, kH, mode, 8);
                rset.surface = surface;
                const RefFrame f = ref_render(s, w, 2, rset);
                REQUIRE(f.id[size_t(through.second) * kW + through.first] == 4.0f);
                const auto with_box = f.at(through);
                REQUIRE(rs_instance_remove(s, 2) == RS_OK);
                REQUIRE(rs_scene_commit(s, 3) == RS_OK);
                const auto without = ref_render(s, w, 3, rset).at(through);
                auto b = instance(2, 0, 0, 0, 1, 1, 2);
                rs_instance_set(s, 2, &b);
                REQUIRE(rs_scene_commit(s, 2) == RS_OK);
                // What is behind the pane shows through it.
                CHECK(std::fabs(with_box[0] - without[0]) + std::fabs(with_box[2] - without[2]) > 0.08);
                if (surface == RS_SURFACE_MATERIAL) CHECK(with_box[0] - with_box[2] > without[0] - without[2] + 0.05);
            }
    }
    SUBCASE("colour amount lays the material or layer colour over the clay colour") {
        const std::array<float, 3> clay_c{0.80f, 0.77f, 0.71f}, mat{0.7f, 0.3f, 0.2f}, lay{0.2f, 0.5f, 0.9f};
        // The box face (material 1, layer 1; the ground slab has the default material).
        const auto lit = face;
        for (rs_surface surface : {RS_SURFACE_MATERIAL, RS_SURFACE_LAYER}) {
            CAPTURE(int(surface));
            const auto& col = surface == RS_SURFACE_MATERIAL ? mat : lay;
            auto rset = settings(kW, kH, RS_MODE_TOON, 8);
            rset.surface = surface;
            const auto full = ref_render(s, w, 1, rset).at(lit, 0);
            rset.color_amount = 1;
            const auto one = ref_render(s, w, 1, rset).at(lit, 0);
            rset.color_amount = 0.5f;
            const auto half = ref_render(s, w, 1, rset).at(lit, 0);
            for (int k = 0; k < 3; ++k) {
                CAPTURE(k);
                CHECK(one[k] == full[k]); // 1 is the full colour, as before
                // The band's level multiplies the faded colour.
                CHECK(half[k] == doctest::Approx(full[k] * rs::fade_over_clay(clay_c[k], col[k], 0.5f) / col[k]).epsilon(0.01));
            }
            // AO: the faded render lies between the clay render and the full colour.
            rset = settings(kW, kH, RS_MODE_AO, 32);
            rset.surface = surface;
            const auto ao_full = ref_render(s, w, 1, rset).at(face);
            rset.color_amount = 0.5f;
            const auto ao_half = ref_render(s, w, 1, rset).at(face);
            rset.surface = RS_SURFACE_CLAY;
            const auto ao_clay = ref_render(s, w, 1, rset).at(face);
            for (int k = 0; k < 3; ++k) {
                if (std::fabs(clay_c[k] - col[k]) < 0.2f) continue; // too close to tell apart in the noise
                CAPTURE(k);
                CHECK(ao_half[k] > std::min(ao_full[k], ao_clay[k]) + 0.05);
                CHECK(ao_half[k] < std::max(ao_full[k], ao_clay[k]) - 0.05);
            }
        }
        // Photo ignores it.
        auto rset = settings(kW, kH, RS_MODE_PHOTO, 4);
        const auto photo = ref_render(s, w, 1, rset).at(face);
        rset.color_amount = 0.3f;
        const auto photo_faded = ref_render(s, w, 1, rset).at(face);
        for (int k = 0; k < 3; ++k) CHECK(photo_faded[k] == doctest::Approx(photo[k]).epsilon(0.001));
    }
    rs_session_destroy(s);
}

TEST_CASE("reference: the generated ground over a transparent film leaves only its shadow, in alpha") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_instance_remove(s, 1) == RS_OK); // nothing under the box: the ground is generated
    auto env = sun_sky(0.6, 0.3, 0.6);          // shadow falls to the camera's side of the box
    rs_environment_set(s, &env);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const auto shade = box_px({-1.6, -0.9, 0.0}), corner = box_px({0.3, -1.4, 0.0}), lit = box_px({2.5, -2.5, 0.0});
    auto alpha = [](const RefFrame& f, std::pair<int, int> px) {
        double a = 0;
        for (int y = px.second - 1; y <= px.second + 1; ++y)
            for (int x = px.first - 1; x <= px.first + 1; ++x) a += f.color[(size_t(y) * kW + size_t(x)) * 4 + 3];
        return a / 9;
    };
    for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_AO, RS_MODE_TOON}) {
        CAPTURE(int(mode));
        auto rset = settings(kW, kH, mode, 32);
        rset.surface = RS_SURFACE_CLAY;
        rset.flags = RS_RENDER_GROUND;
        const RefFrame opaque = ref_render(s, w, 1, rset);
        rset.flags = RS_RENDER_GROUND | RS_RENDER_TRANSPARENT;
        const RefFrame t = ref_render(s, w, 1, rset);
        rset.flags = RS_RENDER_TRANSPARENT;
        const RefFrame none = ref_render(s, w, 1, rset);

        CHECK(alpha(opaque, lit) == doctest::Approx(1.0));
        CHECK(alpha(t, lit) < 0.03);
        CHECK(luma(t.at(lit)) < 1e-6);
        const auto dark = mode == RS_MODE_AO ? corner : shade;
        MESSAGE("shadow alpha " << alpha(t, dark));
        CHECK(alpha(t, dark) > 0.1);
        CHECK(alpha(t, dark) < 0.95);
        CHECK(luma(t.at(dark)) < 1e-6);
        // Without the ground the same pixels are empty.
        CHECK(alpha(none, dark) == doctest::Approx(0.0));
        // The ground has no object id; the box keeps its own.
        for (size_t i = 0; i < t.id.size(); ++i) CHECK((t.id[i] == -1.0f || t.id[i] == 2.0f));
        CHECK(t.id == opaque.id);
    }
    rs_session_destroy(s);
}

TEST_CASE("ground matte: the shadow fades before the plane ends and smoothing leaves the model alone") {
    const float half = rs::ground::half_size(2, 3, 1);
    CHECK(half == 24.0f);
    CHECK(rs::ground::shadow_fade(0, half) == 1.0f);
    CHECK(rs::ground::shadow_fade(0.3f * half, half) == 1.0f);
    CHECK(rs::ground::shadow_fade(0.6f * half, half) > 0.0f);
    CHECK(rs::ground::shadow_fade(0.6f * half, half) < 1.0f);
    CHECK(rs::ground::shadow_fade(0.86f * half, half) == 0.0f);
    CHECK(rs::ground::smoothing_radius(1) == 8);
    CHECK(rs::ground::smoothing_radius(256) == 0);

    rs::FrameBuffers fb;
    fb.width = 32, fb.height = 8;
    fb.color.assign(32 * 8 * 4, 0.0f);
    fb.object_id.assign(32 * 8, -1.0f);
    for (uint32_t i = 0; i < 32 * 8; ++i) fb.color[i * 4 + 3] = (i % 2) ? 0.4f : 0.0f; // noisy shadow
    for (uint32_t y = 0; y < 8; ++y) { // a model in the right half
        for (uint32_t x = 16; x < 32; ++x) {
            float* c = &fb.color[(y * 32 + x) * 4];
            c[0] = 0.5f, c[1] = 0.25f, c[2] = 0.125f, c[3] = 1.0f;
            fb.object_id[y * 32 + x] = 7;
        }
    }
    const auto before = fb.color;
    rs::ground::smooth_shadow_alpha(fb, 2);
    for (uint32_t y = 0; y < 8; ++y)
        for (uint32_t x = 0; x < 32; ++x) {
            const size_t i = (y * 32 + x) * 4;
            if (x >= 16) {
                for (int k = 0; k < 4; ++k) CHECK(fb.color[i + k] == before[i + k]);
            } else {
                CHECK(fb.color[i + 3] == doctest::Approx(0.2f).epsilon(0.15)); // the mean of 0 and 0.4
                CHECK(fb.color[i] == 0.0f);
            }
        }
}

TEST_CASE("reference: glass and x-ray shells let a backdrop through on a transparent film") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_instance_remove(s, 1) == RS_OK);
    REQUIRE(rs_instance_remove(s, 2) == RS_OK); // only the pane: nothing but background behind it
    MeshData pane;
    pane.add_box(-0.6f, -2.02f, 0.6f, 0.9f, -2.0f, 1.8f);
    auto pd = pane.desc();
    rs_mesh_set(s, 4, &pd);
    auto gm = material(0.2f, 0.4f, 0.9f, 0.05f, 0, 0.9f);
    rs_material_set(s, 2, &gm);
    auto pi = instance(4, 0, 0, 0, 2, 1, 4);
    rs_instance_set(s, 4, &pi);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const auto through = box_px({0.15, -2.01, 1.2});
    const size_t at = (size_t(through.second) * kW + size_t(through.first)) * 4 + 3;
    for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_AO, RS_MODE_TOON, RS_MODE_XRAY}) {
        CAPTURE(int(mode));
        auto rset = settings(kW, kH, mode, 32);
        rset.flags = RS_RENDER_TRANSPARENT;
        const RefFrame f = ref_render(s, w, 1, rset);
        REQUIRE(f.id[size_t(through.second) * kW + through.first] == 4.0f);
        MESSAGE("alpha through the pane " << f.color[at]);
        // Mostly clear, so a backdrop shows through. It used to be opaque, with the
        // mode's own background painted inside the pane's outline.
        CHECK(f.color[at] > 0.01f);
        CHECK(f.color[at] < 0.7f);
        rset.flags = 0;
        CHECK(ref_render(s, w, 1, rset).color[at] == doctest::Approx(1.0));
    }
    rs_session_destroy(s);
}
