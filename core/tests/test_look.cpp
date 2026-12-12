#include <doctest/doctest.h>

#include "look/look.h"
#include "session.h"

#include <cmath>
#include <vector>

using namespace rs::look;

namespace {
std::vector<float> flat_image(uint32_t w, uint32_t h, float r, float g, float b) {
    std::vector<float> img(size_t(w) * h * 4);
    for (size_t i = 0; i < img.size(); i += 4) img[i] = r, img[i + 1] = g, img[i + 2] = b, img[i + 3] = 1;
    return img;
}
} // namespace

TEST_CASE("auto exposure meters log-average luminance to middle grey") {
    auto img = flat_image(64, 32, 0.36f, 0.36f, 0.36f);
    const float la = log_average_luminance(img.data(), 64, 32, 64 * 4);
    CHECK(la == doctest::Approx(0.36f).epsilon(1e-4));
    rs_look_desc look = rs::default_look();
    CHECK(exposure_scale(look, la) == doctest::Approx(0.5f).epsilon(1e-4));
    look.exposure_ev = 1;
    CHECK(exposure_scale(look, la) == doctest::Approx(1.0f).epsilon(1e-4));
    look.auto_exposure = 0;
    look.exposure_ev = -2;
    CHECK(exposure_scale(look, la) == doctest::Approx(0.25f).epsilon(1e-6));

    // Log average, not arithmetic mean: half 0.01 / half 1.0 -> 0.1.
    std::vector<float> two(2 * 4, 1.0f);
    two[0] = two[1] = two[2] = 0.01f;
    CHECK(log_average_luminance(two.data(), 2, 1, 8) == doctest::Approx(0.1f).epsilon(1e-3));

    // Clamped for black frames.
    auto black = flat_image(8, 8, 0, 0, 0);
    look = rs::default_look();
    const float s = exposure_scale(look, log_average_luminance(black.data(), 8, 8, 32));
    CHECK(s == doctest::Approx(std::exp2(kAutoExposureMaxEv)));
}

TEST_CASE("white balance is identity at 6500 K and shifts the right way") {
    const Mat3 m = white_balance_matrix(6500.0f);
    for (int i = 0; i < 9; ++i) CHECK(m[i] == doctest::Approx(i % 4 == 0 ? 1.0f : 0.0f).epsilon(1e-6));
    // Just off 6500 the general path is still very close to identity.
    const Mat3 m2 = white_balance_matrix(6500.5f);
    for (int i = 0; i < 9; ++i) CHECK(m2[i] == doctest::Approx(i % 4 == 0 ? 1.0f : 0.0f).epsilon(1e-3));
    auto apply = [](const Mat3& w, float v) {
        return std::array<float, 3>{w[0] * v + w[1] * v + w[2] * v, w[3] * v + w[4] * v + w[5] * v,
                                    w[6] * v + w[7] * v + w[8] * v};
    };
    // Camera convention: a tungsten setting (3200 K) cools a neutral, 10000 K warms it.
    auto cool = apply(white_balance_matrix(3200), 0.5f);
    auto warm = apply(white_balance_matrix(10000), 0.5f);
    CHECK(cool[2] > cool[0]);
    CHECK(warm[0] > warm[2]);
    // Planckian locus sanity: 6500 K is near D65 (0.3127, 0.3290).
    auto xy = planckian_xy(6500);
    CHECK(xy[0] == doctest::Approx(0.3135).epsilon(0.01));
    CHECK(xy[1] == doctest::Approx(0.3237).epsilon(0.01));
}

TEST_CASE("AgX curve is monotonic, bounded and hits its end points") {
    CHECK(agx_curve(0.0f) == doctest::Approx(0.0f).epsilon(1e-5));
    CHECK(agx_curve(1.0f) == doctest::Approx(1.0f).epsilon(1e-5));
    float prev = -1;
    for (int i = 0; i <= 1000; ++i) {
        const float y = agx_curve(i / 1000.0f);
        CHECK(y >= prev);
        CHECK(y >= 0.0f);
        CHECK(y <= 1.0f);
        prev = y;
    }
    // Full transform on a grey ramp from deep shadow to far over-exposure.
    float last = -1;
    for (int i = -60; i <= 40; ++i) {
        const float v = 0.18f * std::exp2(i * 0.25f);
        const auto c = agx({v, v, v});
        for (float ch : c) {
            CHECK(ch >= 0.0f);
            CHECK(ch <= 1.0f);
        }
        CHECK(c[1] >= last - 1e-6f); // monotonic up to float noise at the black floor
        last = c[1];
        // Greys stay (nearly) grey.
        CHECK(std::fabs(c[0] - c[2]) < 0.02f);
    }
    CHECK(last > 0.9f);                   // bright end approaches white
    CHECK(agx({0, 0, 0})[1] < 0.001f);    // black stays black
    const float grey = agx({0.18f, 0.18f, 0.18f})[1];
    CHECK(grey == doctest::Approx(0.18f).epsilon(0.15)); // middle grey roughly preserved
    // Saturated, very bright colours stay in range and desaturate towards white.
    const auto hot = agx({100.0f, 0.0f, 0.0f});
    CHECK(hot[0] <= 1.0f);
    CHECK(hot[1] > 0.05f);
}

TEST_CASE("sRGB encode, contrast curve, full look application") {
    CHECK(srgb_encode(0.0f) == 0.0f);
    CHECK(srgb_encode(1.0f) == 1.0f);
    CHECK(srgb_encode(0.18f) == doctest::Approx(0.4614f).epsilon(1e-3));
    CHECK(contrast_curve(0.3f, 1.0f) == doctest::Approx(0.3f));
    CHECK(contrast_curve(0.5f, 1.7f) == doctest::Approx(0.5f));
    CHECK(contrast_curve(0.3f, 1.7f) < 0.3f);
    CHECK(contrast_curve(0.7f, 1.7f) > 0.7f);

    // A flat grey of any level auto-exposes to about the same display value.
    rs_look_desc look = rs::default_look();
    std::vector<uint8_t> out(16 * 16 * 4);
    auto img = flat_image(16, 16, 3.0f, 3.0f, 3.0f);
    apply(img.data(), 16, 16, look, out.data(), 16 * 4);
    const int v1 = out[0];
    img = flat_image(16, 16, 0.01f, 0.01f, 0.01f);
    apply(img.data(), 16, 16, look, out.data(), 16 * 4);
    CHECK(std::abs(int(out[0]) - v1) <= 1);
    CHECK(v1 > 90);
    CHECK(v1 < 140);
    CHECK(out[3] == 255);

    // Standard view, no auto exposure: plain sRGB of 0.18.
    look.view = RS_VIEW_STANDARD;
    look.auto_exposure = 0;
    img = flat_image(16, 16, 0.18f, 0.18f, 0.18f);
    apply(img.data(), 16, 16, look, out.data(), 16 * 4);
    CHECK(int(out[0]) == int(0.4614f * 255 + 0.5f));

    // Grain is deterministic, vignette darkens corners.
    look = rs::default_look();
    look.grain = 0.5f;
    look.vignette = 1.0f;
    std::vector<uint8_t> a(32 * 32 * 4), b(32 * 32 * 4);
    img = flat_image(32, 32, 0.18f, 0.18f, 0.18f);
    apply(img.data(), 32, 32, look, a.data(), 32 * 4);
    apply(img.data(), 32, 32, look, b.data(), 32 * 4);
    CHECK(a == b);
    look.grain = 0;
    apply(img.data(), 32, 32, look, a.data(), 32 * 4);
    CHECK(a[0] < a[(16 * 32 + 16) * 4]);

    // Non-finite input never produces garbage.
    img = flat_image(4, 4, std::nanf(""), INFINITY, -1.0f);
    apply(img.data(), 4, 4, rs::default_look(), out.data(), 4 * 4);
    CHECK(out[3] == 255);
}
