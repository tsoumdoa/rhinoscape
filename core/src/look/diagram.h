#pragma once
#include "backend.h"

namespace rs::diagram {
// Composites touch only cached display pixels. Linear and auxiliary passes
// are still available to callers in their original units.
void line(const SceneSnapshot& scene, const FrameBuffers& frame, std::vector<uint8_t>& display, float weight = 1);
void clay(const FrameBuffers& frame, std::vector<uint8_t>& display);
void paper(const FrameBuffers& frame, std::vector<uint8_t>& display);
void muted(std::vector<uint8_t>& display);
} // namespace rs::diagram
