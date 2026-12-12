// Cycles device enumeration and probing. Device selection only: which devices
// exist, whether their precompiled kernels are present, and integrated vs
// discrete. The order in which sessions try them is rs::order_devices().
#include "cycles_devices.h"

#include "util/debug.h"
#include "util/path.h"

#ifdef WITH_HIP
// hipDeviceArch() / hipSupportsDevice(): the same checks Cycles' HIP device uses.
#    include "device/hip/util.h"
#endif

#include <cstdio>

namespace rs::cycles {

rs_device_kind kind_of(const ccl::DeviceInfo& d) {
    switch (d.type) {
    case ccl::DEVICE_HIP: return RS_DEVICE_HIP;
    case ccl::DEVICE_CUDA: return RS_DEVICE_CUDA;
    case ccl::DEVICE_OPTIX: return RS_DEVICE_OPTIX;
    case ccl::DEVICE_ONEAPI: return RS_DEVICE_ONEAPI;
    case ccl::DEVICE_METAL: return RS_DEVICE_METAL;
    default: return RS_DEVICE_CPU;
    }
}

std::string compiled_device_kinds() {
    std::string s = "cpu";
#ifdef WITH_HIP
    s += " hip";
#endif
#ifdef WITH_CUDA
    s += " cuda";
#endif
#ifdef WITH_OPTIX
    s += " optix";
#endif
#ifdef WITH_ONEAPI
    s += " oneapi";
#endif
#ifdef WITH_METAL
    s += " metal";
#endif
    return s;
}

namespace {

#ifdef WITH_HIP
// Precompiled HIP kernels are lib/kernel_<arch>.fatbin.zst next to the module
// (ccl::path_get). On Windows, Cycles refuses to compile kernels at run time
// when a lib/ folder exists, so a missing fatbin means the device cannot render:
// mark it unusable up front instead of failing in the warm-up render.
void probe_hip(ProbedDevice& p) {
    const int num = p.info.num;
    int integrated = 0;
    if (hipDeviceGetAttribute(&integrated, hipDeviceAttributeIntegrated, num) == hipSuccess)
        p.candidate.integrated = integrated != 0;
    const std::string arch = ccl::hipDeviceArch(num);
    if (ccl::DebugFlags().hip.adaptive_compile) return; // CYCLES_HIP_ADAPTIVE_COMPILE: Cycles compiles on demand
    const std::string fatbin = ccl::path_get("lib/kernel_" + arch + ".fatbin.zst");
    if (!ccl::path_exists(fatbin)) {
        p.candidate.usable = false;
        p.note = "no HIP kernel for " + arch;
    }
}
#endif

} // namespace

std::vector<ProbedDevice> probe_devices() {
    std::vector<ProbedDevice> out;
    // Enumeration order within a kind is Cycles' (non-display devices first).
    // rs::order_devices() decides the preference between kinds.
    const unsigned masks[] = {ccl::DEVICE_MASK_OPTIX, ccl::DEVICE_MASK_CUDA, ccl::DEVICE_MASK_HIP,
                              ccl::DEVICE_MASK_METAL, ccl::DEVICE_MASK_ONEAPI, ccl::DEVICE_MASK_CPU};
    for (const unsigned mask : masks) {
        for (const auto& d : ccl::Device::available_devices(mask)) {
            ProbedDevice p;
            p.info = d;
            p.candidate.kind = kind_of(d);
            p.candidate.id = d.id;
            // Apple Silicon GPUs share memory with the CPU; Cycles lists at most one.
            if (d.type == ccl::DEVICE_METAL) p.candidate.integrated = true;
#ifdef WITH_HIP
            if (d.type == ccl::DEVICE_HIP) probe_hip(p);
#endif
            if (!p.note.empty())
                std::fprintf(stderr, "rhinoscape: Cycles device '%s' is not usable: %s\n", d.description.c_str(),
                             p.note.c_str());
            out.push_back(std::move(p));
        }
    }
    return out;
}

} // namespace rs::cycles
