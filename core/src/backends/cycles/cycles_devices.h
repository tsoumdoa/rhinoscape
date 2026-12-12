// Cycles device enumeration and probing (device selection only; the render
// code lives in cycles_backend.cpp). See docs/devices.md.
#pragma once

#include "device/device.h"
#include "device_select.h"

#include <string>
#include <vector>

namespace rs::cycles {

struct ProbedDevice {
    ccl::DeviceInfo info;
    DeviceCandidate candidate; // kind, id, usable, integrated
    std::string note;          // why the device is not usable, e.g. "no HIP kernel for gfx1036"
};

// Every device of every kind compiled into this Cycles build (OptiX, CUDA,
// HIP, Metal, oneAPI), then the CPU. Kinds not compiled in report nothing.
// Call after ccl::path_init (precompiled kernels are found relative to it).
std::vector<ProbedDevice> probe_devices();

rs_device_kind kind_of(const ccl::DeviceInfo& d);

// Device kinds compiled into this Cycles build, e.g. "cpu hip".
std::string compiled_device_kinds();

} // namespace rs::cycles
