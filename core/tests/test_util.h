#pragma once

#include "test_scene.h"

#include "session.h"

#include <chrono>
#include <condition_variable>
#include <mutex>

namespace rs_test {

// Collects frame callbacks so tests can wait for a converged frame.
struct FrameWaiter {
    std::mutex m;
    std::condition_variable cv;
    rs_frame_info last{};
    uint32_t frames = 0;

    static void RS_CALL callback(void* user, const rs_frame_info* info) {
        auto* w = static_cast<FrameWaiter*>(user);
        std::lock_guard<std::mutex> lock(w->m);
        w->last = *info;
        ++w->frames;
        w->cv.notify_all();
    }
    void attach(rs_session* s) { rs_set_frame_callback(s, &FrameWaiter::callback, this); }
    void reset() {
        std::lock_guard<std::mutex> lock(m);
        frames = 0;
        last = {};
    }
    // Waits until pred(last) holds. Returns false on timeout.
    template <class Pred>
    bool wait(Pred pred, int timeout_ms = 20000) {
        std::unique_lock<std::mutex> lock(m);
        return cv.wait_for(lock, std::chrono::milliseconds(timeout_ms), [&] { return frames > 0 && pred(last); });
    }
    bool wait_converged(uint64_t revision, int timeout_ms = 20000) {
        return wait([&](const rs_frame_info& f) { return f.converged && f.scene_revision == revision; }, timeout_ms);
    }
};

inline rs_session* make_session(uint32_t threads = 0) {
    rs_session_desc d{};
    d.struct_size = sizeof d;
    d.backend = RS_BACKEND_REFERENCE;
    d.threads = threads;
    rs_session* s = nullptr;
    return rs_session_create(&d, &s) == RS_OK ? s : nullptr;
}

// One 2x2x2 box on a ground plane, camera looking at it, sun + sky.
inline void box_scene(rs_session* s) {
    MeshData ground;
    ground.add_box(-10, -10, -0.1f, 10, 10, 0);
    MeshData box;
    box.add_box(-1, -1, 0, 1, 1, 2);
    auto gd = ground.desc(), bd = box.desc();
    rs_mesh_set(s, 1, &gd);
    rs_mesh_set(s, 2, &bd);
    auto m = material(0.7f, 0.3f, 0.2f);
    rs_material_set(s, 1, &m);
    auto l = layer(0.2f, 0.5f, 0.9f);
    rs_layer_set(s, 1, &l);
    auto g = instance(1, 0, 0, 0, 0, 1, 1);
    auto b = instance(2, 0, 0, 0, 1, 1, 2);
    rs_instance_set(s, 1, &g);
    rs_instance_set(s, 2, &b);
    auto cam = perspective({6, -8, 5}, {0, 0, 1}, 40);
    rs_camera_set(s, &cam);
    auto env = sun_sky();
    rs_environment_set(s, &env);
}

} // namespace rs_test
