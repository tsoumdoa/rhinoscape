// Links rhinoscape_core.dll through the import library and uses only the
// exported C API: proves the DLL exports, struct layout and threading work.
#include <rhinoscape/core.h>

#include <chrono>
#include <cstdio>
#include <thread>
#include <vector>

#define EXPECT(cond)                                                     \
    do {                                                                 \
        if (!(cond)) {                                                   \
            std::fprintf(stderr, "FAILED: %s (line %d): %s\n", #cond,    \
                         __LINE__, rs_last_error());                     \
            return 1;                                                    \
        }                                                                \
    } while (0)

int main() {
    EXPECT(rs_api_version() == ((RS_API_VERSION_MAJOR << 16) | RS_API_VERSION_MINOR));
    rs_session_desc d{};
    d.struct_size = sizeof d;
    d.backend = RS_BACKEND_REFERENCE;
    rs_session* s = nullptr;
    EXPECT(rs_session_create(&d, &s) == RS_OK);

    const float pos[] = {-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0};
    const uint32_t idx[] = {0, 1, 2, 0, 2, 3};
    rs_mesh_desc m{};
    m.struct_size = sizeof m;
    m.positions = pos;
    m.vertex_count = 4;
    m.indices = idx;
    m.triangle_count = 2;
    EXPECT(rs_mesh_set(s, 1, &m) == RS_OK);
    rs_instance_desc inst{};
    inst.struct_size = sizeof inst;
    inst.mesh_id = 1;
    for (int i = 0; i < 16; ++i) inst.transform[i] = (i % 5 == 0) ? 1.0 : 0.0;
    inst.visible = 1;
    inst.cast_shadows = 1;
    EXPECT(rs_instance_set(s, 1, &inst) == RS_OK);
    rs_camera_desc c{};
    c.struct_size = sizeof c;
    c.projection = RS_PROJ_PERSPECTIVE;
    c.eye[1] = -4, c.eye[2] = 3;
    c.up[2] = 1;
    c.fov_y_deg = 50;
    c.near_clip = 0.01, c.far_clip = 1000;
    EXPECT(rs_camera_set(s, &c) == RS_OK);
    EXPECT(rs_scene_commit(s, 5) == RS_OK);
    rs_render_settings r{};
    r.struct_size = sizeof r;
    r.width = 32, r.height = 24;
    r.mode = RS_MODE_CLAY;
    r.max_samples = 4;
    EXPECT(rs_render_start(s, &r) == RS_OK);

    rs_frame_info fi{};
    fi.struct_size = sizeof fi;
    const auto t0 = std::chrono::steady_clock::now();
    for (;;) {
        rs_status st = rs_frame_read_display(s, nullptr, 0, &fi);
        if (st == RS_OK && fi.converged) break;
        EXPECT(st == RS_OK || st == RS_ERR_NOT_FOUND);
        EXPECT(std::chrono::steady_clock::now() - t0 < std::chrono::seconds(20));
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
    }
    std::vector<uint8_t> px(32 * 24 * 4);
    EXPECT(rs_frame_read_display(s, px.data(), 32 * 4, &fi) == RS_OK);
    EXPECT(fi.scene_revision == 5 && fi.samples == 4 && fi.width == 32);
    long sum = 0;
    for (uint8_t v : px) sum += v;
    EXPECT(sum > 0);
    std::vector<float> depth(32 * 24);
    uint32_t ch = 0;
    rs_frame_info pi{};
    pi.struct_size = sizeof pi;
    EXPECT(rs_frame_read_pass_into(s, RS_PASS_DEPTH, depth.data(), 32 * 4, 32, 24, &ch, &pi) == RS_OK);
    EXPECT(ch == 1 && pi.width == 32 && pi.scene_revision == 5);
    EXPECT(rs_render_cancel(s) == RS_OK);
    rs_session_destroy(s);
    std::printf("dll smoke OK\n");
    return 0;
}
