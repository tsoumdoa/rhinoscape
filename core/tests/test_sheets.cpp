// Sketch and Blueprint sheets (the backdrop as the paper the drawing is on, and
// the medium that suits it) and the AO overlay of Photo, Muted and Toon.
#include <doctest/doctest.h>

#include "look/diagram.h"
#include "look/stylize.h"
#include "test_util.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <vector>

using namespace rs_test;
using rs::stylize::Sheet;

namespace {

// A 2x2 quad facing an orthographic camera; it covers pixels [s/4, 3s/4).
struct Quad {
    rs::SceneSnapshot scene;
    rs::FrameBuffers f;
    uint32_t s;
    explicit Quad(uint32_t size = 400, bool transparent = true) : s(size) {
        scene.camera.eye = {0, 0, 5};
        scene.camera.target = {0, 0, 0};
        scene.camera.up = {0, 1, 0};
        scene.camera.projection = RS_PROJ_PARALLEL;
        scene.camera.ortho_height = 4;
        auto mesh = std::make_shared<rs::Mesh>();
        mesh->positions = {-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0};
        mesh->indices = {0, 1, 2, 0, 2, 3};
        scene.meshes[1] = mesh;
        scene.instances[1].mesh_id = 1;
        scene.instances[1].material_id = 1;
        scene.instances[1].object_index = 7;
        scene.instances[1].transform = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
        scene.materials[1] = rs::Material{};
        f.width = f.height = size;
        f.samples = 16;
        const size_t n = size_t(size) * size;
        f.color.assign(n * 4, 0.f);
        f.albedo.assign(n * 4, 0.f);
        f.normal.assign(n * 4, 0.f);
        f.depth.assign(n, INFINITY);
        f.ao.assign(n, 1.f);
        f.object_id.assign(n, -1.f);
        for (uint32_t y = 0; y < size; ++y)
            for (uint32_t x = 0; x < size; ++x) {
                const size_t i = size_t(y) * size + x;
                const bool in = inside(x, y);
                f.color[i * 4 + 3] = in || !transparent ? 1.f : 0.f;
                f.albedo[i * 4 + 3] = 1.f;
                f.normal[i * 4 + 3] = 1.f;
                if (!in) continue;
                f.depth[i] = 5.f;
                f.object_id[i] = 7.f;
                f.normal[i * 4 + 2] = 1.f;
                for (int c = 0; c < 3; ++c) f.albedo[i * 4 + c] = 0.8f, f.color[i * 4 + c] = 0.5f;
            }
    }
    bool inside(uint32_t x, uint32_t y) const { return x >= s / 4 && x < 3 * s / 4 && y >= s / 4 && y < 3 * s / 4; }
    size_t at(uint32_t x, uint32_t y) const { return (size_t(y) * s + x) * 4; }
};

float to_linear(float srgb255) {
    const float v = srgb255 / 255.f;
    return v <= 0.04045f ? v / 12.92f : std::pow((v + 0.055f) / 1.055f, 2.4f);
}

rs_look_desc backdrop_look(const float top[3], const float* bottom = nullptr) {
    rs_look_desc look{};
    look.struct_size = sizeof look;
    look.backdrop = bottom ? RS_BACKDROP_GRADIENT : RS_BACKDROP_SOLID;
    for (int c = 0; c < 3; ++c) {
        look.backdrop_color[c] = to_linear(top[c]);
        look.backdrop_color2[c] = to_linear(bottom ? bottom[c] : top[c]);
    }
    return look;
}

Sheet colour_sheet(float r, float g, float b) {
    const float c[3] = {r, g, b};
    return rs::stylize::sheet_of(backdrop_look(c), true);
}

std::vector<uint8_t> draw(const Quad& q, bool sketch, const Sheet& sheet, float opacity = 1) {
    std::vector<uint8_t> out;
    const auto strokes = rs::diagram::extract_strokes(q.scene, q.s, q.s, 0.05 * q.s + 8);
    if (sketch) rs::stylize::sketch(strokes, q.scene, q.f, RS_TOON_LIGHT_SUN, opacity, 1.f, out, sheet);
    else rs::stylize::blueprint(strokes, q.scene, q.f, RS_TOON_LIGHT_SUN, opacity, 1.f, out, sheet);
    return out;
}

float luma(const std::vector<uint8_t>& px, size_t i) { return 0.2126f * px[i] + 0.7152f * px[i + 1] + 0.0722f * px[i + 2]; }

struct Range {
    float lo = 1e9f, hi = -1e9f, sum = 0;
    int n = 0;
    float mean() const { return n ? sum / n : 0; }
};
Range luma_range(const std::vector<uint8_t>& px, const Quad& q, uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1) {
    Range r;
    for (uint32_t y = y0; y < y1; ++y)
        for (uint32_t x = x0; x < x1; ++x) {
            const float l = luma(px, q.at(x, y));
            r.lo = std::min(r.lo, l), r.hi = std::max(r.hi, l), r.sum += l, ++r.n;
        }
    return r;
}

} // namespace

TEST_CASE("sheets: the backdrop colour is the whole Sketch and Blueprint sheet, with its texture") {
    Quad q(400, true); // the app renders transparent when a colour is chosen
    const float kraft[3] = {184, 144, 104};
    const Sheet sheet = colour_sheet(184, 144, 104);
    CHECK(sheet.kind == Sheet::Colour);
    CHECK(sheet.luma == doctest::Approx((0.2126 * 184 + 0.7152 * 144 + 0.0722 * 104) / 255).epsilon(0.02));
    for (bool sketch : {true, false}) {
        CAPTURE(sketch);
        const auto px = draw(q, sketch, sheet);
        // Opaque everywhere, background and model alike: no cut-out of the default paper.
        for (size_t i = 3; i < px.size(); i += 4) REQUIRE(px[i] == 255);
        // Away from the model (and between grid lines) the sheet is its colour, with a little texture.
        const Range corner = luma_range(px, q, 4, 4, 40, 40);
        const float want = 0.2126f * kraft[0] + 0.7152f * kraft[1] + 0.0722f * kraft[2];
        CHECK(std::abs(corner.mean() - want) < 12.f);
        if (sketch) CHECK(corner.hi - corner.lo > 1.f); // paper tooth
        // The model sits on the same sheet: the open middle of the quad is close to it too.
        const Range middle = luma_range(px, q, 180, 180, 220, 220);
        CHECK(std::abs(middle.mean() - want) < 45.f);
        // The default paper would be near-white.
        CHECK(middle.mean() < 200.f);
    }
}

TEST_CASE("sheets: a gradient sheet runs from the top colour to the bottom one") {
    Quad q(400, true);
    const float top[3] = {240, 236, 226}, bottom[3] = {150, 140, 128};
    const Sheet sheet = rs::stylize::sheet_of(backdrop_look(top, bottom), true);
    for (bool sketch : {true, false}) {
        const auto px = draw(q, sketch, sheet);
        const Range t = luma_range(px, q, 4, 2, 60, 12), b = luma_range(px, q, 4, 388, 60, 398);
        CHECK(t.mean() > b.mean() + 50.f);
    }
}

TEST_CASE("sheets: Sketch draws graphite on light paper, chalk on black, both on toned paper") {
    Quad q(400, true);
    // Shade in the left half of the quad (deep occlusion), light in the right half.
    for (uint32_t y = 100; y < 300; ++y)
        for (uint32_t x = 100; x < 200; ++x) q.f.ao[size_t(y) * 400 + x] = 0.1f;
    auto edge_luma = [&](const std::vector<uint8_t>& px) { // the outline at x = 100 (darkest or lightest)
        Range r = luma_range(px, q, 96, 150, 104, 250);
        return r;
    };
    SUBCASE("white paper: graphite only, dark outlines") {
        const Sheet sheet = colour_sheet(250, 250, 248);
        const auto px = draw(q, true, sheet);
        const float paper = luma_range(px, q, 4, 4, 40, 40).mean();
        CHECK(luma_range(px, q, 110, 110, 190, 290).lo < paper - 60.f); // hatching in the shade
        CHECK(luma_range(px, q, 210, 110, 290, 290).hi < paper + 8.f);  // nothing lighter than the paper
        CHECK(edge_luma(px).lo < paper - 100.f);
    }
    SUBCASE("black paper: white chalk only, light outlines") {
        const Sheet sheet = colour_sheet(28, 28, 30);
        const auto px = draw(q, true, sheet);
        const float paper = luma_range(px, q, 4, 4, 40, 40).mean();
        CHECK(paper < 45.f);
        CHECK(luma_range(px, q, 210, 110, 290, 290).hi > paper + 100.f); // chalk on the lit side
        CHECK(luma_range(px, q, 110, 110, 190, 290).lo > paper - 12.f);  // no graphite
        CHECK(edge_luma(px).hi > paper + 120.f);
    }
    SUBCASE("kraft: graphite in the shade and white chalk in the light") {
        const Sheet sheet = colour_sheet(184, 144, 104);
        const auto px = draw(q, true, sheet);
        const float paper = luma_range(px, q, 4, 4, 40, 40).mean();
        CHECK(luma_range(px, q, 110, 110, 190, 290).lo < paper - 30.f);
        CHECK(luma_range(px, q, 210, 110, 290, 290).hi > paper + 40.f);
        CHECK(edge_luma(px).lo < paper - 50.f); // dark outlines, as on toned paper
    }
}

TEST_CASE("sheets: Blueprint draws white on dark sheets and blue on a white sheet") {
    Quad q(400, true);
    SUBCASE("navy") {
        const auto px = draw(q, false, colour_sheet(16, 34, 64));
        const float sheet = luma_range(px, q, 4, 4, 40, 40).mean();
        CHECK(luma_range(px, q, 98, 150, 103, 250).hi > sheet + 80.f);
    }
    SUBCASE("white sheet, blue lines") {
        const auto px = draw(q, false, colour_sheet(246, 247, 244));
        const float sheet = luma_range(px, q, 4, 4, 40, 40).mean();
        CHECK(sheet > 225.f);
        bool blue_line = false;
        for (uint32_t x = 97; x < 104; ++x) {
            const size_t i = q.at(x, 200);
            if (luma(px, i) < sheet - 60.f && px[i + 2] > px[i] + 20) blue_line = true;
        }
        CHECK(blue_line);
    }
}

TEST_CASE("sheets: the default Blueprint line is crisp, with at most a hint of glow") {
    Quad q(1080, false);
    const auto with = draw(q, false, Sheet{}), without = draw(q, false, Sheet{}, 0.f);
    // The quad's left edge is at x = 270. Six pixels outside it, on a row
    // between grid lines, the glow may lift the blue only slightly.
    const uint32_t y = 540 + 17;
    for (uint32_t x : {262u, 263u, 264u}) {
        const size_t i = q.at(x, y);
        CHECK(std::abs(luma(with, i) - luma(without, i)) < 6.f);
    }
    // ... and the line itself is bright and narrow.
    int bright = 0;
    for (uint32_t x = 262; x < 279; ++x) bright += luma(with, q.at(x, y)) > 150.f;
    CHECK(bright >= 1);
    CHECK(bright <= 4);
}

TEST_CASE("sheets: a transparent render without a backdrop keeps the mode's own sheet only when opaque") {
    rs_look_desc look{};
    look.struct_size = sizeof look;
    CHECK(rs::stylize::sheet_of(look, false).kind == Sheet::Own);
    CHECK(rs::stylize::sheet_of(look, true).kind == Sheet::None);
}

// ---- AO overlay ----

namespace {
std::vector<uint8_t> grey_display(const Quad& q, uint8_t v = 160) {
    std::vector<uint8_t> px(size_t(q.s) * q.s * 4);
    for (uint32_t y = 0; y < q.s; ++y)
        for (uint32_t x = 0; x < q.s; ++x) {
            uint8_t* p = &px[q.at(x, y)];
            const uint8_t a = q.inside(x, y) ? 255 : 200; // the sky: partly transparent, untouched
            p[0] = p[1] = p[2] = std::min(v, a), p[3] = a;
        }
    return px;
}
} // namespace

TEST_CASE("ao overlay: darkens contact shading, leaves open faces, the background and glass alone") {
    Quad q(400, false);
    // A contact line across the middle of the quad, open elsewhere.
    for (uint32_t y = 100; y < 300; ++y)
        for (uint32_t x = 190; x < 210; ++x) q.f.ao[size_t(y) * 400 + x] = 0.3f;
    const auto before = grey_display(q);
    auto after = before;
    rs::stylize::ao_overlay(q.scene, q.f, 1.f, 1.f, after);
    CHECK(after[q.at(200, 200)] < 110);                  // in the contact line
    CHECK(after[q.at(130, 200)] == before[q.at(130, 200)]); // open face, far from it
    for (uint32_t y = 0; y < 400; ++y)
        for (uint32_t x = 0; x < 400; ++x)
            if (!q.inside(x, y)) REQUIRE(std::equal(after.begin() + q.at(x, y), after.begin() + q.at(x, y) + 4,
                                                    before.begin() + q.at(x, y)));
    // Higher strength is darker.
    auto strong = before;
    rs::stylize::ao_overlay(q.scene, q.f, 1.f, 3.f, strong);
    CHECK(strong[q.at(200, 200)] < after[q.at(200, 200)] - 20);
    // Glass: the same frame on a transmissive material is not shaded.
    q.scene.materials[1].transmission = 1.f;
    auto glass = before;
    rs::stylize::ao_overlay(q.scene, q.f, 1.f, 1.f, glass);
    CHECK(glass == before);
}

TEST_CASE("ao overlay: no dark halo where the background dilutes silhouette pixels") {
    Quad q(400, false);
    // Cycles averages AO over every sample of a pixel, and background samples
    // add nothing, so a half-covered silhouette pixel reads half occluded.
    for (uint32_t y = 100; y < 300; ++y)
        for (uint32_t x = 100; x < 300; ++x)
            if (x == 100 || x == 299 || y == 100 || y == 299) q.f.ao[size_t(y) * 400 + x] = 0.5f;
    const auto before = grey_display(q);
    auto after = before;
    rs::stylize::ao_overlay(q.scene, q.f, 1.f, 1.f, after);
    for (uint32_t t = 100; t < 300; ++t)
        for (auto [x, y] : {std::pair{100u, t}, std::pair{299u, t}, std::pair{t, 100u}, std::pair{t, 299u}})
            REQUIRE(after[q.at(x, y)] >= before[q.at(x, y)] - 4);
}

TEST_CASE("ao overlay: sampling noise is smoothed away") {
    Quad q(400, false);
    q.f.samples = 16;
    uint32_t h = 12345;
    for (uint32_t y = 100; y < 300; ++y)
        for (uint32_t x = 100; x < 300; ++x) {
            h = h * 1664525u + 1013904223u;
            q.f.ao[size_t(y) * 400 + x] = 0.55f + 0.4f * float(h >> 8) / 16777216.f; // mean 0.75, +-0.2
        }
    auto px = grey_display(q, 200);
    rs::stylize::ao_overlay(q.scene, q.f, 1.f, 1.f, px);
    const Range r = luma_range(px, q, 130, 130, 270, 270);
    CHECK(r.mean() == doctest::Approx(181).epsilon(0.05)); // 200 * (1 - 0.75 * 0.25^1.5)
    double var = 0;
    for (uint32_t y = 130; y < 270; ++y)
        for (uint32_t x = 130; x < 270; ++x) var += std::pow(luma(px, q.at(x, y)) - r.mean(), 2);
    const double sd = std::sqrt(var / r.n);
    MESSAGE("overlay noise sd " << sd << " levels (raw about 23)");
    CHECK(sd < 3.5);
}

TEST_CASE("ao overlay: offered in Photo, Muted and Toon only") {
    for (rs_mode m : {RS_MODE_PHOTO, RS_MODE_MUTED, RS_MODE_TOON}) CHECK(rs::stylize::takes_ao_overlay(m));
    for (rs_mode m : {RS_MODE_AO, RS_MODE_LINE, RS_MODE_SKETCH, RS_MODE_BLUEPRINT, RS_MODE_XRAY, RS_MODE_CLAY})
        CHECK_FALSE(rs::stylize::takes_ao_overlay(m));
}

// ---- through the session (reference backend) ----

namespace {
std::vector<uint8_t> display_of(rs_session* s, uint32_t W, uint32_t H) {
    std::vector<uint8_t> px(size_t(W) * H * 4);
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    REQUIRE(rs_frame_read_display(s, px.data(), W * 4, &fi) == RS_OK);
    return px;
}
std::vector<float> linear_of(rs_session* s, uint32_t W, uint32_t H) {
    std::vector<float> px(size_t(W) * H * 4);
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    REQUIRE(rs_frame_read_linear(s, px.data(), W * 16, &fi) == RS_OK);
    return px;
}
} // namespace

TEST_CASE("session: Sketch and Blueprint draw on the backdrop colour; the overlay shades Photo and Toon") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    const uint32_t W = 96, H = 72;

    SUBCASE("sheets") {
        for (rs_mode mode : {RS_MODE_SKETCH, RS_MODE_BLUEPRINT}) {
            CAPTURE(mode);
            rs_look_desc look = rs::default_look();
            REQUIRE(rs_look_set(s, &look) == RS_OK);
            auto rset = settings(W, H, mode, 4);
            rset.flags |= RS_RENDER_TRANSPARENT;
            w.reset();
            REQUIRE(rs_render_start(s, &rset) == RS_OK);
            REQUIRE(w.wait_converged(1));
            const auto marks = display_of(s, W, H);
            CHECK(marks[3] == 0); // no sheet: the sky corner is clear
            const float c[3] = {28, 28, 30};
            const rs_look_desc b = backdrop_look(c);
            look.backdrop = b.backdrop;
            std::memcpy(look.backdrop_color, b.backdrop_color, sizeof b.backdrop_color);
            REQUIRE(rs_look_set(s, &look) == RS_OK);
            const auto sheet = display_of(s, W, H);
            for (size_t i = 3; i < sheet.size(); i += 4) REQUIRE(sheet[i] == 255);
            CHECK(std::abs(int(sheet[0]) - 28) < 14); // the sheet, not a backdrop behind a cut-out
            REQUIRE(rs_render_cancel(s) == RS_OK);
        }
    }
    SUBCASE("overlay") {
        for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_TOON, RS_MODE_MUTED}) {
            for (uint32_t extra : {0u, uint32_t(RS_RENDER_PREVIEW)}) {
                CAPTURE(mode);
                CAPTURE(extra);
                rs_look_desc look = rs::default_look();
                look.auto_exposure = 0; // compare like with like
                REQUIRE(rs_look_set(s, &look) == RS_OK);
                auto rset = settings(W, H, mode, 16);
                rset.flags |= extra;
                w.reset();
                REQUIRE(rs_render_start(s, &rset) == RS_OK);
                REQUIRE(w.wait_converged(1));
                const auto off = display_of(s, W, H);
                const auto lin_off = linear_of(s, W, H);
                rset.flags |= RS_RENDER_AO_OVERLAY;
                rset.ao_distance = 1.5f;
                w.reset();
                REQUIRE(rs_render_start(s, &rset) == RS_OK);
                REQUIRE(w.wait_converged(1));
                const auto on = display_of(s, W, H);
                CHECK(linear_of(s, W, H) == lin_off); // the render itself is unchanged
                std::vector<float> depth(size_t(W) * H);
                uint32_t ch = 0;
                REQUIRE(rs_frame_read_pass(s, RS_PASS_DEPTH, depth.data(), W * 4, &ch) == RS_OK);
                int darker = 0;
                for (size_t i = 0; i < depth.size(); ++i) {
                    if (!std::isfinite(depth[i])) {
                        REQUIRE(std::equal(on.begin() + i * 4, on.begin() + i * 4 + 4, off.begin() + i * 4));
                        continue;
                    }
                    for (int c = 0; c < 3; ++c) REQUIRE(on[i * 4 + c] <= off[i * 4 + c]); // only darkens
                    darker += on[i * 4 + 1] + 6 < off[i * 4 + 1];
                }
                CHECK(darker > 30); // the box's foot on the ground
                REQUIRE(rs_render_cancel(s) == RS_OK);
            }
        }
    }
    rs_session_destroy(s);
}
