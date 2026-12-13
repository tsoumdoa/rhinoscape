#include "session.h"

#include "look/look.h"
#include "look/diagram.h"

#include <algorithm>
#include <cstring>

namespace rs {
rs_look_desc default_look() {
    rs_look_desc l{};
    l.struct_size = sizeof(rs_look_desc);
    l.view = RS_VIEW_AGX;
    l.auto_exposure = 1;
    l.exposure_ev = 0;
    l.white_balance_k = 6500;
    l.contrast = 1;
    l.saturation = 1;
    l.grain = 0;
    l.vignette = 0;
    l.line_weight = 1;
    return l;
}
} // namespace rs

std::shared_ptr<const rs::SceneSnapshot> rs_session::make_snapshot(uint64_t revision) {
    auto snap = std::make_shared<rs::SceneSnapshot>();
    snap->revision = revision;
    snap->meshes = meshes; // shared_ptr copies: unchanged meshes are shared
    snap->instances = instances;
    snap->materials = materials;
    snap->layers = layers;
    snap->camera = camera;
    snap->environment = environment;
    const bool full = dirty_full_reset || !committed;
    snap->full_reset = full;
    snap->geometry_changed = full || dirty_geometry;
    snap->materials_changed = full || dirty_materials;
    snap->camera_changed = full || dirty_camera;
    snap->environment_changed = full || dirty_environment;
    dirty_geometry = dirty_materials = dirty_camera = dirty_environment = dirty_full_reset = false;
    return snap;
}

void rs_session::stop_render() {
    if (backend) backend->cancel();
}

void rs_session::restart_render(clock::time_point t0) {
    backend->cancel();
    if (!committed) {
        // Rendering before any commit renders the (empty) staged defaults.
        committed = make_snapshot(0);
    }
    backend->set_scene(committed);
    backend->set_settings(settings);
    render_revision.store(committed->revision);
    render_t0_ns.store(std::chrono::duration_cast<std::chrono::nanoseconds>(t0.time_since_epoch()).count());
    // The previous frame remains readable during a restart. Project its
    // linework with the camera and geometry that produced that frame.
    backend->start([this, scene = settings.mode == RS_MODE_LINE ? committed : nullptr]
                   (rs::FrameBuffers& fb, bool reusable) { on_frame(fb, reusable, scene); });
}

void rs_session::on_frame(rs::FrameBuffers& fb, bool reusable, const std::shared_ptr<const rs::SceneSnapshot>& scene) {
    std::lock_guard<std::mutex> cb_lock(callback_mutex);
    rs_frame_callback cb;
    void* user;
    rs_frame_info info{};
    rs::FrameBuffers* incoming = &spare;
    if (reusable) {
        // Zero-copy handoff: adjust in-place and swap directly with `frame`,
        // returning the old frame buffers to the backend for reuse. The staging
        // copy is not needed on this path; drop any allocation left from an
        // earlier copying frame instead of holding a full spare framebuffer.
        incoming = &fb;
        spare = rs::FrameBuffers{}; // frees nothing once already empty
    } else {
        // Fill the spare buffers first (may throw on allocation; nothing published
        // yet), then publish dimensions, pixels and metadata together under the lock.
        spare.width = fb.width;
        spare.height = fb.height;
        spare.samples = fb.samples;
        spare.denoised = fb.denoised;
        spare.color.assign(fb.color.begin(), fb.color.end());
        spare.albedo.assign(fb.albedo.begin(), fb.albedo.end());
        spare.normal.assign(fb.normal.begin(), fb.normal.end());
        spare.depth.assign(fb.depth.begin(), fb.depth.end());
        spare.ao.assign(fb.ao.begin(), fb.ao.end());
        spare.object_id.assign(fb.object_id.begin(), fb.object_id.end());
    }
    if (!settings.shadows) std::fill(incoming->ao.begin(), incoming->ao.end(), 1.f);
    if (settings.transparent && incoming->albedo.size() == incoming->color.size())
        for (size_t i = 3; i < incoming->albedo.size(); i += 4) incoming->albedo[i] = incoming->color[i];
    {
        std::lock_guard<std::mutex> lock(frame_mutex);
        std::swap(frame, *incoming); // no-throw; the old frame becomes next time's spare / backend buffer
        frame_mode = settings.mode;
        line_scene = scene;
        frame_info.struct_size = sizeof(rs_frame_info);
        frame_info.width = frame.width;
        frame_info.height = frame.height;
        frame_info.samples = frame.samples;
        frame_info.denoised = frame.denoised ? 1 : 0;
        frame_info.converged = (settings.max_samples > 0 && frame.samples >= settings.max_samples) ? 1 : 0;
        frame_info.scene_revision = render_revision.load();
        const int64_t now = std::chrono::duration_cast<std::chrono::nanoseconds>(clock::now().time_since_epoch()).count();
        frame_info.elapsed_ms = double(now - render_t0_ns.load()) * 1e-6;
        have_frame = true;
        display_valid = false;
        cb = callback;
        user = callback_user;
        info = frame_info;
    }
    if (cb) cb(user, &info);
}

void rs_session::ensure_display_locked() {
    if (display_valid || !have_frame) return;
    const size_t bytes = size_t(frame.width) * frame.height * 4;
    display.resize(bytes);
    // Line has an unoccluded layer-colour pass. Apply bounded, filtered
    // contact shading to it instead of crushing back-facing surfaces to black.
    const auto& source = line_scene && frame.albedo.size() == frame.color.size() ? frame.albedo : frame.color;
    // Haze and glare are lighting effects: never on Line's unlit layer colours.
    rs_look_desc lk = look;
    if (frame_mode == RS_MODE_LINE) lk.haze = lk.glare = 0;
    const float* depth = frame.depth.size() >= size_t(frame.width) * frame.height ? frame.depth.data() : nullptr;
    if (source.size() >= size_t(frame.width) * frame.height * 4)
        rs::look::apply(source.data(), frame.width, frame.height, lk, display.data(), size_t(frame.width) * 4, 0, true,
                        depth);
    else
        std::memset(display.data(), 0, bytes);
    if (frame_mode == RS_MODE_LINE && line_scene) rs::diagram::line(*line_scene, frame, display, lk.line_weight);
    if (frame_mode == RS_MODE_CLAY) rs::diagram::clay(frame, display);
    if (frame_mode == RS_MODE_PAPER) rs::diagram::paper(frame, display);
    if (frame_mode == RS_MODE_MUTED) rs::diagram::muted(display);
    display_valid = true;
}
