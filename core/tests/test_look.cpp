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

    // A bright window, black samples and a transparent sky leave the room metered.
    auto room = flat_image(100, 1, .03f, .03f, .03f);
    for (int i = 0; i < 20; ++i)
        room[4*i] = room[4*i+1] = room[4*i+2] = i < 18 ? 300.f : 0.f;
    room[3] = 0;
    CHECK(log_average_luminance(room.data(), 100, 1, 400) == doctest::Approx(.03f));

    // Clamped for black frames.
    auto black = flat_image(8, 8, 0, 0, 0);
    look = rs::default_look();
    const float s = exposure_scale(look, log_average_luminance(black.data(), 8, 8, 32));
    CHECK(s == doctest::Approx(std::exp2(kAutoExposureMaxEv)));
}

TEST_CASE("auto exposure favours the model over its backdrop and lifts dull highlights") {
    // Left half: a dark model (depth 5). Right half: a bright backdrop (no depth).
    const uint32_t w = 64, h = 32;
    auto img = flat_image(w, h, 0.05f, 0.05f, 0.05f);
    std::vector<float> depth(size_t(w) * h, 5.0f);
    for (uint32_t y = 0; y < h; ++y)
        for (uint32_t x = w / 2; x < w; ++x) {
            for (int k = 0; k < 3; ++k) img[(size_t(y) * w + x) * 4 + k] = 1.4f;
            depth[size_t(y) * w + x] = INFINITY;
        }
    // Without depth every pixel counts alike; the darkest 5% and brightest 20% are trimmed.
    const Metering plain = meter_frame(img.data(), nullptr, w, h);
    CHECK(plain.average == doctest::Approx(std::exp2((0.45 * std::log2(0.05) + 0.3 * std::log2(1.4)) / 0.75)).epsilon(5e-3));
    CHECK(plain.average == doctest::Approx(log_average_luminance(img.data(), w, h, size_t(w) * 4)));
    CHECK(plain.highlight == doctest::Approx(1.4f).epsilon(1e-4));
    // With depth a pixel of the model weighs kMeterGeometryWeight backdrop pixels,
    // so less of the backdrop is left after the trim and the model is exposed higher.
    const Metering m = meter_frame(img.data(), depth.data(), w, h);
    const double model = 0.5 * kMeterGeometryWeight, all = model + 0.5;
    const double dark = model - 0.05 * all, bright = 0.8 * all - model;
    REQUIRE(bright > 0);
    CHECK(m.average == doctest::Approx(std::exp2((dark * std::log2(0.05) + bright * std::log2(1.4)) / (dark + bright))).epsilon(5e-3));
    CHECK(m.average < plain.average);
    CHECK(m.highlight == doctest::Approx(1.4f).epsilon(1e-4));
    // A frame that is all background is metered as before.
    std::fill(depth.begin(), depth.end(), INFINITY);
    CHECK(meter_frame(img.data(), depth.data(), w, h).average == doctest::Approx(plain.average));

    rs_look_desc look = rs::default_look();
    // Highlights already above white: the middle-grey meter stands.
    CHECK(exposure_scale(look, Metering{0.02f, 0.5f}) == doctest::Approx(9.0f).epsilon(1e-4));
    // A pale, even frame: lifted until its highlights reach kAnchorWhite, never with auto exposure off.
    CHECK(exposure_scale(look, Metering{0.3f, 0.5f}) == doctest::Approx(kAnchorWhite / 0.5f).epsilon(1e-4));
    CHECK(exposure_scale(look, Metering{0.3f, 0.3f}) == doctest::Approx(kAnchorWhite / 0.3f).epsilon(1e-4));
    look.exposure_ev = -1;
    CHECK(exposure_scale(look, Metering{0.3f, 0.5f}) == doctest::Approx(0.5f * kAnchorWhite / 0.5f).epsilon(1e-4));
    look.auto_exposure = 0;
    CHECK(exposure_scale(look, Metering{0.3f, 0.5f}) == doctest::Approx(0.5f).epsilon(1e-6));
}

TEST_CASE("tone contrast pivots on middle grey and moves highlights more than shadows") {
    CHECK_FALSE(tone_contrast(1.0f).active);
    CHECK(tone_contrast(1.0f).gain(0.7f) == 1.0f);
    const ToneContrast t = tone_contrast(1.3f);
    REQUIRE(t.active);
    CHECK(t.gain(kMiddleGrey) == doctest::Approx(1.0f).epsilon(1e-4));
    CHECK(t.gain(0.0f) == 1.0f); // black stays black
    // Output luminance rises monotonically over 20 stops.
    float last = 0;
    for (int i = -80; i <= 80; ++i) {
        const float l = kMiddleGrey * std::exp2(i * 0.125f);
        const float o = l * t.gain(l);
        CHECK(o > last);
        last = o;
    }
    // Two stops either side of middle grey: the highlight moves further in stops.
    const float up = std::log2(t.gain(kMiddleGrey * 4.0f)), down = -std::log2(t.gain(kMiddleGrey / 4.0f));
    CHECK(up > 0.5f);
    CHECK(down > 0.1f);
    CHECK(up > 1.5f * down);
    // Far from middle grey the slopes are 1 + k * (contrast - 1).
    CHECK(std::log2(t.gain(kMiddleGrey * 256.0f)) == doctest::Approx(8 * kContrastHighlights * 0.3f).epsilon(0.01));
    CHECK(std::log2(t.gain(kMiddleGrey / 256.0f)) == doctest::Approx(-8 * kContrastShadows * 0.3f).epsilon(0.01));
    // Below 1 it flattens instead.
    const ToneContrast soft = tone_contrast(0.8f);
    CHECK(soft.gain(kMiddleGrey * 4.0f) < 1.0f);
    CHECK(soft.gain(kMiddleGrey / 4.0f) > 1.0f);

    // In the full look: middle grey is untouched, whites are brighter, hue is kept.
    rs_look_desc look = rs::default_look();
    look.auto_exposure = 0;
    std::vector<uint8_t> plain(4 * 4 * 4), punchy(4 * 4 * 4);
    auto run = [&](float r, float g, float b, float contrast, std::vector<uint8_t>& out) {
        look.contrast = contrast;
        auto img = flat_image(4, 4, r, g, b);
        apply(img.data(), 4, 4, look, out.data(), 4 * 4);
    };
    run(0.18f, 0.18f, 0.18f, 1.0f, plain);
    run(0.18f, 0.18f, 0.18f, 1.3f, punchy);
    CHECK(std::abs(int(punchy[0]) - int(plain[0])) <= 1);
    run(0.8f, 0.8f, 0.8f, 1.0f, plain);
    run(0.8f, 0.8f, 0.8f, 1.3f, punchy);
    CHECK(int(punchy[0]) > int(plain[0]) + 15);
    run(0.02f, 0.02f, 0.02f, 1.0f, plain);
    run(0.02f, 0.02f, 0.02f, 1.3f, punchy);
    CHECK(int(punchy[0]) < int(plain[0]));
    CHECK(int(punchy[0]) > int(plain[0]) - 20);
    run(0.6f, 0.3f, 0.1f, 1.3f, punchy);
    CHECK(punchy[0] > punchy[1]);
    CHECK(punchy[1] > punchy[2]);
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

TEST_CASE("sRGB encode, full look application") {
    CHECK(srgb_encode(0.0f) == 0.0f);
    CHECK(srgb_encode(1.0f) == 1.0f);
    CHECK(srgb_encode(0.18f) == doctest::Approx(0.4614f).epsilon(1e-3));

    // A flat grey of any level auto-exposes to the same display value: a frame
    // with nothing brighter in it is taken for a light surface, at kAnchorWhite.
    rs_look_desc look = rs::default_look();
    std::vector<uint8_t> out(16 * 16 * 4);
    auto img = flat_image(16, 16, 3.0f, 3.0f, 3.0f);
    apply(img.data(), 16, 16, look, out.data(), 16 * 4);
    const int v1 = out[0];
    img = flat_image(16, 16, 0.01f, 0.01f, 0.01f);
    apply(img.data(), 16, 16, look, out.data(), 16 * 4);
    CHECK(std::abs(int(out[0]) - v1) <= 1);
    CHECK(v1 == doctest::Approx(srgb_encode(agx({kAnchorWhite, kAnchorWhite, kAnchorWhite})[1]) * 255).epsilon(0.01));
    CHECK(v1 > 150); // well above middle grey (118)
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

// ---- F5: Blender-matched AgX, aerial haze, highlight glare -----------------

namespace {
// Blender 5.2, view "AgX", display "sRGB": scene-linear Rec.709 in,
// display-encoded sRGB out. Regenerate with core/tests/agx_blender_reference.py.
struct AgxRef {
    std::array<float, 3> in, out;
};
const AgxRef kBlenderAgx[] = {
    {{0.000703125f, 0.000703125f, 0.000703125f}, {0.001653f, 0.001653f, 0.001654f}},
    {{0.01125f, 0.01125f, 0.01125f}, {0.080501f, 0.080500f, 0.080512f}},
    {{0.045f, 0.045f, 0.045f}, {0.212620f, 0.212619f, 0.212641f}},
    {{0.09f, 0.09f, 0.09f}, {0.320416f, 0.320415f, 0.320445f}},
    {{0.18f, 0.18f, 0.18f}, {0.461320f, 0.461318f, 0.461355f}},
    {{0.36f, 0.36f, 0.36f}, {0.605467f, 0.605466f, 0.605497f}},
    {{0.72f, 0.72f, 0.72f}, {0.724224f, 0.724223f, 0.724248f}},
    {{2.88f, 2.88f, 2.88f}, {0.886314f, 0.886313f, 0.886328f}},
    {{11.52f, 11.52f, 11.52f}, {0.982425f, 0.982425f, 0.982434f}},
    {{0.5f, 0.1f, 0.05f}, {0.697241f, 0.351794f, 0.241613f}},
    {{0.05f, 0.2f, 0.6f}, {0.290768f, 0.507406f, 0.717304f}},
    {{0.3f, 0.3f, 0.05f}, {0.575307f, 0.552713f, 0.250636f}},
    {{2.0f, 1.0f, 0.3f}, {0.871293f, 0.756147f, 0.642516f}},
    {{0.02f, 0.15f, 0.03f}, {0.113315f, 0.400087f, 0.162910f}},
    {{5.0f, 0.5f, 0.5f}, {0.980636f, 0.741942f, 0.726211f}},
    {{0.8f, 0.02f, 0.6f}, {0.775583f, 0.388040f, 0.707282f}},
    {{12.0f, 9.0f, 4.0f}, {0.986326f, 0.964958f, 0.925185f}},
};

rs_look_desc fixed_look() {
    rs_look_desc l = rs::default_look();
    l.auto_exposure = 0;
    return l;
}

// A frame that is geometry with a depth ramp left (near) to right (far),
// with sky (depth +inf) in the top row.
struct DepthScene {
    uint32_t w = 32, h = 8;
    std::vector<float> rgba, depth;
    DepthScene() : rgba(size_t(w) * h * 4), depth(size_t(w) * h) {
        for (uint32_t y = 0; y < h; ++y)
            for (uint32_t x = 0; x < w; ++x) {
                const size_t i = size_t(y) * w + x;
                const bool sky = y == 0;
                const float c[3] = {sky ? 0.5f : 0.05f, sky ? 0.6f : 0.05f, sky ? 0.9f : 0.05f};
                for (int k = 0; k < 3; ++k) rgba[i * 4 + k] = c[k];
                rgba[i * 4 + 3] = 1;
                depth[i] = sky ? INFINITY : 10.0f + 10.0f * float(x);
            }
    }
};
} // namespace

TEST_CASE("AgX matches Blender's AgX view within 1/255") {
    for (const auto& r : kBlenderAgx) {
        const auto lut = agx(r.in);
        const auto exact = agx_formation(r.in);
        for (int i = 0; i < 3; ++i) {
            INFO("input " << r.in[0] << ", " << r.in[1] << ", " << r.in[2] << " channel " << i);
            CHECK(std::fabs(srgb_encode(lut[i]) - r.out[i]) < 1.0f / 255.0f);
            // The analytic formation is what the LUT samples: close, apart from
            // the LUT's own interpolation.
            CHECK(std::fabs(srgb_encode(exact[i]) - srgb_encode(lut[i])) < 0.05f); // dark channels of saturated colours differ most
        }
    }
    // Middle grey stays middle grey, and the full look reproduces it in 8 bits.
    CHECK(agx({0.18f, 0.18f, 0.18f})[1] == doctest::Approx(0.18f).epsilon(0.01));
    rs_look_desc look = fixed_look();
    auto img = flat_image(4, 4, 0.18f, 0.18f, 0.18f);
    std::vector<uint8_t> out(4 * 4 * 4);
    apply(img.data(), 4, 4, look, out.data(), 4 * 4);
    CHECK(int(out[0]) == int(0.461320f * 255 + 0.5f));
}

TEST_CASE("haze: daylight through a bright window respects interior exposure and distance") {
    DepthScene sc;
    for (unsigned x = 0; x < sc.w; ++x)
        for (int k = 0; k < 3; ++k) sc.rgba[x*4+k] = 10000;
    for (auto& d : sc.depth) if (std::isfinite(d)) d /= 50;
    auto look = fixed_look();
    look.haze = .12f;
    auto hz = resolve_haze(look, sc.rgba.data(), sc.depth.data(), sc.w, sc.h, false, .01f);
    REQUIRE(hz.active);
    CHECK(hz.color[0] <= .081f);
    CHECK(hz.factor(6) < .03f);
}

TEST_CASE("haze lightens distant geometry towards the sky colour and keeps alpha") {
    DepthScene sc;
    rs_look_desc look = fixed_look();
    std::vector<uint8_t> clear(sc.w * sc.h * 4), hazy(sc.w * sc.h * 4);
    apply(sc.rgba.data(), sc.w, sc.h, look, clear.data(), sc.w * 4, 0, false, sc.depth.data());
    look.haze = 0.5f;
    apply(sc.rgba.data(), sc.w, sc.h, look, hazy.data(), sc.w * 4, 0, false, sc.depth.data());
    auto px = [&](const std::vector<uint8_t>& im, uint32_t x, uint32_t y, int c) { return int(im[(y * sc.w + x) * 4 + c]); };
    // The nearest geometry stays clear; far geometry is lighter and bluer.
    CHECK(std::abs(px(hazy, 0, 4, 1) - px(clear, 0, 4, 1)) <= 2);
    CHECK(px(hazy, 31, 4, 1) > px(clear, 31, 4, 1) + 20);
    CHECK(px(hazy, 31, 4, 2) > px(hazy, 31, 4, 0));
    // Monotonic with distance.
    for (uint32_t x = 1; x < sc.w; ++x) CHECK(px(hazy, x, 4, 1) >= px(hazy, x - 1, 4, 1));
    for (size_t i = 3; i < hazy.size(); i += 4) CHECK(hazy[i] == 255);
    // No depth pass, or haze 0: identical to the clear image.
    std::vector<uint8_t> nodepth(hazy.size());
    apply(sc.rgba.data(), sc.w, sc.h, look, nodepth.data(), sc.w * 4, 0, false, nullptr);
    CHECK(nodepth == clear);

    // Explicit distance: 63% of the haze strength one distance away.
    Haze hz = resolve_haze(look, sc.rgba.data(), sc.depth.data(), sc.w, sc.h, false, 0.1f);
    REQUIRE(hz.active);
    CHECK(hz.factor(INFINITY) == doctest::Approx(0.5f));
    CHECK(hz.factor(hz.near) == doctest::Approx(0.0f));
    look.haze_distance = 100;
    hz = resolve_haze(look, sc.rgba.data(), sc.depth.data(), sc.w, sc.h, false, 0.1f);
    CHECK(hz.factor(100) == doctest::Approx(0.5f * (1 - std::exp(-1.0f))).epsilon(1e-4));
    // A tint keeps the sky's brightness but sets the hue.
    look.haze_color[0] = 1, look.haze_color[1] = 0.5f, look.haze_color[2] = 0.2f;
    hz = resolve_haze(look, sc.rgba.data(), sc.depth.data(), sc.w, sc.h, false, 0.1f);
    CHECK(hz.color[0] > hz.color[2]);
    CHECK(0.2126f * hz.color[0] + 0.7152f * hz.color[1] + 0.0722f * hz.color[2] ==
          doctest::Approx(0.2126f * 0.5f + 0.7152f * 0.6f + 0.0722f * 0.9f).epsilon(1e-3));

    // Transparent background (alpha 0) stays fully transparent and black.
    for (uint32_t x = 0; x < sc.w; ++x)
        for (int k = 0; k < 4; ++k) sc.rgba[x * 4 + k] = 0;
    look = fixed_look();
    look.haze = 1;
    apply(sc.rgba.data(), sc.w, sc.h, look, hazy.data(), sc.w * 4, 0, true, sc.depth.data());
    for (uint32_t x = 0; x < sc.w; ++x)
        for (int k = 0; k < 4; ++k) CHECK(hazy[x * 4 + k] == 0);
}

TEST_CASE("glare spreads only highlights, keeps alpha and is deterministic") {
    const uint32_t w = 64, h = 48;
    auto img = flat_image(w, h, 0.05f, 0.05f, 0.05f);
    rs_look_desc look = fixed_look();
    std::vector<uint8_t> base(w * h * 4), glow(w * h * 4), again(w * h * 4);
    // No highlights: glare changes nothing.
    apply(img.data(), w, h, look, base.data(), w * 4);
    look.glare = 1;
    apply(img.data(), w, h, look, glow.data(), w * 4);
    CHECK(glow == base);
    // A surface just above white does not glow: the threshold is kGlareThreshold.
    for (int k = 0; k < 3; ++k) img[(24 * w + 32) * 4 + k] = 0.9f * kGlareThreshold;
    look.glare = 0;
    apply(img.data(), w, h, look, base.data(), w * 4);
    look.glare = 1;
    apply(img.data(), w, h, look, glow.data(), w * 4);
    CHECK(glow == base);
    // A small, very bright window lights up its surroundings, falling off with distance.
    const uint32_t cx = 32, cy = 24;
    auto window = [&](float level) {
        for (uint32_t y = cy - 2; y <= cy + 2; ++y)
            for (uint32_t x = cx - 2; x <= cx + 2; ++x)
                for (int k = 0; k < 3; ++k) img[(y * w + x) * 4 + k] = level;
    };
    window(2000.0f);
    look.glare = 0;
    apply(img.data(), w, h, look, base.data(), w * 4);
    look.glare = 1;
    apply(img.data(), w, h, look, glow.data(), w * 4);
    apply(img.data(), w, h, look, again.data(), w * 4);
    CHECK(glow == again);
    auto g = [&](const std::vector<uint8_t>& im, uint32_t x, uint32_t y) { return int(im[(y * w + x) * 4 + 1]); };
    CHECK(g(glow, cx + 5, cy) > g(base, cx + 5, cy) + 5);
    CHECK(g(glow, cx + 5, cy) >= g(glow, cx + 14, cy));
    CHECK(g(glow, cx + 14, cy) >= g(glow, 2, 2));
    // The glow saturates: a window a hundred times brighter adds little more.
    const int at_2000 = g(glow, cx + 5, cy);
    window(200000.0f);
    apply(img.data(), w, h, look, again.data(), w * 4);
    CHECK(g(again, cx + 5, cy) <= at_2000 + 2);
    window(2000.0f);
    for (size_t i = 3; i < glow.size(); i += 4) CHECK(glow[i] == 255);
    // Glare never adds light to transparent pixels.
    for (size_t i = 0; i < img.size(); i += 4)
        if (i / 4 % w < 16) img[i] = img[i + 1] = img[i + 2] = img[i + 3] = 0;
    apply(img.data(), w, h, look, glow.data(), w * 4, 0, true);
    for (uint32_t y = 0; y < h; ++y)
        for (uint32_t x = 0; x < 16; ++x) CHECK(glow[(y * w + x) * 4 + 1] == 0);
}

TEST_CASE("rs_look_set accepts the API 0.4 struct and validates haze and glare") {
    rs_session_desc sd{};
    sd.struct_size = sizeof sd;
    sd.backend = RS_BACKEND_REFERENCE;
    rs_session* s = nullptr;
    REQUIRE(rs_session_create(&sd, &s) == RS_OK);
    rs_look_desc look = rs::default_look();
    look.haze = 0.7f;
    look.glare = 0.4f;
    look.struct_size = 36; // API 0.4: haze and glare are not read
    CHECK(rs_look_set(s, &look) == RS_OK);
    CHECK(s->look.haze == 0.0f);
    CHECK(s->look.glare == 0.0f);
    CHECK(s->look.struct_size == sizeof(rs_look_desc));
    look.struct_size = sizeof(rs_look_desc);
    CHECK(rs_look_set(s, &look) == RS_OK);
    CHECK(s->look.haze == 0.7f);
    CHECK(s->look.glare == 0.4f);
    look.glare = 3; // clamped
    CHECK(rs_look_set(s, &look) == RS_OK);
    CHECK(s->look.glare == 1.0f);
    look.struct_size = 20;
    CHECK(rs_look_set(s, &look) == RS_ERR_INVALID_ARG);
    look.struct_size = sizeof(rs_look_desc);
    look.haze_distance = -1;
    CHECK(rs_look_set(s, &look) == RS_ERR_INVALID_ARG);
    look.haze_distance = 0;
    look.haze_color[1] = std::nanf("");
    CHECK(rs_look_set(s, &look) == RS_ERR_INVALID_ARG);
    look.haze_color[1] = 0;
    look.glare = INFINITY;
    CHECK(rs_look_set(s, &look) == RS_ERR_INVALID_ARG);
    rs_session_destroy(s);
}
