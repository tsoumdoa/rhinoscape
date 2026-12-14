#pragma once

// The generated ground (RS_RENDER_GROUND) over a transparent film, shared by
// both backends. With RS_RENDER_TRANSPARENT the ground itself is invisible and
// only its shadow remains, carried in the frame's alpha over black (premultiplied
// rgb 0), so it darkens whatever the display stage composites behind (the
// backdrop) and a transparent PNG holds it as semi-transparent dark pixels.
//
// The plane is a square of half-size ground_half_size() around the model. Its
// shadow fades out with distance from the model's centre well before that edge,
// so a long low-sun shadow never ends in a hard cut and the plane's outline and
// horizon never show.

#include "backend.h"

#include <algorithm>
#include <cmath>
#include <vector>

namespace rs::ground {

// Half the side of the generated ground square for a model of this size
// (bounding box extents in metres).
inline float half_size(float sx, float sy, float sz) { return 8.0f * std::max({sx, sy, sz, 1.0f}); }

// How much of the shadow survives at `dist` (metres, in the ground plane) from
// the model's centre: 1 out to ~2.8x the model size, 0 from ~6.8x, smooth.
inline float shadow_fade(float dist, float half) {
    const float a = 0.35f * half, b = 0.85f * half;
    const float t = std::clamp((dist - a) / (b - a), 0.0f, 1.0f);
    return 1.0f - t * t * (3.0f - 2.0f * t);
}

// A pixel that shows only the ground's shadow (or nothing): no object, and no
// colour beyond what a denoiser leaves on black.
inline bool shadow_only(const float* rgba, float object_id) {
    return object_id < 0.0f && std::max({rgba[0], rgba[1], rgba[2]}) < 2e-3f;
}

// Box-filter radius (pixels) that averages ~256 effective samples of a noisy
// matte: 4 occlusion rays per sample, so 1 sample -> 8 px, 16 -> 2, 128+ -> 0.
inline int smoothing_radius(uint32_t samples) {
    const float w = std::sqrt(256.0f / float(std::max(1u, samples)));
    return std::clamp(int(std::lround(0.5f * (w - 1.0f))), 0, 8);
}

// Denoise the alpha of shadow-only pixels (shadow_only) with two passes of a
// masked box filter: only shadow-only pixels contribute and change, so model
// pixels and their anti-aliased edges keep theirs. Used where the shadow is
// sampled by the shader and the denoiser leaves alpha alone (AO).
inline void smooth_shadow_alpha(FrameBuffers& fb, int radius) {
    const uint32_t W = fb.width, H = fb.height;
    const size_t n = size_t(W) * H;
    if (radius <= 0 || fb.color.size() < n * 4 || fb.object_id.size() < n) return;
    std::vector<float> a(n), m(n), ta(n), tm(n);
    for (size_t i = 0; i < n; ++i) {
        m[i] = shadow_only(&fb.color[i * 4], fb.object_id[i]) ? 1.0f : 0.0f;
        a[i] = m[i] * fb.color[i * 4 + 3];
    }
    const int r = radius;
    auto pass = [&](const std::vector<float>& sa, const std::vector<float>& sm, std::vector<float>& da,
                    std::vector<float>& dm, bool horizontal) {
        const uint32_t lines = horizontal ? H : W, len = horizontal ? W : H;
        const size_t step = horizontal ? 1 : W;
        for (uint32_t l = 0; l < lines; ++l) {
            const size_t base = horizontal ? size_t(l) * W : l;
            float s_a = 0, s_m = 0;
            for (int k = 0; k <= r && k < int(len); ++k) s_a += sa[base + k * step], s_m += sm[base + k * step];
            for (uint32_t x = 0; x < len; ++x) {
                da[base + x * step] = s_a;
                dm[base + x * step] = s_m;
                const int add = int(x) + r + 1, sub = int(x) - r;
                if (add < int(len)) s_a += sa[base + add * step], s_m += sm[base + add * step];
                if (sub >= 0) s_a -= sa[base + sub * step], s_m -= sm[base + sub * step];
            }
        }
    };
    for (int iter = 0; iter < 2; ++iter) {
        pass(a, m, ta, tm, true);
        pass(ta, tm, a, m, false);
    }
    for (size_t i = 0; i < n; ++i) {
        float* c = &fb.color[i * 4];
        if (!shadow_only(c, fb.object_id[i])) continue;
        // Shadow-only pixels are black: only alpha changes.
        if (m[i] > 0) c[3] = std::clamp(a[i] / m[i], 0.0f, 1.0f);
    }
}

} // namespace rs::ground
