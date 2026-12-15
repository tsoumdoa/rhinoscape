#include <doctest/doctest.h>

#include "backends/reference/reference_backend.h"
#include "look/diagram.h"
#include "look/stylize.h"
#include "test_util.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <numeric>
#include <vector>

using namespace rs_test;

namespace {

// A 2x2 quad facing an orthographic camera, with the passes a Line-class
// render produces: the quad covers pixels [s/4, 3s/4) in both directions.
struct Frame {
    rs::SceneSnapshot scene;
    rs::FrameBuffers f;
    explicit Frame(uint32_t size = 200, bool transparent = false) {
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
        scene.instances[1].object_index = 7;
        scene.instances[1].transform = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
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
                const bool in = x >= size / 4 && x < 3 * size / 4 && y >= size / 4 && y < 3 * size / 4;
                f.color[i * 4 + 3] = in || !transparent ? 1.f : 0.f;
                f.albedo[i * 4 + 3] = 1.f;
                f.normal[i * 4 + 3] = 1.f;
                if (!in) continue;
                f.depth[i] = 5.f;
                f.object_id[i] = 7.f;
                f.normal[i * 4 + 2] = 1.f; // towards the camera
                for (int c = 0; c < 3; ++c) f.albedo[i * 4 + c] = 0.8f, f.color[i * 4 + c] = 0.5f;
            }
    }
    size_t at(uint32_t x, uint32_t y) const { return (size_t(y) * f.width + x) * 4; }
};

std::vector<uint8_t> sketch_of(const Frame& fr, float opacity = 1, const rs::stylize::Sheet& sheet = {}) {
    std::vector<uint8_t> out;
    const auto strokes = rs::diagram::extract_strokes(fr.scene, fr.f.width, fr.f.height, 0.05 * fr.f.height + 8);
    rs::stylize::sketch(strokes, fr.scene, fr.f, RS_TOON_LIGHT_SUN, opacity, 1.f, out, sheet);
    return out;
}
std::vector<uint8_t> blueprint_of(const Frame& fr, float opacity = 1, const rs::stylize::Sheet& sheet = {}) {
    std::vector<uint8_t> out;
    const auto strokes = rs::diagram::extract_strokes(fr.scene, fr.f.width, fr.f.height, 0.05 * fr.f.height + 8);
    rs::stylize::blueprint(strokes, fr.scene, fr.f, RS_TOON_LIGHT_SUN, opacity, 1.f, out, sheet);
    return out;
}
int luma(const std::vector<uint8_t>& px, size_t i) { return (px[i] * 2126 + px[i + 1] * 7152 + px[i + 2] * 722) / 10000; }

// Mean luma of a square region.
double mean_luma(const std::vector<uint8_t>& px, uint32_t w, uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1) {
    double sum = 0;
    for (uint32_t y = y0; y < y1; ++y)
        for (uint32_t x = x0; x < x1; ++x) sum += luma(px, (size_t(y) * w + x) * 4);
    return sum / double((x1 - x0) * (y1 - y0));
}

rs_render_settings render_settings(rs_mode mode, uint32_t samples, bool transparent = false) {
    auto r = settings(64, 48, mode, samples);
    if (transparent) r.flags |= RS_RENDER_TRANSPARENT;
    return r;
}

std::vector<uint8_t> read_display(rs_session* s) {
    std::vector<uint8_t> px(64 * 48 * 4);
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    REQUIRE(rs_frame_read_display(s, px.data(), 64 * 4, &fi) == RS_OK);
    return px;
}

std::vector<float> read_linear(rs_session* s) {
    std::vector<float> px(64 * 48 * 4);
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    REQUIRE(rs_frame_read_linear(s, px.data(), 64 * 16, &fi) == RS_OK);
    return px;
}

size_t count_diff(const std::vector<uint8_t>& a, const std::vector<uint8_t>& b) {
    size_t d = 0;
    for (size_t i = 0; i < a.size(); ++i) d += a[i] != b[i];
    return d;
}

} // namespace

TEST_CASE("stylize: outline opacity defaults per mode and the three ranges of outline") {
    using rs::stylize::outline_opacity;
    for (rs_mode m : {RS_MODE_LINE, RS_MODE_TOON, RS_MODE_SKETCH, RS_MODE_BLUEPRINT}) CHECK(outline_opacity(m, 0) == 1.f);
    for (rs_mode m : {RS_MODE_PHOTO, RS_MODE_CLAY, RS_MODE_MUTED, RS_MODE_AO, RS_MODE_XRAY})
        CHECK(outline_opacity(m, 0) == 0.f);
    for (rs_mode m : {RS_MODE_PHOTO, RS_MODE_LINE, RS_MODE_XRAY}) {
        CHECK(outline_opacity(m, 0.4f) == doctest::Approx(0.4f));
        CHECK(outline_opacity(m, 3.f) == 1.f);
        CHECK(outline_opacity(m, -0.2f) == 0.f);
        CHECK(outline_opacity(m, -1.f) == 0.f);
    }
}

TEST_CASE("stylize: Line ink opacity 1 is Line itself, 0 leaves the fills, between blends") {
    Frame fr(100);
    std::vector<uint8_t> base(100 * 100 * 4, 200);
    for (size_t i = 3; i < base.size(); i += 4) base[i] = 255;
    auto legacy = base, full = base, none = base, half = base;
    rs::diagram::line(fr.scene, fr.f, legacy);
    rs::diagram::line(fr.scene, fr.f, full, 1.f, 1.f);
    rs::diagram::line(fr.scene, fr.f, none, 1.f, 0.f);
    rs::diagram::line(fr.scene, fr.f, half, 1.f, 0.5f);
    CHECK(legacy == full);
    const size_t edge = fr.at(25, 50);
    CHECK(full[edge] < 100);
    CHECK(none[edge] == 200);
    CHECK(half[edge] > full[edge]);
    CHECK(half[edge] < none[edge]);
}

TEST_CASE("stylize: edge coverage puts heavier ink on outlines with a larger radius") {
    Frame fr(100);
    const auto thin = rs::diagram::edge_coverage(fr.scene, fr.f, 1.f, 0.3f, 0.3f);
    const auto thick = rs::diagram::edge_coverage(fr.scene, fr.f, 1.f, 1.5f, 0.3f);
    REQUIRE(thin.size() == 100 * 100);
    const auto sum = [](const std::vector<uint8_t>& v) { return std::accumulate(v.begin(), v.end(), size_t(0)); };
    CHECK(sum(thick) > sum(thin) * 2);
    CHECK(thin[50 * 100 + 50] == 0); // no seam through the middle of the quad
}

TEST_CASE("stylize: strokes chain collinear triangulated edges and keep a stable seed") {
    Frame fr(200);
    // Split the quad's bottom edge with an extra vertex: still one straight stroke.
    auto mesh = std::make_shared<rs::Mesh>();
    mesh->positions = {-1, -1, 0, 0, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0};
    mesh->indices = {0, 1, 4, 1, 3, 4, 1, 2, 3};
    fr.scene.meshes[1] = mesh;
    const auto a = rs::diagram::extract_strokes(fr.scene, 200, 200, 10);
    const auto b = rs::diagram::extract_strokes(fr.scene, 200, 200, 10);
    // Four sides; the corners are 90 degrees, so each side is a stroke of its own
    // (or the walk closes the loop into fewer strokes only through gentle turns).
    CHECK(a.strokes.size() == 4);
    REQUIRE(a.strokes.size() == b.strokes.size());
    for (size_t i = 0; i < a.strokes.size(); ++i) {
        CHECK(a.strokes[i].seed == b.strokes[i].seed);
        CHECK(a.strokes[i].object == 7);
    }
    size_t three_point = 0;
    for (const auto& s : a.strokes) three_point += s.count == 3;
    CHECK(three_point == 1); // the split bottom edge
}

// At 540 pixels the quad covers [135, 405); its left edge is at x = 135.
TEST_CASE("stylize: Sketch is deterministic, inks the edges and leaves lit paper light") {
    Frame fr(540);
    const auto a = sketch_of(fr), b = sketch_of(fr);
    CHECK(a == b);
    const double paper_bg = mean_luma(a, 540, 10, 10, 60, 60);     // background sheet
    const double surface = mean_luma(a, 540, 220, 220, 320, 320);  // lit face, no hatching
    const double edge = mean_luma(a, 540, 134, 200, 137, 340);     // band over the left edge
    CHECK(paper_bg > 225);
    CHECK(surface > 225);
    CHECK(edge < paper_bg - 25);
    for (size_t i = 3; i < a.size(); i += 4) CHECK(a[i] == 255);
}

TEST_CASE("stylize: Sketch hatches occluded surfaces and the drawing scales with the image") {
    // Occlude the right third of the quad: x in [315, 405) at 540 pixels.
    auto occlude = [](Frame& fr) {
        const uint32_t n = fr.f.width;
        for (uint32_t y = 0; y < n; ++y)
            for (uint32_t x = n * 7 / 12; x < n; ++x) fr.f.ao[size_t(y) * n + x] = 0.f;
    };
    Frame fr(540);
    occlude(fr);
    const auto a = sketch_of(fr);
    const double lit_face = mean_luma(a, 540, 160, 200, 290, 340);
    const double dark_face = mean_luma(a, 540, 330, 200, 395, 340);
    CHECK(dark_face < lit_face - 20);
    // Same drawing at twice the size: similar tone in the same place.
    Frame big(1080);
    occlude(big);
    const auto c = sketch_of(big);
    const double big_face = mean_luma(c, 1080, 660, 400, 790, 680);
    CHECK(std::abs(big_face - dark_face) < 10);
}

TEST_CASE("stylize: Sketch without outlines draws no edge ink") {
    Frame fr(540);
    const auto with = sketch_of(fr, 1.f), without = sketch_of(fr, 0.f);
    const double edge_with = mean_luma(with, 540, 134, 200, 137, 340);
    const double edge_without = mean_luma(without, 540, 134, 200, 137, 340);
    CHECK(edge_without > edge_with + 25);
    CHECK(edge_without > 220);
}

TEST_CASE("stylize: Blueprint is deterministic, blue, with white edges and a grid") {
    Frame fr(540);
    const auto a = blueprint_of(fr), b = blueprint_of(fr);
    CHECK(a == b);
    const size_t ground = fr.at(10, 13);
    CHECK(a[ground + 2] > a[ground] + 60); // blue
    CHECK(mean_luma(a, 540, 134, 200, 137, 340) > mean_luma(a, 540, 220, 220, 320, 320) + 30); // white edge
    // The grid: the ground is not one flat colour along a row.
    int lo = 255, hi = 0;
    for (uint32_t x = 0; x < 120; ++x) lo = std::min(lo, luma(a, fr.at(x, 5))), hi = std::max(hi, luma(a, fr.at(x, 5)));
    CHECK(hi - lo >= 12);
}

TEST_CASE("stylize: drawn styles without a sheet (transparent, no backdrop) draw only the marks") {
    Frame fr(540, true);
    rs::stylize::Sheet none;
    none.kind = rs::stylize::Sheet::None;
    const auto s = sketch_of(fr, 1, none), b = blueprint_of(fr, 1, none);
    for (const auto* px : {&s, &b}) {
        CHECK((*px)[fr.at(5, 5) + 3] == 0);         // far from the model
        CHECK((*px)[fr.at(270, 270) + 3] < 255);    // an open, lit surface: hardly any marks
        CHECK((*px)[fr.at(530, 300) + 3] == 0);
        int edge = 0; // the outline at x = 135 is drawn
        for (uint32_t x = 130; x < 141; ++x) edge = std::max<int>(edge, (*px)[fr.at(x, 270) + 3]);
        CHECK(edge > 60);
        // Premultiplied: colour never exceeds alpha.
        for (size_t i = 0; i < px->size(); i += 4)
            for (int c = 0; c < 3; ++c) CHECK((*px)[i + c] <= (*px)[i + 3]);
    }
}

TEST_CASE("stylize: repair_fringe fills partly covered background-depth pixels from their neighbour") {
    Frame fr(100, true);
    // A partly covered pixel just outside the quad whose depth sample missed.
    const size_t i = size_t(50) * 100 + 24;
    fr.f.color[i * 4 + 3] = 0.5f;
    std::vector<uint8_t> px(100 * 100 * 4, 0);
    const size_t j = fr.at(25, 50);
    px[j] = 200, px[j + 1] = 100, px[j + 2] = 50, px[j + 3] = 255; // covered neighbour
    px[i * 4 + 3] = 128;                                               // black fill, alpha 0.5
    rs::stylize::repair_fringe(fr.f, px);
    CHECK(px[i * 4] == 100);
    CHECK(px[i * 4 + 1] == 50);
    CHECK(px[i * 4 + 2] == 25);
    CHECK(px[i * 4 + 3] == 128);
}

TEST_CASE("stylize: backdrop is the exact sRGB encoding behind a transparent render, untouched where opaque") {
    rs_look_desc look = rs::default_look();
    look.backdrop = RS_BACKDROP_SOLID;
    look.backdrop_color[0] = 0.5f, look.backdrop_color[1] = 0.2159f, look.backdrop_color[2] = 0.f;
    CHECK(rs::stylize::encode_srgb8(0.5f) == 188);
    CHECK(rs::stylize::encode_srgb8(0.2159f) == 128);
    CHECK(rs::stylize::encode_srgb8(1.f) == 255);
    std::vector<uint8_t> px = {0, 0, 0, 0, 10, 20, 30, 255, 60, 40, 20, 128};
    rs::stylize::backdrop(px, 3, 1, look);
    CHECK(px[0] == 188);
    CHECK(px[1] == 128);
    CHECK(px[2] == 0);
    CHECK(px[3] == 255);
    CHECK(std::vector<uint8_t>(px.begin() + 4, px.begin() + 8) == std::vector<uint8_t>{10, 20, 30, 255});
    CHECK(px[8] == 60 + (188 * 127 + 127) / 255); // premultiplied "over"
    CHECK(px[11] == 255);
    std::vector<uint8_t> none = {1, 2, 3, 0};
    look.backdrop = RS_BACKDROP_NONE;
    rs::stylize::backdrop(none, 1, 1, look);
    CHECK(none == std::vector<uint8_t>{1, 2, 3, 0});
}

TEST_CASE("stylize: a backdrop seen through tinted resin takes its colour, by the display's alpha") {
    rs_look_desc look = rs::default_look();
    look.backdrop = RS_BACKDROP_SOLID;
    for (int c = 0; c < 3; ++c) look.backdrop_color[c] = 1.f;
    // Four pixels: empty, half covered by amber resin, the same without any
    // transmittance recorded, and opaque.
    const std::vector<uint8_t> src = {0, 0, 0, 0, 40, 20, 5, 128, 40, 20, 5, 128, 10, 20, 30, 255};
    const std::vector<float> transmit = {1, 1, 1, 0.9f, 0.5f, 0.1f, 0, 0, 0, 0, 0, 0};
    std::vector<uint8_t> px = src, plain = src;
    rs::stylize::backdrop(px, 4, 1, look, transmit.data());
    rs::stylize::backdrop(plain, 4, 1, look);
    for (size_t i = 3; i < px.size(); i += 4) CHECK(px[i] == 255);
    // Nothing in front: the backdrop itself. Opaque: untouched.
    CHECK(std::vector<uint8_t>(px.begin(), px.begin() + 4) == std::vector<uint8_t>{255, 255, 255, 255});
    CHECK(std::vector<uint8_t>(px.begin() + 12, px.end()) == std::vector<uint8_t>{10, 20, 30, 255});
    // Amber: red comes through most, blue least, and blue well below the grey
    // an alpha-only composite gives.
    CHECK(px[4] > px[5] + 20);
    CHECK(px[5] > px[6] + 40);
    CHECK(px[6] + 30 < plain[6]);
    // The amount follows alpha, the hue the transmittance: (0.9, 0.5, 0.1) of
    // mean 0.5 over the half that alpha leaves open (127 / 255), in linear light.
    auto expect = [](int own8, float t) {
        auto lin = [](float v) { return v <= 0.04045f ? v / 12.92f : std::pow((v + 0.055f) / 1.055f, 2.4f); };
        const float own = lin(float((own8 * 255 + 64) / 128) / 255.f);
        const float share = std::min(1.f, t / 0.5f * (127.f / 255.f));
        return int(rs::stylize::encode_srgb8(own * (1.f - share) + share));
    };
    CHECK(std::abs(int(px[4]) - expect(40, 0.9f)) <= 1);
    CHECK(std::abs(int(px[5]) - expect(20, 0.5f)) <= 1);
    CHECK(std::abs(int(px[6]) - expect(5, 0.1f)) <= 1);
    // No transmittance recorded for a pixel: the plain composite.
    CHECK(std::vector<uint8_t>(px.begin() + 8, px.begin() + 12) == std::vector<uint8_t>(plain.begin() + 8, plain.begin() + 12));
}

TEST_CASE("stylize: gradient backdrop runs top to bottom, dithered, without banding steps") {
    rs_look_desc look = rs::default_look();
    look.backdrop = RS_BACKDROP_GRADIENT;
    for (int c = 0; c < 3; ++c) look.backdrop_color[c] = 1.f, look.backdrop_color2[c] = 0.f;
    const uint32_t w = 64, h = 1000;
    std::vector<uint8_t> px(size_t(w) * h * 4, 0);
    rs::stylize::backdrop(px, w, h, look);
    std::vector<double> row(h, 0);
    for (uint32_t y = 0; y < h; ++y) {
        for (uint32_t x = 0; x < w; ++x) row[y] += px[(size_t(y) * w + x) * 4];
        row[y] /= w;
    }
    CHECK(row.front() > 253.5);
    CHECK(row.back() < 1.5);
    for (uint32_t y = 1; y < h; ++y) CHECK(row[y] <= row[y - 1] + 0.75); // monotonic within dither noise
    // Dithered: some rows mix two neighbouring levels.
    size_t mixed = 0;
    for (uint32_t y = 0; y < h; ++y) {
        int lo = 255, hi = 0;
        for (uint32_t x = 0; x < w; ++x) lo = std::min<int>(lo, px[(size_t(y) * w + x) * 4]), hi = std::max<int>(hi, px[(size_t(y) * w + x) * 4]);
        mixed += hi > lo;
    }
    CHECK(mixed > h / 4);
    for (size_t i = 3; i < px.size(); i += 4) CHECK(px[i] == 255);
}

TEST_CASE("session: a look-only change draws and removes outlines on a finished Photo frame") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    auto rset = render_settings(RS_MODE_PHOTO, 4);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(1));
    auto* ref = rs::ref::as_reference(s->backend.get());
    REQUIRE(ref);
    const auto plain = read_display(s);
    const auto linear = read_linear(s);
    const uint32_t frames = w.frames;

    rs_look_desc look = rs::default_look();
    look.outline = 1;
    REQUIRE(rs_look_set(s, &look) == RS_OK);
    CHECK_FALSE(ref->running());
    CHECK(w.frames == frames + 1);
    const auto inked = read_display(s);
    CHECK(count_diff(plain, inked) > 40);
    // Ink only darkens a light picture.
    long darker = 0, lighter = 0;
    for (size_t i = 0; i < plain.size(); i += 4) {
        darker += luma(inked, i) < luma(plain, i);
        lighter += luma(inked, i) > luma(plain, i) + 1;
    }
    CHECK(darker > 20);
    CHECK(lighter * 10 < darker);
    CHECK(read_linear(s) == linear);

    look.outline = -1;
    REQUIRE(rs_look_set(s, &look) == RS_OK);
    CHECK(read_display(s) == plain);
    look.outline = 0; // Photo's default: none
    REQUIRE(rs_look_set(s, &look) == RS_OK);
    CHECK(read_display(s) == plain);
    rs_session_destroy(s);
}

TEST_CASE("session: Toon draws outlines by default, Line keeps its own, and outline < 0 removes them") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    for (rs_mode mode : {RS_MODE_TOON, RS_MODE_LINE, RS_MODE_SKETCH, RS_MODE_BLUEPRINT}) {
        CAPTURE(mode);
        rs_look_desc look = rs::default_look();
        REQUIRE(rs_look_set(s, &look) == RS_OK);
        w.reset();
        auto rset = render_settings(mode, 2);
        REQUIRE(rs_render_start(s, &rset) == RS_OK);
        REQUIRE(w.wait_converged(1));
        const auto with = read_display(s);
        look.outline = -1;
        REQUIRE(rs_look_set(s, &look) == RS_OK);
        const auto without = read_display(s);
        CHECK(count_diff(with, without) > 40);
        look.outline = 0;
        REQUIRE(rs_look_set(s, &look) == RS_OK);
        CHECK(read_display(s) == with); // deterministic redraw from the same frame
        REQUIRE(rs_render_cancel(s) == RS_OK);
    }
    rs_session_destroy(s);
}

TEST_CASE("session: the backdrop shows behind transparent renders in every mode, passes and linear unchanged") {
    rs_session* s = make_session();
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    // Sketch and Blueprint make the backdrop their sheet (test_sheets.cpp).
    for (rs_mode mode : {RS_MODE_PHOTO, RS_MODE_LINE, RS_MODE_AO, RS_MODE_TOON, RS_MODE_CLAY, RS_MODE_MUTED, RS_MODE_XRAY}) {
        CAPTURE(mode);
        rs_look_desc look = rs::default_look();
        REQUIRE(rs_look_set(s, &look) == RS_OK);
        w.reset();
        auto rset = render_settings(mode, 2, true);
        REQUIRE(rs_render_start(s, &rset) == RS_OK);
        REQUIRE(w.wait_converged(1));
        const auto before = read_display(s);
        const auto linear = read_linear(s);
        std::vector<float> depth(64 * 48);
        uint32_t ch = 0;
        REQUIRE(rs_frame_read_pass(s, RS_PASS_DEPTH, depth.data(), 64 * 4, &ch) == RS_OK);
        // Top-left corner looks at the sky: transparent without a backdrop.
        CHECK(before[3] == 0);

        look.backdrop = RS_BACKDROP_SOLID;
        look.backdrop_color[0] = 0.9f, look.backdrop_color[1] = 0.5f, look.backdrop_color[2] = 0.1f;
        REQUIRE(rs_look_set(s, &look) == RS_OK);
        const auto after = read_display(s);
        CHECK(after[0] == rs::stylize::encode_srgb8(0.9f));
        CHECK(after[1] == rs::stylize::encode_srgb8(0.5f));
        CHECK(after[2] == rs::stylize::encode_srgb8(0.1f));
        for (size_t i = 0; i < after.size(); i += 4) {
            CHECK(after[i + 3] == 255);
            if (before[i + 3] == 255) CHECK(std::equal(after.begin() + i, after.begin() + i + 4, before.begin() + i));
        }
        CHECK(read_linear(s) == linear);
        std::vector<float> depth2(64 * 48);
        REQUIRE(rs_frame_read_pass(s, RS_PASS_DEPTH, depth2.data(), 64 * 4, &ch) == RS_OK);
        CHECK(std::memcmp(depth.data(), depth2.data(), depth.size() * sizeof(float)) == 0);
        REQUIRE(rs_render_cancel(s) == RS_OK);
    }
    rs_session_destroy(s);
}
