// Reference CPU backend: a compact progressive path tracer used for tests, CI
// and as the fallback when Cycles is not compiled in. Not the product renderer.
#pragma once

#include "backend.h"
#include "bvh.h"

#include <atomic>
#include <mutex>
#include <thread>

namespace rs::ref {

struct ReferenceStats {
    uint32_t mesh_bvh_count = 0;     // distinct mesh BVHs in the current scene
    uint32_t mesh_bvh_builds = 0;    // mesh BVHs built since the backend was created
    uint32_t instance_count = 0;     // instances in the top-level BVH
    uint64_t triangle_count = 0;     // unique triangles (sum over mesh BVHs)
    double scene_build_ms = 0;       // BLAS + TLAS + material tables, last start()
    double first_frame_ms = 0;       // start() to first published frame, last start()
    uint32_t samples = 0;            // samples finished in the last/current render
    double render_ms = 0;            // time spent tracing since start()
};

class ReferenceBackend final : public Backend {
public:
    explicit ReferenceBackend(const BackendCreateInfo& info);
    ~ReferenceBackend() override;

    rs_backend_kind kind() const override { return RS_BACKEND_REFERENCE; }
    rs_device_kind device() const override { return RS_DEVICE_CPU; }
    std::string device_name() const override;
    rs_denoiser_device denoiser() const override { return RS_DENOISE_OFF; }

    void set_scene(std::shared_ptr<const SceneSnapshot> scene) override;
    void set_settings(const RenderSettings& settings) override;
    void start(std::function<void(const FrameBuffers&)> on_frame) override;
    void cancel() override;

    ReferenceStats stats() const;
    bool running() const { return running_.load(); }

    struct World; // prepared scene (BVHs, materials); defined in the .cpp

private:
    void run(std::function<void(const FrameBuffers&)> on_frame);
    void prepare_world(std::shared_ptr<const SceneSnapshot> scene, bool geometry_dirty, bool materials_dirty);

    uint32_t threads_;
    mutable std::mutex mutex_; // guards pending_*, stats_
    std::shared_ptr<const SceneSnapshot> pending_scene_;
    RenderSettings pending_settings_;
    bool pending_geometry_dirty_ = true, pending_materials_dirty_ = true;
    ReferenceStats stats_;

    std::thread thread_;
    std::atomic<bool> cancel_{false};
    std::atomic<bool> running_{false};

    // Owned by the render thread (only touched while no render runs otherwise).
    std::unique_ptr<World> world_;
    std::unordered_map<const Mesh*, std::shared_ptr<MeshBvh>> blas_cache_;
};

// Returns the reference backend behind a session's Backend, or null.
inline ReferenceBackend* as_reference(Backend* b) { return dynamic_cast<ReferenceBackend*>(b); }

} // namespace rs::ref
