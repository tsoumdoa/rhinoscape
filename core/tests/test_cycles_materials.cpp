// Cycles material graphs (built only with RS_WITH_CYCLES): textures through the
// uv and world projections, alpha cut-outs, missing files, every slot at once,
// and the open-mesh test behind thin-walled glass.
#include <doctest/doctest.h>

#include "backends/cycles/cycles_materials.h"
#include "png_write.h"
#include "test_util.h"

#include <cmath>
#include <filesystem>
#include <string>
#include <vector>

using namespace rs_test;

namespace {

rs_session* cpu_session() {
    rs_session_desc d{};
    d.struct_size = sizeof d;
    d.backend = RS_BACKEND_CYCLES;
    d.device = RS_DEVICE_CPU;
    d.denoiser = RS_DENOISE_OFF;
    rs_session* s = nullptr;
    return rs_session_create(&d, &s) == RS_OK ? s : nullptr;
}

// Writes a w x h RGBA8 PNG into the temp folder and returns its UTF-8 path.
std::string write_png(const char* name, uint32_t w, uint32_t h, const std::vector<uint8_t>& rgba) {
    const auto p = std::filesystem::temp_directory_path() / name;
    const std::u8string u8 = p.u8string();
    const std::string path(u8.begin(), u8.end());
    REQUIRE(rs_png::write_rgba(path, rgba.data(), w, h, size_t(w) * 4));
    return path;
}

// Left pixel red, right pixel blue (opaque).
std::string red_blue_png() {
    return write_png("rs_mat_test_red_blue.png", 2, 1, {255, 0, 0, 255, 0, 0, 255, 255});
}

// 2 x 2 m plane at z = 0 with u along +x, v along +y, seen from above by a
// parallel camera that fills the frame (image x = world x).
void plane_scene(rs_session* s, uint32_t material_id) {
    static const float pos[] = {-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0};
    static const float uv[] = {0, 0, 1, 0, 1, 1, 0, 1};
    static const uint32_t idx[] = {0, 1, 2, 0, 2, 3};
    rs_mesh_desc m{};
    m.struct_size = sizeof m;
    m.positions = pos;
    m.uvs = uv;
    m.vertex_count = 4;
    m.indices = idx;
    m.triangle_count = 2;
    REQUIRE(rs_mesh_set(s, 1, &m) == RS_OK);
    auto inst = instance(1, 0, 0, 0, material_id, 1, 1);
    REQUIRE(rs_instance_set(s, 1, &inst) == RS_OK);
    rs_camera_desc c{};
    c.struct_size = sizeof c;
    c.projection = RS_PROJ_PARALLEL;
    c.eye[2] = 5;
    c.up[1] = 1;
    c.ortho_height = 2;
    c.fov_y_deg = 40;
    c.near_clip = 0.01;
    c.far_clip = 100;
    REQUIRE(rs_camera_set(s, &c) == RS_OK);
    rs_environment_desc e{};
    e.struct_size = sizeof e;
    e.kind = RS_ENV_UNIFORM;
    e.sky_color[0] = e.sky_color[1] = e.sky_color[2] = 1;
    e.strength = 1;
    e.sun_direction[2] = 1;
    REQUIRE(rs_environment_set(s, &e) == RS_OK);
}

rs_texture_desc texture(uint32_t slot, const std::string& path, uint32_t flags = 0, float amount = 1) {
    rs_texture_desc t{};
    t.struct_size = sizeof t;
    t.slot = slot;
    t.path = path.c_str();
    t.amount = amount;
    t.flags = flags;
    return t;
}

struct Pixels {
    uint32_t w = 0, h = 0;
    std::vector<float> color, albedo;
    // Mean of channel c over the left or right half (inner columns only).
    double mean(const std::vector<float>& px, bool left, int c) const {
        double sum = 0;
        int n = 0;
        for (uint32_t y = 2; y + 2 < h; ++y)
            for (uint32_t x = left ? 2 : w / 2 + 2; x < (left ? w / 2 - 2 : w - 2); ++x, ++n)
                sum += px[(size_t(y) * w + x) * 4 + c];
        return sum / n;
    }
};

Pixels render(rs_session* s, uint64_t rev, uint32_t flags = 0, uint32_t spp = 4) {
    FrameWaiter w;
    w.attach(s);
    REQUIRE(rs_scene_commit(s, rev) == RS_OK);
    auto rset = settings(32, 32, RS_MODE_PHOTO, spp);
    rset.flags = flags;
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(rev, 120000));
    rs_render_cancel(s);
    rs_set_frame_callback(s, nullptr, nullptr);
    Pixels p;
    p.w = p.h = 32;
    p.color.resize(32 * 32 * 4);
    p.albedo.resize(32 * 32 * 4);
    rs_frame_info info{};
    info.struct_size = sizeof info;
    REQUIRE(rs_frame_read_linear_into(s, p.color.data(), 32 * 16, 32, 32, &info) == RS_OK);
    uint32_t ch = 0;
    REQUIRE(rs_frame_read_pass(s, RS_PASS_ALBEDO, p.albedo.data(), 32 * 16, &ch) == RS_OK);
    for (float v : p.color) REQUIRE(std::isfinite(v));
    return p;
}

} // namespace

TEST_CASE("cycles materials: open and closed meshes") {
    MeshData box;
    box.add_box(0, 0, 0, 1, 1, 1); // 24 split vertices: closed only after welding
    rs::Mesh m;
    m.positions = box.positions;
    m.indices = box.indices;
    CHECK(rs::cycles::mesh_is_closed(m));
    m.indices.resize(m.indices.size() - 6); // drop one face
    CHECK_FALSE(rs::cycles::mesh_is_closed(m));
    rs::Mesh pane;
    pane.positions = {0, 0, 0, 1, 0, 0, 1, 0, 1, 0, 0, 1};
    pane.indices = {0, 1, 2, 0, 2, 3};
    CHECK_FALSE(rs::cycles::mesh_is_closed(pane));
    CHECK_FALSE(rs::cycles::mesh_is_closed(rs::Mesh{}));
    // Two coincident panes (front and back faces of a sheet) are closed.
    pane.indices.insert(pane.indices.end(), {0, 2, 1, 0, 3, 2});
    CHECK(rs::cycles::mesh_is_closed(pane));
}

TEST_CASE("cycles materials: thin variant only for transmissive, not already thin materials") {
    rs::Material m;
    CHECK_FALSE(rs::cycles::wants_thin_variant(m));
    m.transmission = 1;
    CHECK(rs::cycles::wants_thin_variant(m));
    m.thin_walled = true;
    CHECK_FALSE(rs::cycles::wants_thin_variant(m));
    CHECK_FALSE(rs::cycles::file_exists_utf8(""));
    CHECK_FALSE(rs::cycles::file_exists_utf8("Z:/definitely/missing.png"));
    CHECK(rs::cycles::file_exists_utf8(red_blue_png()));
}

TEST_CASE("cycles materials: base colour texture follows the uvs and the texture transform") {
    rs_session* s = cpu_session();
    REQUIRE(s);
    const std::string png = red_blue_png();
    plane_scene(s, 1);
    rs_texture_desc t = texture(RS_TEX_BASE_COLOR, png, RS_TEXF_CLOSEST);
    rs_material_desc m = material(0.5f, 0.5f, 0.5f);
    m.texture_count = 1;
    m.textures = &t;
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    Pixels p = render(s, 1);
    CHECK(p.mean(p.albedo, true, 0) > 0.9);  // left: red
    CHECK(p.mean(p.albedo, true, 2) < 0.1);
    CHECK(p.mean(p.albedo, false, 2) > 0.9); // right: blue
    CHECK(p.mean(p.albedo, false, 0) < 0.1);

    // Mirror u: u' = 1 - u.
    t.transform[0] = -1, t.transform[3] = 1, t.transform[5] = 1, t.transform[10] = 1;
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    p = render(s, 2);
    CHECK(p.mean(p.albedo, true, 2) > 0.9);
    CHECK(p.mean(p.albedo, false, 0) > 0.9);

    // Half amount blends with the base colour (linear 0.5).
    t = texture(RS_TEX_BASE_COLOR, png, RS_TEXF_CLOSEST, 0.5f);
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    p = render(s, 3);
    CHECK(p.mean(p.albedo, true, 0) == doctest::Approx(0.75).epsilon(0.05));
    CHECK(p.mean(p.albedo, true, 2) == doctest::Approx(0.25).epsilon(0.05));
    rs_session_destroy(s);
}

TEST_CASE("cycles materials: world planar projection is in metres") {
    rs_session* s = cpu_session();
    REQUIRE(s);
    const std::string png = red_blue_png();
    plane_scene(s, 1);
    // One tile every 2 m: x in [-1, 0) wraps to u in [0.5, 1) (blue), x in [0, 1) to [0, 0.5) (red).
    rs_texture_desc t = texture(RS_TEX_BASE_COLOR, png, RS_TEXF_CLOSEST);
    t.projection = RS_TEXPROJ_WORLD_PLANAR;
    t.transform[0] = 0.5f, t.transform[5] = 0.5f, t.transform[10] = 1;
    rs_material_desc m = material(0.5f, 0.5f, 0.5f);
    m.texture_count = 1;
    m.textures = &t;
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    Pixels p = render(s, 1);
    CHECK(p.mean(p.albedo, true, 2) > 0.9);
    CHECK(p.mean(p.albedo, false, 0) > 0.9);
    rs_session_destroy(s);
}

TEST_CASE("cycles materials: alpha channel cuts the surface out; missing files are skipped") {
    rs_session* s = cpu_session();
    REQUIRE(s);
    // White, left pixel fully transparent.
    const std::string png = write_png("rs_mat_test_cutout.png", 2, 1, {255, 255, 255, 0, 255, 255, 255, 255});
    plane_scene(s, 1);
    rs_texture_desc t = texture(RS_TEX_ALPHA, png, RS_TEXF_ALPHA_CHANNEL | RS_TEXF_CLOSEST);
    rs_material_desc m = material(0.8f, 0.8f, 0.8f);
    m.texture_count = 1;
    m.textures = &t;
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    Pixels p = render(s, 1, RS_RENDER_TRANSPARENT);
    CHECK(p.mean(p.color, true, 3) < 0.05);  // see-through to the transparent background
    CHECK(p.mean(p.color, false, 3) > 0.95);

    // A missing file must not render magenta: the base colour shows.
    const std::string missing = "Z:/rhinoscape/missing-texture.png";
    t = texture(RS_TEX_BASE_COLOR, missing);
    m = material(0.2f, 0.6f, 0.2f);
    m.texture_count = 1;
    m.textures = &t;
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    p = render(s, 2);
    CHECK(p.mean(p.albedo, true, 0) == doctest::Approx(0.2).epsilon(0.05));
    CHECK(p.mean(p.albedo, true, 1) == doctest::Approx(0.6).epsilon(0.05));
    rs_session_destroy(s);
}

TEST_CASE("cycles materials: every slot, coat, sheen, subsurface and true displacement render") {
    rs_session* s = cpu_session();
    REQUIRE(s);
    std::vector<uint8_t> grey(8 * 8 * 4);
    for (size_t i = 0; i < grey.size(); i += 4) {
        const uint8_t v = uint8_t(((i / 4) % 8 + (i / 32)) % 2 ? 200 : 60);
        grey[i] = grey[i + 1] = grey[i + 2] = v;
        grey[i + 3] = 255;
    }
    const std::string png = write_png("rs_mat_test_checker.png", 8, 8, grey);
    const std::string normal_png = write_png("rs_mat_test_flat_normal.png", 1, 1, {128, 128, 255, 255});
    plane_scene(s, 1);
    std::vector<rs_texture_desc> tex;
    for (uint32_t slot = 0; slot < RS_TEX_SLOT_COUNT; ++slot)
        tex.push_back(texture(slot, slot == RS_TEX_NORMAL ? normal_png : png, 0, 0.5f));
    tex[RS_TEX_CLEARCOAT_BUMP].flags = RS_TEXF_NORMAL_MAP;
    tex[RS_TEX_CLEARCOAT_BUMP].path = normal_png.c_str();
    tex[RS_TEX_ROUGHNESS].projection = RS_TEXPROJ_WORLD_BOX;
    tex[RS_TEX_ROUGHNESS].box_blend = 0.2f;
    tex[RS_TEX_METALLIC].flags = RS_TEXF_INVERT | RS_TEXF_CLAMP;
    rs_material_desc m = material(0.6f, 0.5f, 0.4f, 0.4f);
    m.specular_tint = 0.5f;
    m.anisotropic = 0.3f;
    m.sheen = 0.5f;
    m.sheen_tint = 0.5f;
    m.clearcoat = 1;
    m.clearcoat_roughness = 0.05f;
    m.subsurface = 0.5f;
    m.subsurface_color[0] = 0.9f, m.subsurface_color[1] = 0.6f, m.subsurface_color[2] = 0.5f;
    m.subsurface_radius = 0.005f;
    m.emission_strength = 0.1f;
    m.emission_color[0] = 1;
    m.displacement_scale = 0.01f;
    m.displacement_method = RS_DISPLACE_TRUE;
    m.texture_count = uint32_t(tex.size());
    m.textures = tex.data();
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    Pixels p = render(s, 1);
    CHECK(p.mean(p.color, true, 1) > 0.02);
    CHECK(p.mean(p.color, false, 1) > 0.02);
    rs_session_destroy(s);
}

TEST_CASE("cycles materials: single-surface glass renders thin-walled and stays bright") {
    rs_session* s = cpu_session();
    REQUIRE(s);
    plane_scene(s, 1);
    rs_material_desc glass = material(1, 1, 1, 0, 0, 1);
    REQUIRE(rs_material_set(s, 1, &glass) == RS_OK);
    // Seen from above against a white sky, a clear pane transmits most light.
    Pixels thin = render(s, 1, 0, 16);
    CHECK(thin.mean(thin.color, true, 1) > 0.6);
    // Switching the same material to opaque and back rebuilds the variant.
    rs_material_desc opaque = material(0.5f, 0.5f, 0.5f);
    REQUIRE(rs_material_set(s, 1, &opaque) == RS_OK);
    Pixels o = render(s, 2, 0, 4);
    CHECK(o.mean(o.albedo, true, 0) == doctest::Approx(0.5).epsilon(0.05));
    REQUIRE(rs_material_set(s, 1, &glass) == RS_OK);
    Pixels again = render(s, 3, 0, 16);
    CHECK(again.mean(again.color, true, 1) > 0.6);
    rs_session_destroy(s);
}
