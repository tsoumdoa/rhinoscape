#pragma once
#include "backend.h"

#include <cmath>

namespace rs::diagram {
// Composites touch only cached display pixels. Linear and auxiliary passes
// are still available to callers in their original units.

// Line mode: contact shading from the AO pass on the layer-colour fill, paper
// white behind the model, and the projected mesh edges in ink. `opacity`
// scales the ink (1 = Line's own outlines, 0 = fills only).
void line(const SceneSnapshot& scene, const FrameBuffers& frame, std::vector<uint8_t>& display, float weight = 1,
          float opacity = 1);
void clay(const FrameBuffers& frame, std::vector<uint8_t>& display);
void muted(std::vector<uint8_t>& display);

// Anti-aliased coverage (0..255, one byte per pixel) of the visible mesh edges:
// boundaries, silhouettes and 35-degree creases, depth-tested against the
// depth pass. Stroke radius in pixels is radius * weight' + 0.5, where weight'
// is `weight` times the frame-height scale Line uses. Empty without depth.
std::vector<uint8_t> edge_coverage(const SceneSnapshot& scene, const FrameBuffers& frame, float weight,
                                   float outline_radius, float crease_radius);

// Edges chained into screen-space polylines for drawn styles. Collinear mesh
// edges (split by triangulation) and tessellated curves form one stroke; a
// stroke ends at corners sharper than 40 degrees, at branches and where the
// near/far planes or the image rectangle (plus margin) cut it.
struct StrokePoint {
    float x, y;    // pixels
    double w;      // 1/z for perspective, z for parallel: affine in screen space
    float outline; // 1 if the segment starting here is a silhouette or boundary, else 0 (crease)
};
struct Stroke {
    enum : uint32_t { kClosed = 1, kCutStart = 2, kCutEnd = 4 };
    uint32_t begin = 0, count = 0; // into StrokeSet::points
    uint32_t seed = 0;             // stable per edge chain: same scene, same strokes
    uint32_t object = 0;           // rs_instance_desc.object_index
    uint32_t flags = 0;
};
struct StrokeSet {
    uint32_t width = 0, height = 0;
    bool ortho = false;
    double cx = 0, cy = 0, inv_scale = 1; // pixel -> camera ray, as for the depth test
    std::vector<StrokePoint> points;
    std::vector<Stroke> strokes;
    // Camera distance of a pixel centre at depth attribute w (compare with the depth pass).
    double distance(double px, double py, double w) const {
        if (ortho) return w;
        const double rx = (px - cx) * inv_scale, ry = (py - cy) * inv_scale;
        return std::sqrt(1.0 + rx * rx + ry * ry) / w;
    }
    // Depth-test tolerance in world units for a pixel-sized slack of `pixels`.
    double bias(double w, double pixels) const { return (ortho ? 1.0 : 1.0 / w) * pixels * inv_scale; }
};
StrokeSet extract_strokes(const SceneSnapshot& scene, uint32_t width, uint32_t height, double margin);

// Line's filtered contact term (0 open .. 1 occluded) at a pixel; object_id may be null.
float contact_shadow(const float* ao, const float* object_id, uint32_t width, uint32_t height, uint32_t x, uint32_t y);
} // namespace rs::diagram
