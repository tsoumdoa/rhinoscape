// Internal session state behind the opaque rs_session handle. Not part of the
// ABI; tests include it to inspect committed snapshots and change flags.
#pragma once

#include "backend.h"

#include <atomic>
#include <chrono>
#include <mutex>

namespace rs::diagram { struct StrokeSet; }

struct rs_session {
    using clock = std::chrono::steady_clock;

    std::unique_ptr<rs::Backend> backend;

    // ---- staged scene (API thread only; calls are serialised by the caller)
    rs::SharedMap<uint64_t, std::shared_ptr<const rs::Mesh>> meshes;
    rs::SharedMap<uint64_t, rs::Instance> instances;
    rs::SharedMap<uint32_t, rs::Material> materials;
    rs::SharedMap<uint32_t, rs::Layer> layers;
    rs::Camera camera;
    rs::Environment environment;
    bool dirty_geometry = true, dirty_materials = true, dirty_camera = true,
         dirty_environment = true, dirty_full_reset = true;

    // ---- committed
    std::shared_ptr<const rs::SceneSnapshot> committed; // null until first commit
    clock::time_point commit_time = clock::now();

    // ---- render state (API thread)
    rs::RenderSettings settings;
    bool render_active = false; // rs_render_start called and not cancelled

    // ---- frame state (shared with the render thread)
    std::mutex frame_mutex;
    std::mutex callback_mutex; // held while the user callback runs
    rs_frame_callback callback = nullptr;
    void* callback_user = nullptr;
    rs::FrameBuffers frame; // last linear frame
    rs::FrameBuffers spare; // render thread's staging copy (guarded by callback_mutex)
    rs_frame_info frame_info{};
    bool have_frame = false;
    rs_look_desc look{};
    std::vector<uint8_t> display; // cached look output, RGBA8 tightly packed
    bool display_valid = false;
    rs_mode frame_mode = RS_MODE_PHOTO;
    rs::RenderSettings frame_settings; // settings of the render that produced `frame`
    // Scene that produced `frame` (every mode), so a look change can redraw
    // outlines with the camera and geometry of that frame.
    std::shared_ptr<const rs::SceneSnapshot> line_scene;
    // Edge strokes of Sketch and Blueprint for (stroke_scene, frame size):
    // projected once per scene and size, reused by every progressive frame.
    std::shared_ptr<const rs::SceneSnapshot> stroke_scene;
    std::shared_ptr<const rs::diagram::StrokeSet> strokes;
    // Revision reported for frames of the running render. Updated by a commit
    // that changes nothing (no restart needed) as well as by restarts.
    std::atomic<uint64_t> render_revision{0};
    std::atomic<int64_t> render_t0_ns{0}; // steady_clock epoch ns of the (re)start

    // Builds the snapshot from staged state and clears the dirty flags.
    std::shared_ptr<const rs::SceneSnapshot> make_snapshot(uint64_t revision);
    bool any_dirty() const {
        return dirty_geometry || dirty_materials || dirty_camera || dirty_environment || dirty_full_reset;
    }
    void mark_all_dirty() {
        dirty_geometry = dirty_materials = dirty_camera = dirty_environment = dirty_full_reset = true;
    }

    // (Re)starts the backend on the committed scene with the current settings.
    void restart_render(clock::time_point t0);
    void stop_render(); // blocks until the backend stopped
    void on_frame(rs::FrameBuffers& fb, bool reusable, const std::shared_ptr<const rs::SceneSnapshot>& scene);
    // Requires frame_mutex held. Recomputes the cached display image if needed.
    void ensure_display_locked();
    bool strokes_match(uint32_t width, uint32_t height) const;
};

namespace rs {
rs_look_desc default_look();
}
