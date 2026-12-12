// Cycles backend (built when RS_WITH_CYCLES=ON). The factory and device list
// are declared in backend.h; this header only adds diagnostics for tools/tests.
#pragma once

#include "backend.h"

#include <atomic>

namespace rs::cycles {

struct CyclesStats {
    double warmup_ms = 0;      // kernel load + first tiny render at creation (GPU only)
    double last_sync_ms = 0;   // scene translation in the last start()
    uint32_t objects = 0;      // Cycles objects created for visible instances
    uint32_t meshes = 0;       // Cycles meshes (one per mesh x shader pair)
    uint32_t mesh_builds = 0;  // Cycles meshes created since the backend was created
    uint32_t portals = 0;      // glazed openings, each sampled from both sides
    uint32_t sessions = 0;     // Cycles sessions created (> 1 after recovering from a failure)
};

// Fault injection for tests (process-wide; reset to defaults after use).
struct TestFaults {
    std::atomic<int> alloc_failures{0};       // next N frame readbacks throw std::bad_alloc
    std::atomic<int> device_errors{0};        // next N frame readbacks raise a Cycles device error
    std::atomic<bool> gpu_unusable{false};    // GPU sessions fail their warm-up render
    std::atomic<bool> suppress_denoise{false}; // treat every frame as having no denoised result
};
TestFaults& test_faults();

// Returns false if `b` is not a Cycles backend.
bool stats(const Backend* b, CyclesStats* out);

} // namespace rs::cycles
