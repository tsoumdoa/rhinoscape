#include "device_select.h"

#include <algorithm>
#include <cctype>

namespace rs {

namespace {

// Lower is preferred in AUTO. OptiX before CUDA: on NVIDIA both list the same
// GPU, so a failing OptiX session still falls back to CUDA on that GPU.
int kind_rank(rs_device_kind k) {
    switch (k) {
    case RS_DEVICE_OPTIX: return 0;
    case RS_DEVICE_CUDA: return 1;
    case RS_DEVICE_HIP: return 2;
    case RS_DEVICE_METAL: return 3;
    case RS_DEVICE_ONEAPI: return 4;
    default: return 100;
    }
}

} // namespace

std::vector<size_t> order_devices(const std::vector<DeviceCandidate>& devices, rs_device_kind wanted,
                                  std::string_view device_id) {
    std::vector<size_t> out;
    std::optional<size_t> cpu;
    for (size_t i = 0; i < devices.size(); ++i)
        if (devices[i].kind == RS_DEVICE_CPU && devices[i].usable) {
            cpu = i;
            break;
        }
    auto finish = [&] {
        if (cpu && std::find(out.begin(), out.end(), *cpu) == out.end()) out.push_back(*cpu);
        return out;
    };

    if (!device_id.empty()) {
        for (size_t i = 0; i < devices.size(); ++i)
            if (devices[i].id == device_id && devices[i].usable) {
                out.push_back(i);
                return finish();
            }
    }
    if (wanted == RS_DEVICE_CPU) return finish();
    if (wanted == RS_DEVICE_HIPRT) wanted = RS_DEVICE_HIP; // HIP RT is a HIP device option, not a device

    std::vector<size_t> gpus;
    for (size_t i = 0; i < devices.size(); ++i) {
        const auto& d = devices[i];
        if (d.kind == RS_DEVICE_CPU || !d.usable || kind_rank(d.kind) >= 100) continue;
        if (wanted != RS_DEVICE_AUTO && d.kind != wanted) continue;
        gpus.push_back(i);
    }
    std::stable_sort(gpus.begin(), gpus.end(), [&](size_t a, size_t b) {
        const auto& x = devices[a];
        const auto& y = devices[b];
        if (x.integrated != y.integrated) return !x.integrated;
        return kind_rank(x.kind) < kind_rank(y.kind);
    });
    out = std::move(gpus);
    return finish();
}

std::optional<rs_device_kind> parse_device_kind(std::string_view name) {
    std::string s(name);
    for (char& c : s) c = char(std::tolower(static_cast<unsigned char>(c)));
    if (s == "auto") return RS_DEVICE_AUTO;
    if (s == "cpu") return RS_DEVICE_CPU;
    if (s == "hip") return RS_DEVICE_HIP;
    if (s == "hiprt") return RS_DEVICE_HIPRT;
    if (s == "cuda") return RS_DEVICE_CUDA;
    if (s == "optix") return RS_DEVICE_OPTIX;
    if (s == "oneapi") return RS_DEVICE_ONEAPI;
    if (s == "metal") return RS_DEVICE_METAL;
    return std::nullopt;
}

const char* device_kind_name(rs_device_kind kind) {
    switch (kind) {
    case RS_DEVICE_AUTO: return "auto";
    case RS_DEVICE_CPU: return "cpu";
    case RS_DEVICE_HIP: return "hip";
    case RS_DEVICE_HIPRT: return "hiprt";
    case RS_DEVICE_CUDA: return "cuda";
    case RS_DEVICE_OPTIX: return "optix";
    case RS_DEVICE_ONEAPI: return "oneapi";
    case RS_DEVICE_METAL: return "metal";
    }
    return "unknown";
}

} // namespace rs
