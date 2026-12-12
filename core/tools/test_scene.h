// Header-only helpers that build synthetic scenes through the public C API.
// Shared by rscore-cli and the tests.
#pragma once

#include <rhinoscape/core.h>

#include <array>
#include <cmath>
#include <vector>

namespace rs_test {

struct MeshData {
    std::vector<float> positions;
    std::vector<uint32_t> indices;

    // Axis-aligned box with flat faces (24 vertices so faces are not smoothed).
    void add_box(float x0, float y0, float z0, float x1, float y1, float z1) {
        const float c[8][3] = {{x0, y0, z0}, {x1, y0, z0}, {x1, y1, z0}, {x0, y1, z0},
                               {x0, y0, z1}, {x1, y0, z1}, {x1, y1, z1}, {x0, y1, z1}};
        const int faces[6][4] = {{0, 3, 2, 1}, {4, 5, 6, 7}, {0, 1, 5, 4}, {2, 3, 7, 6}, {1, 2, 6, 5}, {3, 0, 4, 7}};
        for (const auto& f : faces) {
            const uint32_t base = uint32_t(positions.size() / 3);
            for (int k = 0; k < 4; ++k) positions.insert(positions.end(), c[f[k]], c[f[k]] + 3);
            const uint32_t q[6] = {base, base + 1, base + 2, base, base + 2, base + 3};
            indices.insert(indices.end(), q, q + 6);
        }
    }
    rs_mesh_desc desc() const {
        rs_mesh_desc d{};
        d.struct_size = sizeof d;
        d.positions = positions.data();
        d.vertex_count = uint32_t(positions.size() / 3);
        d.indices = indices.data();
        d.triangle_count = uint32_t(indices.size() / 3);
        return d;
    }
};

// A small chair: seat, four legs, backrest with slats (about 0.45 x 0.45 x 0.9 m).
inline MeshData chair_mesh() {
    MeshData m;
    m.add_box(-0.22f, -0.22f, 0.42f, 0.22f, 0.22f, 0.46f); // seat
    const float l = 0.2f, t = 0.025f;
    m.add_box(-l, -l, 0, -l + 2 * t, -l + 2 * t, 0.42f);
    m.add_box(l - 2 * t, -l, 0, l, -l + 2 * t, 0.42f);
    m.add_box(-l, l - 2 * t, 0, -l + 2 * t, l, 0.42f);
    m.add_box(l - 2 * t, l - 2 * t, 0, l, l, 0.42f);
    m.add_box(-l, l - 2 * t, 0.46f, -l + 2 * t, l, 0.9f); // back posts
    m.add_box(l - 2 * t, l - 2 * t, 0.46f, l, l, 0.9f);
    for (int i = 0; i < 3; ++i) m.add_box(-l, l - 0.04f, 0.58f + 0.11f * i, l, l, 0.62f + 0.11f * i);
    return m;
}

inline void identity(double* m) {
    for (int i = 0; i < 16; ++i) m[i] = (i % 5 == 0) ? 1.0 : 0.0;
}

inline rs_instance_desc instance(uint64_t mesh, double tx, double ty, double tz, uint32_t mat, uint32_t layer,
                                 uint32_t object_index, double rot_z = 0) {
    rs_instance_desc d{};
    d.struct_size = sizeof d;
    d.mesh_id = mesh;
    identity(d.transform);
    const double c = std::cos(rot_z), s = std::sin(rot_z);
    d.transform[0] = c, d.transform[1] = -s, d.transform[4] = s, d.transform[5] = c;
    d.transform[3] = tx, d.transform[7] = ty, d.transform[11] = tz;
    d.material_id = mat;
    d.layer_id = layer;
    d.object_index = object_index;
    d.visible = 1;
    d.cast_shadows = 1;
    return d;
}

inline rs_material_desc material(float r, float g, float b, float rough = 0.6f, float metal = 0, float transmission = 0) {
    rs_material_desc m{};
    m.struct_size = sizeof m;
    m.base_color[0] = r, m.base_color[1] = g, m.base_color[2] = b;
    m.metallic = metal;
    m.roughness = rough;
    m.specular = 0.5f;
    m.transmission = transmission;
    m.ior = 1.5f;
    m.alpha = 1;
    return m;
}

inline rs_layer_desc layer(float r, float g, float b, int visible = 1) {
    rs_layer_desc l{};
    l.struct_size = sizeof l;
    l.color[0] = r, l.color[1] = g, l.color[2] = b;
    l.visible = visible;
    return l;
}

inline rs_camera_desc perspective(std::array<double, 3> eye, std::array<double, 3> target, double fov = 40) {
    rs_camera_desc c{};
    c.struct_size = sizeof c;
    c.projection = RS_PROJ_PERSPECTIVE;
    for (int i = 0; i < 3; ++i) c.eye[i] = eye[i], c.target[i] = target[i];
    c.up[2] = 1;
    c.fov_y_deg = fov;
    c.ortho_height = 10;
    c.near_clip = 0.01;
    c.far_clip = 1e5;
    return c;
}

inline rs_environment_desc sun_sky(double sx = 0.4, double sy = -0.6, double sz = 0.7) {
    rs_environment_desc e{};
    e.struct_size = sizeof e;
    e.kind = RS_ENV_SUN_SKY;
    e.sky_color[0] = e.sky_color[1] = e.sky_color[2] = 1;
    e.strength = 1;
    e.sun_direction[0] = sx, e.sun_direction[1] = sy, e.sun_direction[2] = sz;
    e.sun_strength = 3;
    e.sun_angle_deg = 0.5f;
    return e;
}

inline rs_render_settings settings(uint32_t w, uint32_t h, rs_mode mode, uint32_t samples) {
    rs_render_settings s{};
    s.struct_size = sizeof s;
    s.width = w, s.height = h;
    s.mode = mode;
    s.max_samples = samples;
    s.preview_scale = 1;
    s.ao_distance = 1;
    return s;
}

// Ground + a few boxes + grid_x * grid_y chairs (one shared mesh), sun + sky.
// Returns RS_OK or the first failing status.
inline rs_status build_test_scene(rs_session* s, uint32_t grid_x = 40, uint32_t grid_y = 50) {
    rs_status st;
    MeshData ground;
    ground.add_box(-60, -60, -0.1f, 60, 60, 0);
    MeshData box;
    box.add_box(-0.5f, -0.5f, 0, 0.5f, 0.5f, 1);
    MeshData chair = chair_mesh();
    auto gd = ground.desc(), bd = box.desc(), cd = chair.desc();
    if ((st = rs_mesh_set(s, 1, &gd)) != RS_OK) return st;
    if ((st = rs_mesh_set(s, 2, &bd)) != RS_OK) return st;
    if ((st = rs_mesh_set(s, 3, &cd)) != RS_OK) return st;

    auto m0 = material(0.6f, 0.6f, 0.58f, 0.9f);
    auto m1 = material(0.75f, 0.3f, 0.2f, 0.4f);
    auto m2 = material(0.2f, 0.4f, 0.7f, 0.2f, 0.0f);
    auto m3 = material(0.9f, 0.9f, 0.95f, 0.05f, 0.0f, 0.9f);
    auto m4 = material(0.55f, 0.4f, 0.25f, 0.7f);
    rs_material_desc mats[] = {m0, m1, m2, m3, m4};
    for (uint32_t i = 0; i < 5; ++i)
        if ((st = rs_material_set(s, i + 1, &mats[i])) != RS_OK) return st;
    auto l1 = layer(0.85f, 0.85f, 0.8f), l2 = layer(0.9f, 0.45f, 0.3f), l3 = layer(0.35f, 0.55f, 0.85f);
    rs_layer_set(s, 1, &l1);
    rs_layer_set(s, 2, &l2);
    rs_layer_set(s, 3, &l3);

    uint64_t id = 1;
    auto gi = instance(1, 0, 0, 0, 1, 1, 0);
    if ((st = rs_instance_set(s, id++, &gi)) != RS_OK) return st;
    const double boxes[4][5] = {{-6, 4, 3, 3, 2}, {-2.5, 6, 2, 2, 3}, {4, 5, 2.5, 4, 4}, {7, -2, 1.5, 1.5, 2}};
    for (int i = 0; i < 4; ++i) {
        auto bi = instance(2, boxes[i][0], boxes[i][1], 0, uint32_t(i % 3) + 2, 2, uint32_t(i + 1));
        bi.transform[0] = boxes[i][2], bi.transform[5] = boxes[i][3], bi.transform[10] = boxes[i][4];
        if ((st = rs_instance_set(s, id++, &bi)) != RS_OK) return st;
    }
    for (uint32_t y = 0; y < grid_y; ++y)
        for (uint32_t x = 0; x < grid_x; ++x) {
            auto ci = instance(3, -16.0 + x * 0.8, -12.0 - y * 0.8, 0, 5, 3, 100 + y * grid_x + x, (x + y) % 4 * 0.3);
            if ((st = rs_instance_set(s, id++, &ci)) != RS_OK) return st;
        }
    auto cam = perspective({30, -72, 17}, {-2, -22, 0}, 38);
    if ((st = rs_camera_set(s, &cam)) != RS_OK) return st;
    auto env = sun_sky(0.5, -0.4, 0.55);
    return rs_environment_set(s, &env);
}

} // namespace rs_test
