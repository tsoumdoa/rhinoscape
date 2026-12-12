// Material API (rs_material_set, API 0.5 fields and textures). Backend
// independent: inspects the staged scene through session.h.
#include <doctest/doctest.h>

#include "test_util.h"

#include <cstddef>
#include <limits>
#include <string>
#include <vector>

using namespace rs_test;

namespace {

rs_texture_desc texture(uint32_t slot, const char* path, float amount = 1, uint32_t flags = 0) {
    rs_texture_desc t{};
    t.struct_size = sizeof t;
    t.slot = slot;
    t.path = path;
    t.amount = amount;
    t.flags = flags;
    return t;
}

} // namespace

TEST_CASE("materials: API 0.4 callers with the shorter struct still work") {
    rs_session* s = make_session(1);
    REQUIRE(s);
    rs_material_desc m = material(0.2f, 0.4f, 0.6f, 0.3f);
    m.specular_tint = 0.7f; // must be ignored: not covered by struct_size
    m.struct_size = uint32_t(offsetof(rs_material_desc, specular_tint));
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    const rs::Material& got = s->materials.at(1);
    CHECK(got.base_color[1] == doctest::Approx(0.4f));
    CHECK(got.roughness == doctest::Approx(0.3f));
    CHECK(got.specular_tint == 0.0f);
    CHECK(got.textures.empty());

    m.struct_size = uint32_t(offsetof(rs_material_desc, base_color_texture)); // older than 0.4
    CHECK(rs_material_set(s, 2, &m) == RS_ERR_INVALID_ARG);
    CHECK(rs_material_set(s, 2, nullptr) == RS_ERR_INVALID_ARG);
    rs_session_destroy(s);
}

TEST_CASE("materials: 0.5 scalars are clamped and stored") {
    rs_session* s = make_session(1);
    REQUIRE(s);
    rs_material_desc m = material(0.8f, 0.8f, 0.8f);
    m.specular_tint = 2;
    m.anisotropic = 0.5f;
    m.anisotropic_rotation = 1.25f; // wraps to 0.25
    m.sheen = 0.6f;
    m.sheen_tint = -1;
    m.clearcoat = 1;
    m.clearcoat_roughness = 0.1f;
    m.subsurface = 0.3f;
    m.subsurface_color[0] = 0.9f, m.subsurface_color[1] = 0.5f, m.subsurface_color[2] = 0.4f;
    m.subsurface_radius = 0; // default 1 cm
    m.displacement_scale = 0.02f;
    m.displacement_midlevel = 0.5f;
    m.displacement_method = 7; // unknown: bump
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    const rs::Material& got = s->materials.at(1);
    CHECK(got.specular_tint == 1.0f);
    CHECK(got.anisotropic == doctest::Approx(0.5f));
    CHECK(got.anisotropic_rotation == doctest::Approx(0.25f));
    CHECK(got.sheen == doctest::Approx(0.6f));
    CHECK(got.sheen_tint == 0.0f);
    CHECK(got.clearcoat == 1.0f);
    CHECK(got.clearcoat_roughness == doctest::Approx(0.1f));
    CHECK(got.subsurface == doctest::Approx(0.3f));
    CHECK(got.subsurface_color[0] == doctest::Approx(0.9f));
    CHECK(got.subsurface_radius == doctest::Approx(0.01f));
    CHECK(got.displacement_scale == doctest::Approx(0.02f));
    CHECK(got.displacement_midlevel == doctest::Approx(0.5f));
    CHECK(got.displacement_method == uint32_t(RS_DISPLACE_BUMP));

    m.sheen = std::numeric_limits<float>::quiet_NaN();
    CHECK(rs_material_set(s, 2, &m) == RS_ERR_INVALID_ARG);
    CHECK(s->materials.count(2) == 0);
    rs_session_destroy(s);
}

TEST_CASE("materials: textures are copied, validated and compared by value") {
    rs_session* s = make_session(1);
    REQUIRE(s);
    std::string path = "C:/tex/oak.png";
    std::vector<rs_texture_desc> tex = {
        texture(RS_TEX_BASE_COLOR, path.c_str(), 0.75f),
        texture(RS_TEX_BUMP, "C:/tex/oak_n.png", 0.4f, RS_TEXF_NORMAL_MAP | RS_TEXF_NORMAL_DIRECTX),
        texture(RS_TEX_ROUGHNESS, "", 1),            // no image: skipped
        texture(RS_TEX_SLOT_COUNT + 3, "x.png", 1),  // slot from a newer caller: skipped
        texture(RS_TEX_ALPHA, path.c_str(), 1, RS_TEXF_ALPHA_CHANNEL),
    };
    tex[0].projection = RS_TEXPROJ_WORLD_BOX;
    tex[0].box_blend = 3; // clamped
    tex[0].transform[0] = 2, tex[0].transform[5] = 2, tex[0].transform[10] = 1, tex[0].transform[3] = 0.5f;
    tex[1].projection = 99; // unknown: uv
    rs_material_desc m = material(0.5f, 0.5f, 0.5f);
    m.texture_count = uint32_t(tex.size());
    m.textures = tex.data();
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    path = "changed"; // the API copied the string
    tex.clear();
    const rs::Material& got = s->materials.at(1);
    REQUIRE(got.textures.size() == 3);
    CHECK(got.textures[0].slot == uint32_t(RS_TEX_BASE_COLOR));
    CHECK(got.textures[0].path == "C:/tex/oak.png");
    CHECK(got.textures[0].amount == doctest::Approx(0.75f));
    CHECK(got.textures[0].projection == uint32_t(RS_TEXPROJ_WORLD_BOX));
    CHECK(got.textures[0].box_blend == 1.0f);
    CHECK(got.textures[0].transform[0] == 2.0f);
    CHECK(got.textures[0].transform[3] == 0.5f);
    CHECK(got.textures[1].flags == (RS_TEXF_NORMAL_MAP | RS_TEXF_NORMAL_DIRECTX));
    CHECK(got.textures[1].projection == uint32_t(RS_TEXPROJ_UV));
    // All-zero transform means identity.
    CHECK(got.textures[1].transform == std::array<float, 12>{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0});
    CHECK(got.textures[2].slot == uint32_t(RS_TEX_ALPHA));

    // Setting an equal material is not a change.
    REQUIRE(rs_scene_commit(s, 1) == RS_OK);
    CHECK_FALSE(s->dirty_materials);
    std::vector<rs_texture_desc> same = {texture(RS_TEX_BASE_COLOR, "C:/tex/oak.png", 0.75f),
                                         texture(RS_TEX_BUMP, "C:/tex/oak_n.png", 0.4f,
                                                 RS_TEXF_NORMAL_MAP | RS_TEXF_NORMAL_DIRECTX),
                                         texture(RS_TEX_ALPHA, "C:/tex/oak.png", 1, RS_TEXF_ALPHA_CHANNEL)};
    same[0].projection = RS_TEXPROJ_WORLD_BOX;
    same[0].box_blend = 1;
    same[0].transform[0] = 2, same[0].transform[5] = 2, same[0].transform[10] = 1, same[0].transform[3] = 0.5f;
    m.texture_count = uint32_t(same.size());
    m.textures = same.data();
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    CHECK_FALSE(s->dirty_materials);
    same[1].amount = 0.5f;
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    CHECK(s->dirty_materials);
    rs_session_destroy(s);
}

TEST_CASE("materials: base_color_texture is folded into the texture list") {
    rs_session* s = make_session(1);
    REQUIRE(s);
    rs_material_desc m = material(0.5f, 0.5f, 0.5f);
    m.base_color_texture = "C:/tex/brick.jpg";
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK);
    REQUIRE(s->materials.at(1).textures.size() == 1);
    CHECK(s->materials.at(1).textures[0].slot == uint32_t(RS_TEX_BASE_COLOR));
    CHECK(s->materials.at(1).textures[0].path == "C:/tex/brick.jpg");
    CHECK(s->materials.at(1).textures[0].amount == 1.0f);

    // An explicit base colour texture wins.
    rs_texture_desc t = texture(RS_TEX_BASE_COLOR, "C:/tex/oak.png", 0.5f);
    m.texture_count = 1;
    m.textures = &t;
    REQUIRE(rs_material_set(s, 2, &m) == RS_OK);
    REQUIRE(s->materials.at(2).textures.size() == 1);
    CHECK(s->materials.at(2).textures[0].path == "C:/tex/oak.png");
    rs_session_destroy(s);
}

TEST_CASE("materials: malformed texture arrays are rejected") {
    rs_session* s = make_session(1);
    REQUIRE(s);
    rs_material_desc m = material(0.5f, 0.5f, 0.5f);
    std::vector<rs_texture_desc> tex(65, texture(RS_TEX_BASE_COLOR, "a.png"));
    m.textures = tex.data();
    m.texture_count = 65;
    CHECK(rs_material_set(s, 1, &m) == RS_ERR_INVALID_ARG);
    m.texture_count = 2;
    m.textures = nullptr;
    CHECK(rs_material_set(s, 1, &m) == RS_ERR_INVALID_ARG);
    m.textures = tex.data();
    tex[0].struct_size = 8; // too small
    CHECK(rs_material_set(s, 1, &m) == RS_ERR_INVALID_ARG);
    tex[0].struct_size = sizeof(rs_texture_desc);
    tex[1].struct_size = sizeof(rs_texture_desc) + 8; // inconsistent stride
    CHECK(rs_material_set(s, 1, &m) == RS_ERR_INVALID_ARG);
    tex[1].struct_size = sizeof(rs_texture_desc);
    tex[1].transform[4] = std::numeric_limits<float>::infinity();
    CHECK(rs_material_set(s, 1, &m) == RS_ERR_INVALID_ARG);
    CHECK(s->materials.count(1) == 0);
    tex[1].transform[4] = 0;
    CHECK(rs_material_set(s, 1, &m) == RS_OK);

    // A larger stride from a newer caller: extra bytes per record are ignored.
    struct Bigger {
        rs_texture_desc t;
        float future[4];
    };
    std::vector<Bigger> big(2);
    for (auto& b : big) {
        b.t = texture(RS_TEX_ROUGHNESS, "r.png", 0.5f);
        b.t.struct_size = sizeof(Bigger);
    }
    big[1].t.slot = RS_TEX_METALLIC;
    m.textures = &big[0].t;
    m.texture_count = 2;
    REQUIRE(rs_material_set(s, 3, &m) == RS_OK);
    REQUIRE(s->materials.at(3).textures.size() == 2);
    CHECK(s->materials.at(3).textures[1].slot == uint32_t(RS_TEX_METALLIC));
    rs_session_destroy(s);
}

TEST_CASE("materials: textured materials render with the reference backend") {
    // The reference tracer ignores textures; the scene must still render.
    rs_session* s = make_session(2);
    REQUIRE(s);
    FrameWaiter w;
    w.attach(s);
    box_scene(s);
    rs_texture_desc t = texture(RS_TEX_BASE_COLOR, "does-not-exist.png");
    rs_material_desc m = material(0.7f, 0.3f, 0.2f);
    m.clearcoat = 1;
    m.texture_count = 1;
    m.textures = &t;
    REQUIRE(rs_material_set(s, 1, &m) == RS_OK); // the box's material
    REQUIRE(rs_scene_commit(s, 3) == RS_OK);
    auto rset = settings(32, 24, RS_MODE_PHOTO, 2);
    REQUIRE(rs_render_start(s, &rset) == RS_OK);
    CHECK(w.wait_converged(3));
    rs_render_cancel(s);
    rs_session_destroy(s);
}
