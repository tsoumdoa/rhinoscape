// .rsscene reader (tools/scene_file.h, docs/scene-file.md): writes a small
// scene with every record type, reads it back, stages it into a reference
// session and renders a frame. Also checks the error paths.
#include <doctest/doctest.h>

#include "scene_file.h"
#include "test_util.h"

#include <cmath>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

using namespace rs_test;

namespace {

std::filesystem::path temp_file(const char* name) {
    auto dir = std::filesystem::temp_directory_path() / "rs_core_tests";
    std::filesystem::create_directories(dir);
    return dir / name;
}

rs_scene::Mesh box_mesh(uint64_t id, float x0, float y0, float z0, float x1, float y1, float z1, bool attrs) {
    MeshData m;
    m.add_box(x0, y0, z0, x1, y1, z1);
    rs_scene::Mesh out;
    out.id = id;
    out.positions = m.positions;
    out.indices = m.indices;
    if (attrs) {
        const size_t nv = m.positions.size() / 3;
        out.normals.assign(nv * 3, 0.0f);
        out.uvs.resize(nv * 2);
        for (size_t f = 0; f < nv / 4; ++f) {
            // Flat face normal from the first triangle of each quad.
            const float* p = &m.positions[f * 12];
            const float a[3] = {p[3] - p[0], p[4] - p[1], p[5] - p[2]}, b[3] = {p[6] - p[0], p[7] - p[1], p[8] - p[2]};
            float n[3] = {a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
            const float l = std::sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
            for (int v = 0; v < 4; ++v) {
                for (int k = 0; k < 3; ++k) out.normals[(f * 4 + v) * 3 + k] = n[k] / l;
                out.uvs[(f * 4 + v) * 2] = float(v == 1 || v == 2);
                out.uvs[(f * 4 + v) * 2 + 1] = float(v >= 2);
            }
        }
    }
    return out;
}

rs_scene::Scene sample_scene() {
    rs_scene::Scene s;
    s.has_camera = true;
    s.camera.desc = perspective({6, -8, 5}, {0, 0, 1}, 40);
    s.camera.desc.lens_shift[0] = 0.05;
    s.camera.frustum_aspect = 4.0 / 3.0;

    s.has_environment = true;
    s.environment.desc = sun_sky(0.4, -0.6, 0.7);
    s.environment.desc.ground_mode = 1;
    s.environment.desc.ground_elevation = 0;
    s.environment.hdri_path = "C:/no/such/panorama.hdr";
    s.environment.desc.hdri_rotation_deg = 30;
    rs_light_desc point{};
    point.kind = 0;
    point.color[0] = 1, point.color[1] = 0.9f, point.color[2] = 0.8f;
    point.location[0] = 2, point.location[1] = -2, point.location[2] = 3;
    point.direction[2] = -1;
    point.power = 200;
    point.smooth = 0.5f;
    point.cast_shadows = 1;
    rs_light_desc rect = point;
    rect.kind = 2;
    rect.u[0] = 1, rect.v[1] = 1;
    rect.cast_shadows = 0;
    s.environment.lights = {point, rect};

    rs_scene::Layer l1;
    l1.id = 1;
    l1.desc = layer(0.2f, 0.5f, 0.9f);
    l1.full_path = "Site::Ground";
    rs_scene::Layer l2;
    l2.id = 7;
    l2.desc = layer(0.9f, 0.4f, 0.3f);
    l2.desc.flags = 1;
    l2.full_path = "Building::Glas \xC3\xA4"; // UTF-8 a-umlaut
    s.layers = {l1, l2};

    rs_scene::Material m1;
    m1.id = 1;
    m1.name = "Concrete";
    m1.desc = material(0.6f, 0.6f, 0.58f, 0.9f);
    rs_scene::Material m2;
    m2.id = 2;
    m2.name = "Painted metal";
    m2.desc = material(0.7f, 0.3f, 0.2f, 0.4f, 0.5f);
    m2.desc.clearcoat = 0.5f;
    m2.desc.subsurface_color[1] = 0.25f;
    m2.desc.displacement_method = RS_DISPLACE_TRUE;
    rs_scene::Texture t1;
    t1.slot = RS_TEX_BASE_COLOR;
    t1.path = "C:/no/such/texture.png";
    rs_scene::Texture t2;
    t2.slot = RS_TEX_ROUGHNESS;
    t2.path = "C:/no/such/rough.png";
    t2.amount = 0.5f;
    t2.flags = RS_TEXF_INVERT;
    t2.projection = RS_TEXPROJ_WORLD_BOX;
    t2.transform[0] = 2, t2.transform[5] = 2, t2.transform[10] = 1;
    t2.box_blend = 0.25f;
    m2.textures = {t1, t2};
    s.materials = {m1, m2};

    s.meshes = {box_mesh(10, -10, -10, -0.1f, 10, 10, 0, false), box_mesh(0x100000000ull, -1, -1, 0, 1, 1, 2, true)};

    rs_scene::Instance g;
    g.id = 1;
    g.desc = instance(10, 0, 0, 0, 1, 1, 1);
    rs_scene::Instance b;
    b.id = 0x200000000ull;
    b.desc = instance(0x100000000ull, 0.5, 0, 0, 2, 7, 2, 0.3);
    rs_scene::Instance hidden = b;
    hidden.id = 3;
    hidden.desc.visible = 0;
    hidden.desc.cast_shadows = 0;
    hidden.desc.object_index = 3;
    s.instances = {g, b, hidden};
    return s;
}

} // namespace

TEST_CASE("scene file: round trip of every record type") {
    const auto path = temp_file("roundtrip.rsscene");
    const auto in = sample_scene();
    std::string err;
    REQUIRE_MESSAGE(rs_scene::save(path, in, err), err);

    rs_scene::Scene out;
    REQUIRE_MESSAGE(rs_scene::load(path, out, err), err);
    REQUIRE(out.has_camera);
    CHECK(out.camera.desc.eye[0] == 6);
    CHECK(out.camera.desc.lens_shift[0] == 0.05);
    CHECK(out.camera.desc.fov_y_deg == 40);
    CHECK(out.camera.frustum_aspect == doctest::Approx(4.0 / 3.0));
    REQUIRE(out.has_environment);
    CHECK(out.environment.desc.kind == RS_ENV_SUN_SKY);
    CHECK(out.environment.desc.sun_direction[1] == -0.6);
    CHECK(out.environment.desc.ground_mode == 1);
    CHECK(out.environment.desc.hdri_rotation_deg == 30);
    CHECK(out.environment.hdri_path == in.environment.hdri_path);
    REQUIRE(out.environment.lights.size() == 2);
    CHECK(out.environment.lights[1].kind == 2);
    CHECK(out.environment.lights[1].u[0] == 1);
    CHECK(out.environment.lights[1].cast_shadows == 0);
    CHECK(out.environment.lights[0].power == 200);
    REQUIRE(out.layers.size() == 2);
    CHECK(out.layers[1].id == 7);
    CHECK(out.layers[1].desc.flags == 1);
    CHECK(out.layers[1].full_path == in.layers[1].full_path);
    REQUIRE(out.materials.size() == 2);
    CHECK(out.materials[1].name == "Painted metal");
    CHECK(out.materials[1].desc.metallic == 0.5f);
    CHECK(out.materials[1].desc.clearcoat == 0.5f);
    CHECK(out.materials[1].desc.subsurface_color[1] == 0.25f);
    CHECK(out.materials[1].desc.displacement_method == RS_DISPLACE_TRUE);
    REQUIRE(out.materials[1].textures.size() == 2);
    CHECK(out.materials[1].textures[1].path == "C:/no/such/rough.png");
    CHECK(out.materials[1].textures[1].projection == RS_TEXPROJ_WORLD_BOX);
    CHECK(out.materials[1].textures[1].transform[5] == 2);
    CHECK(out.materials[1].textures[1].box_blend == 0.25f);
    REQUIRE(out.meshes.size() == 2);
    CHECK(out.meshes[0].normals.empty());
    CHECK(out.meshes[0].uvs.empty());
    CHECK(out.meshes[1].id == 0x100000000ull);
    CHECK(out.meshes[1].positions == in.meshes[1].positions);
    CHECK(out.meshes[1].normals == in.meshes[1].normals);
    CHECK(out.meshes[1].uvs == in.meshes[1].uvs);
    CHECK(out.meshes[1].indices == in.meshes[1].indices);
    REQUIRE(out.instances.size() == 3);
    CHECK(out.instances[1].id == 0x200000000ull);
    CHECK(out.instances[1].desc.transform[3] == 0.5);
    CHECK(out.instances[1].desc.layer_id == 7);
    CHECK(out.instances[2].desc.visible == 0);

    const auto c = rs_scene::count(out);
    CHECK(c.meshes == 2);
    CHECK(c.triangles == 24);
    CHECK(c.instanced_triangles == 36);
    CHECK(c.instances == 3);
    CHECK(c.materials == 2);
    CHECK(c.textures == 2);
    CHECK(c.layers == 2);
    CHECK(c.lights == 2);
    double lo[3], hi[3];
    REQUIRE(rs_scene::bounds(out, lo, hi));
    CHECK(lo[0] == doctest::Approx(-10));
    CHECK(hi[2] == doctest::Approx(2));
    std::filesystem::remove(path);
}

TEST_CASE("scene file: staged into a reference session and rendered") {
    const auto path = temp_file("render.rsscene");
    std::string err;
    REQUIRE_MESSAGE(rs_scene::save(path, sample_scene(), err), err);

    rs_session* s = make_session(2);
    REQUIRE(s);
    rs_scene::Counts counts;
    REQUIRE_MESSAGE(rs_scene::read_scene(s, path, &counts, err), err);
    CHECK(counts.meshes == 2);
    CHECK(counts.instances == 3);
    CHECK(s->meshes.size() == 2);
    CHECK(s->instances.size() == 3);
    CHECK(s->layers.size() == 2);
    REQUIRE(s->materials.size() == 2);
    CHECK(s->materials.at(2).textures.size() == 2);
    CHECK(s->materials.at(2).textures[1].slot == RS_TEX_ROUGHNESS);
    CHECK(s->instances.at(0x200000000ull).layer_id == 7);
    CHECK_FALSE(s->instances.at(3).visible);
    CHECK(s->environment.lights.size() == 2);
    CHECK(s->camera.lens_shift[0] == 0.05);

    FrameWaiter w;
    w.attach(s);
    REQUIRE(rs_scene_commit(s, 5) == RS_OK);
    auto rset = settings(48, 36, RS_MODE_PHOTO, 2);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    REQUIRE(w.wait_converged(5));
    rs_render_cancel(s);
    rs_render_status st{};
    st.struct_size = sizeof st;
    REQUIRE(rs_render_get_status(s, &st) == RS_OK);
    CHECK(st.failed == 0);

    std::vector<uint8_t> px(48 * 36 * 4);
    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    REQUIRE(rs_frame_read_display_into(s, px.data(), 48 * 4, 48, 36, &fi) == RS_OK);
    CHECK(fi.width == 48);
    CHECK(fi.height == 36);
    // The object-id pass sees the ground (1) and the box (2), never the hidden instance (3).
    std::vector<float> ids(48 * 36);
    uint32_t ch = 0;
    if (rs_frame_read_pass_into(s, RS_PASS_OBJECT_ID, ids.data(), 48 * 4, 48, 36, &ch, &fi) == RS_OK) {
        bool ground = false, box = false, hidden = false;
        for (float v : ids) ground |= v == 1, box |= v == 2, hidden |= v == 3;
        CHECK(ground);
        CHECK(box);
        CHECK_FALSE(hidden);
    }
    rs_set_frame_callback(s, nullptr, nullptr);
    rs_session_destroy(s);
    std::filesystem::remove(path);
}

TEST_CASE("scene file: wrong magic, version, flags, truncation and trailing bytes are errors") {
    const auto path = temp_file("bad.rsscene");
    std::string err;
    REQUIRE(rs_scene::save(path, sample_scene(), err));
    std::vector<char> good;
    {
        std::ifstream f(path, std::ios::binary);
        good.assign(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
    }
    REQUIRE(good.size() > 100);
    auto write = [&](const std::vector<char>& bytes) {
        std::ofstream f(path, std::ios::binary | std::ios::trunc);
        f.write(bytes.data(), std::streamsize(bytes.size()));
    };
    rs_scene::Scene out;

    auto bad = good;
    bad[0] = 'X';
    write(bad);
    CHECK_FALSE(rs_scene::load(path, out, err));
    CHECK(err.find("magic") != std::string::npos);

    bad = good;
    bad[8] = 2; // version 2
    write(bad);
    CHECK_FALSE(rs_scene::load(path, out, err));
    CHECK(err.find("version 2") != std::string::npos);

    bad = good;
    bad[12] = 1; // flags
    write(bad);
    CHECK_FALSE(rs_scene::load(path, out, err));
    CHECK(err.find("flags") != std::string::npos);

    // Every proper prefix is rejected as truncated (or too short to be a scene file).
    for (size_t n : {size_t(0), size_t(5), size_t(12), size_t(20), size_t(100), good.size() / 2, good.size() - 1}) {
        write(std::vector<char>(good.begin(), good.begin() + std::ptrdiff_t(n)));
        CHECK_FALSE(rs_scene::load(path, out, err));
        CHECK((err.find("truncated") != std::string::npos || err.find("too short") != std::string::npos));
    }
    write(std::vector<char>(good.begin(), good.end() - 4));
    CHECK_FALSE(rs_scene::load(path, out, err));
    CHECK(err.find("truncated (file ends early in instances)") != std::string::npos); // caught by the count check

    bad = good;
    bad.push_back(0);
    write(bad);
    CHECK_FALSE(rs_scene::load(path, out, err));
    CHECK(err.find("unexpected bytes") != std::string::npos);

    // A huge count does not allocate: it is caught as truncation. Use an empty
    // scene so the layer count sits at a known offset.
    {
        rs_scene::Scene empty;
        REQUIRE(rs_scene::save(path, empty, err));
        std::ifstream f(path, std::ios::binary);
        bad.assign(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
        f.close();
        // header 16, camera present 4, environment present 4, then the layer count.
        REQUIRE(bad.size() == 16 + 4 + 4 + 4 * 4);
        bad[24] = bad[25] = bad[26] = static_cast<char>(-1), bad[27] = 0x7F;
        write(bad);
        CHECK_FALSE(rs_scene::load(path, out, err));
        CHECK(err.find("truncated") != std::string::npos);
    }

    CHECK_FALSE(rs_scene::load(temp_file("does-not-exist.rsscene"), out, err));
    CHECK(err.find("cannot open") != std::string::npos);
    std::filesystem::remove(path);
}
