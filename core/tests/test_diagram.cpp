#include <doctest/doctest.h>
#include "look/diagram.h"

#include <algorithm>
#include <cmath>

namespace {
struct Drawing {
    rs::SceneSnapshot s;
    rs::FrameBuffers f;
    std::vector<uint8_t> pixels;
    Drawing() : pixels(100 * 100 * 4, 255) {
        f.width = f.height = 100;
        f.depth.assign(100 * 100, INFINITY);
        s.camera.eye = {0, 0, 5};
        s.camera.target = {0, 0, 0};
        s.camera.up = {0, 1, 0};
        s.camera.projection = RS_PROJ_PARALLEL;
        s.camera.ortho_height = 4;
        auto mesh = std::make_shared<rs::Mesh>();
        // Adjacent triangles intentionally have no shared vertex indices.
        mesh->positions = {-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, -1, 0, 1, 1, 0, -1, 1, 0};
        mesh->indices = {0, 1, 2, 3, 4, 5};
        s.meshes[1] = mesh;
        s.instances[1].mesh_id = 1;
        s.instances[1].transform = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
    }
    int red(int x, int y) const { return pixels[4 * (100 * y + x)]; }
    void draw() { rs::diagram::line(s, f, pixels); }
    bool blank() const {
        return std::all_of(pixels.begin(), pixels.end(), [](uint8_t v) { return v == 255; });
    }
};
} // namespace

TEST_CASE("diagram: outlines survive flat depth and duplicated triangle vertices do not add seams") {
    Drawing d;
    d.draw();
    CHECK(d.red(25, 50) < 200);
    CHECK(d.red(50, 74) < 200);
    CHECK(d.red(50, 49) == 255);
    CHECK(d.red(50, 50) == 255);
}

TEST_CASE("diagram: line weight changes ink coverage without adding triangulation seams") {
    Drawing thin, thick;
    rs::diagram::line(thin.s, thin.f, thin.pixels, 0.5f);
    rs::diagram::line(thick.s, thick.f, thick.pixels, 3.f);
    CHECK(thin.red(26, 50) == 255);
    CHECK(thick.red(26, 50) < 200);
    CHECK(thick.red(50, 50) == 255);
}

TEST_CASE("diagram: instance transforms, lens shift and perspective projection") {
    Drawing d;
    d.s.instances[1].transform[3] = 0.4;
    d.s.camera.lens_shift = {0.2, 0.1};
    d.draw();
    CHECK(d.red(15, 60) < 200);
    CHECK(d.red(25, 60) == 255);
    CHECK(d.red(40, 35) < 200);
    Drawing p;
    p.s.camera.projection = RS_PROJ_PERSPECTIVE;
    p.s.camera.fov_y_deg = 90;
    p.draw();
    CHECK(p.red(40, 50) < 200);
    CHECK(p.red(25, 50) == 255);
}

TEST_CASE("diagram: paper has stable texture, a sky gradient and transparent cutouts") {
    Drawing d;
    d.f.ao.assign(10000, 1.f);
    auto other = d.pixels;
    d.pixels[3] = other[3] = 0;
    rs::diagram::paper(d.f, d.pixels);
    rs::diagram::paper(d.f, other);
    CHECK(d.pixels == other);
    CHECK(d.red(0, 0) == 0);
    CHECK(d.red(10, 0) < d.red(10, 95));
    CHECK(d.pixels[400 + 2] > d.pixels[400]);
    CHECK(d.pixels[39000 + 2] < d.pixels[39000]);
}

TEST_CASE("diagram: paper without AO or depth still applies the paper texture unshaded") {
    // No AO: clay shading is skipped, but grain and the sky wash still apply.
    Drawing d;
    d.pixels.assign(d.pixels.size(), 200);
    for (size_t i = 3; i < d.pixels.size(); i += 4) d.pixels[i] = 255;
    const auto input = d.pixels;
    rs::diagram::paper(d.f, d.pixels);
    CHECK(d.pixels != input);
    CHECK(d.red(10, 0) < d.red(10, 95)); // blue-grey wash near the top of the sky
    // Warm paper tone from the unshaded value: red sits above blue on geometry-free paper low down.
    CHECK(d.pixels[4 * (100 * 95 + 10) + 2] < d.pixels[4 * (100 * 95 + 10)]);
    int distinct = 0;
    for (int x = 1; x < 100; ++x) distinct += d.red(x, 95) != d.red(x - 1, 95);
    CHECK(distinct > 10); // fibre grain, not a flat fill

    // Same pixels shaded with AO differ from the unshaded fallback.
    Drawing shaded;
    shaded.pixels = input;
    shaded.f.depth.assign(100 * 100, 5.f);
    shaded.f.ao.assign(100 * 100, 1.f);
    rs::diagram::paper(shaded.f, shaded.pixels);
    CHECK(shaded.pixels != d.pixels);

    // No depth at all: no out-of-bounds reads, texture still applied, alpha kept.
    Drawing nodepth;
    nodepth.pixels = input;
    nodepth.f.depth.clear();
    rs::diagram::paper(nodepth.f, nodepth.pixels);
    CHECK(nodepth.pixels != input);
    CHECK(nodepth.pixels[3] == 255);
}

TEST_CASE("diagram: muted lifts shadows, reduces chroma and preserves alpha") {
    std::vector<uint8_t> p = {0,0,0,255, 255,0,0,255, 0,0,0,0};
    rs::diagram::muted(p);
    CHECK(p[0] > 0);
    CHECK(p[4] > p[5]);
    CHECK(p[4] - p[5] < 140);
    CHECK(p[8] == 0);
    CHECK(p[11] == 0);
}

TEST_CASE("diagram: adjacent panels retain a seam even with identical IDs, normals and depth") {
    Drawing d;
    d.s.instances[1].transform[0] = 0.5;
    d.s.instances[1].transform[3] = -0.5;
    d.s.instances[2] = d.s.instances[1];
    d.s.instances[2].transform[3] = 0.5;
    d.f.depth.assign(100 * 100, 5.f);
    d.f.object_id.assign(100 * 100, 1.f);
    d.draw();
    CHECK(d.red(50, 50) < 200);
    CHECK(d.red(45, 50) == 255);
}

TEST_CASE("diagram: AO is bounded and never bleeds into a neighbouring layer colour") {
    Drawing d;
    d.f.depth.assign(100 * 100, 5.f);
    d.f.ao.assign(100 * 100, 0.f);
    d.f.object_id.assign(100 * 100, 1.f);
    d.f.samples = 16;
    const int pixel = 50 * 100 + 50;
    d.f.ao[pixel] = 1.f;
    d.f.object_id[pixel] = 2.f;
    d.pixels[4 * pixel] = 176;
    d.pixels[4 * pixel + 1] = 92;
    d.pixels[4 * pixel + 2] = 32;
    d.draw();
    CHECK(d.red(50, 50) == 176);
    CHECK(d.pixels[4 * pixel + 1] == 92);
    CHECK(d.pixels[4 * pixel + 2] == 32);
    CHECK(d.red(49, 50) >= 180);
    CHECK(d.red(49, 50) < 210);
}

TEST_CASE("diagram: reject hidden, occluded and clipped edges") {
    Drawing d;
    SUBCASE("visibility") { d.s.instances[1].visible = false; }
    SUBCASE("layer") { d.s.layers[0].visible = false; }
    SUBCASE("closer object") { d.f.depth.assign(100 * 100, 2.f); }
    SUBCASE("near") { d.s.camera.near_clip = 6; }
    SUBCASE("far") { d.s.camera.far_clip = 4; }
    d.draw();
    CHECK(d.blank());
}

TEST_CASE("diagram: clay uses AO on the model and leaves the depth pass untouched") {
    rs::FrameBuffers f;
    f.width = 3;
    f.height = 1;
    f.samples = 16;
    f.depth = {2, 2, INFINITY};
    f.ao = {0, 1, 0};
    std::vector<uint8_t> pixels(12, 180);
    pixels[3] = pixels[7] = pixels[11] = 255;
    rs::diagram::clay(f, pixels);
    CHECK(pixels[0] < pixels[4]);
    CHECK(pixels[4] < pixels[8]);
    CHECK(pixels[11] == 255);
    CHECK(std::isinf(f.depth[2]));
}
