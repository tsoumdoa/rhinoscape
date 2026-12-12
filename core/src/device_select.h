// Render device ordering, independent of Cycles so it can be unit-tested (and
// run in CI) without a GPU or a Cycles build. The Cycles backend turns its
// ccl::DeviceInfo list into DeviceCandidates and tries the devices in the
// order returned by order_devices(); the CPU is always the last resort.
// See docs/devices.md.
#pragma once

#include <rhinoscape/core.h>

#include <cstddef>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace rs {

struct DeviceCandidate {
    rs_device_kind kind = RS_DEVICE_CPU; // CPU, HIP, CUDA, OPTIX, ONEAPI or METAL (never AUTO/HIPRT)
    std::string id;                      // stable id (rs_device_info.id)
    bool usable = true;                  // false: known not to work, e.g. no precompiled kernel for its arch
    bool integrated = false;             // APU / iGPU; AUTO prefers discrete GPUs
};

// Indices into `devices`, in the order a session should try them:
//  - device_id names a usable device: that device, then the CPU.
//  - RS_DEVICE_CPU: the CPU only.
//  - a GPU kind (HIPRT counts as HIP): usable devices of that kind, discrete
//    first, then the CPU.
//  - RS_DEVICE_AUTO: all usable GPUs, discrete before integrated, then by kind
//    (OptiX, CUDA, HIP, Metal, oneAPI) and enumeration order, then the CPU.
// An unknown device_id is ignored (the kind decides). Unusable devices are
// never returned. The result is empty only if there is no CPU candidate and
// no matching GPU.
std::vector<size_t> order_devices(const std::vector<DeviceCandidate>& devices, rs_device_kind wanted,
                                  std::string_view device_id);

// "auto", "cpu", "hip", "hiprt", "cuda", "optix", "oneapi", "metal" (any case).
std::optional<rs_device_kind> parse_device_kind(std::string_view name);
const char* device_kind_name(rs_device_kind kind);

} // namespace rs
