// Device ordering (src/device_select.h): pure logic, no GPU or Cycles needed.
#include <doctest/doctest.h>

#include "device_select.h"

#include <vector>

using rs::DeviceCandidate;
using rs::order_devices;

namespace {

DeviceCandidate dev(rs_device_kind k, const char* id, bool usable = true, bool integrated = false) {
    DeviceCandidate d;
    d.kind = k;
    d.id = id;
    d.usable = usable;
    d.integrated = integrated;
    return d;
}

using Order = std::vector<size_t>;

} // namespace

TEST_CASE("device order: dev machine (one integrated HIP GPU + CPU)") {
    const std::vector<DeviceCandidate> d = {dev(RS_DEVICE_HIP, "HIP_8060S", true, true), dev(RS_DEVICE_CPU, "CPU")};
    CHECK(order_devices(d, RS_DEVICE_AUTO, "") == Order{0, 1});
    CHECK(order_devices(d, RS_DEVICE_HIP, "") == Order{0, 1});
    CHECK(order_devices(d, RS_DEVICE_HIPRT, "") == Order{0, 1}); // HIP RT is a HIP option
    CHECK(order_devices(d, RS_DEVICE_CPU, "") == Order{1});
    CHECK(order_devices(d, RS_DEVICE_CUDA, "") == Order{1}); // not present: CPU
    CHECK(order_devices(d, RS_DEVICE_METAL, "") == Order{1});
}

TEST_CASE("device order: missing kernel makes a GPU unusable") {
    const std::vector<DeviceCandidate> d = {dev(RS_DEVICE_HIP, "HIP_gfx1036", false, true),
                                            dev(RS_DEVICE_CPU, "CPU")};
    CHECK(order_devices(d, RS_DEVICE_AUTO, "") == Order{1});
    CHECK(order_devices(d, RS_DEVICE_HIP, "") == Order{1});
    CHECK(order_devices(d, RS_DEVICE_AUTO, "HIP_gfx1036") == Order{1}); // even when asked by id
}

TEST_CASE("device order: AUTO prefers discrete GPUs, then OptiX > CUDA > HIP > Metal > oneAPI") {
    const std::vector<DeviceCandidate> d = {
        dev(RS_DEVICE_ONEAPI, "ONEAPI_arc"),       // 0
        dev(RS_DEVICE_HIP, "HIP_igpu", true, true), // 1 integrated
        dev(RS_DEVICE_CUDA, "CUDA_4090"),          // 2
        dev(RS_DEVICE_HIP, "HIP_7900"),            // 3
        dev(RS_DEVICE_OPTIX, "OPTIX_4090"),        // 4
        dev(RS_DEVICE_CPU, "CPU"),                 // 5
    };
    CHECK(order_devices(d, RS_DEVICE_AUTO, "") == Order{4, 2, 3, 0, 1, 5});
    CHECK(order_devices(d, RS_DEVICE_HIP, "") == Order{3, 1, 5});
    CHECK(order_devices(d, RS_DEVICE_OPTIX, "") == Order{4, 5});
    CHECK(order_devices(d, RS_DEVICE_ONEAPI, "") == Order{0, 5});
}

TEST_CASE("device order: explicit id wins, unknown id falls back to the kind") {
    const std::vector<DeviceCandidate> d = {dev(RS_DEVICE_HIP, "HIP_a"), dev(RS_DEVICE_HIP, "HIP_b"),
                                            dev(RS_DEVICE_CPU, "CPU")};
    CHECK(order_devices(d, RS_DEVICE_AUTO, "HIP_b") == Order{1, 2});
    CHECK(order_devices(d, RS_DEVICE_CPU, "HIP_b") == Order{1, 2}); // id is more specific than kind
    CHECK(order_devices(d, RS_DEVICE_AUTO, "CPU") == Order{2});
    CHECK(order_devices(d, RS_DEVICE_AUTO, "gone") == Order{0, 1, 2});
}

TEST_CASE("device order: no CPU candidate") {
    const std::vector<DeviceCandidate> d = {dev(RS_DEVICE_METAL, "METAL", true, true)};
    CHECK(order_devices(d, RS_DEVICE_AUTO, "") == Order{0});
    CHECK(order_devices(d, RS_DEVICE_CPU, "").empty());
    CHECK(order_devices({}, RS_DEVICE_AUTO, "").empty());
}

TEST_CASE("device kind names round-trip") {
    for (int k = RS_DEVICE_AUTO; k <= RS_DEVICE_METAL; ++k) {
        const auto kind = rs_device_kind(k);
        const auto parsed = rs::parse_device_kind(rs::device_kind_name(kind));
        REQUIRE(parsed.has_value());
        CHECK(*parsed == kind);
    }
    CHECK(rs::parse_device_kind("OptiX") == RS_DEVICE_OPTIX);
    CHECK_FALSE(rs::parse_device_kind("vulkan").has_value());
}
