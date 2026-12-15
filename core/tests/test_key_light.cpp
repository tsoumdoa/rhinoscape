#include <doctest/doctest.h>

#include "key_light.h"

#include <cmath>

namespace {

// A closed box room, 10 x 10 x 3 m, floor at z = 0, centred on the origin.
rs::SceneSnapshot room_scene() {
    rs::SceneSnapshot s;
    auto mesh = std::make_shared<rs::Mesh>();
    mesh->positions = {-5, -5, 0, 5, -5, 0, 5, 5, 0, -5, 5, 0, -5, -5, 3, 5, -5, 3, 5, 5, 3, -5, 5, 3};
    mesh->indices = {0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4,
                     1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7};
    s.meshes[1] = mesh;
    s.instances[1].mesh_id = 1;
    s.instances[1].transform = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
    s.environment.kind = RS_ENV_SUN_SKY;
    s.environment.sun_direction = {0.3, -0.5, 0.8};
    return s;
}

bool inside_room(const std::array<double, 3>& p) {
    return std::abs(p[0]) < 5 && std::abs(p[1]) < 5 && p[2] > 0 && p[2] < 3;
}

} // namespace

TEST_CASE("key light: the camera light is a point inside the room indoors and distant outdoors") {
    rs::SceneSnapshot s = room_scene();
    s.camera.eye = {1, -3, 1.6};
    s.camera.target = {1, 4, 1.4};
    const auto in = rs::keylight::key_light(s, RS_TOON_LIGHT_CAMERA);
    REQUIRE(in.point);
    CHECK(inside_room(in.position));
    // Behind, left of and above the viewer.
    CHECK(in.position[1] < s.camera.eye[1]);
    CHECK(in.position[0] < s.camera.eye[0]);
    CHECK(in.position[2] > s.camera.eye[2]);
    // The direction alone (Sketch) never searches.
    CHECK_FALSE(rs::keylight::key_light(s, RS_TOON_LIGHT_CAMERA, false).point);

    // Outside, nothing above the viewer: a distant light over the shoulder.
    s.camera.eye = {0, -40, 1.6};
    s.camera.target = {0, 0, 1.5};
    const auto out = rs::keylight::key_light(s, RS_TOON_LIGHT_CAMERA);
    CHECK_FALSE(out.point);
    CHECK(out.direction[1] < 0);  // behind the viewer
    CHECK(out.direction[0] < 0);  // to the left
    CHECK(out.direction[2] > 0.4); // about 32 degrees up

    // Parallel views always use the distant light.
    s.camera.eye = {1, -3, 1.6};
    s.camera.target = {1, 4, 1.4};
    s.camera.projection = RS_PROJ_PARALLEL;
    CHECK_FALSE(rs::keylight::key_light(s, RS_TOON_LIGHT_CAMERA).point);
}

TEST_CASE("key light: the sun is used above about 10 degrees, else the camera light") {
    rs::SceneSnapshot s = room_scene();
    s.camera.eye = {0, -40, 1.6};
    s.camera.target = {0, 0, 1.5};
    auto k = rs::keylight::key_light(s, RS_TOON_LIGHT_SUN);
    CHECK_FALSE(k.point);
    CHECK(k.direction[2] == doctest::Approx(0.8 / std::sqrt(0.98)));
    s.environment.sun_direction = {0.0, -1.0, 0.1}; // under 10 degrees
    k = rs::keylight::key_light(s, RS_TOON_LIGHT_SUN);
    const auto cam = rs::keylight::key_light(s, RS_TOON_LIGHT_CAMERA);
    CHECK(k.direction == cam.direction);
}

TEST_CASE("toon tones: light, slightly cool shade up to the surface colour") {
    for (uint32_t bands = 2; bands <= 5; ++bands) {
        CAPTURE(bands);
        const auto top = rs::toon::level(bands, bands - 1);
        CHECK(top == std::array<float, 3>{1, 1, 1});
        const auto shade = rs::toon::level(bands, 0);
        const double l = 0.2126 * shade[0] + 0.7152 * shade[1] + 0.0722 * shade[2];
        CHECK(l > 0.55);
        CHECK(l < 0.62);
        CHECK(shade[2] > shade[0]); // cool
        for (uint32_t k = 1; k < bands; ++k) {
            const auto a = rs::toon::level(bands, k - 1), b = rs::toon::level(bands, k);
            for (int c = 0; c < 3; ++c) CHECK(b[c] > a[c]); // each band lighter in every channel
            CHECK(rs::toon::threshold(bands, k) > (k > 1 ? rs::toon::threshold(bands, k - 1) : -1.f));
        }
    }
}
