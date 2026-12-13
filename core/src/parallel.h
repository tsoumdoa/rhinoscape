#pragma once

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <thread>
#include <vector>

namespace rs {

inline uint32_t hardware_threads() {
    static const uint32_t cached = [] {
        unsigned n = std::thread::hardware_concurrency();
        return n == 0 ? 4u : n;
    }();
    return cached;
}

namespace detail {
void parallel_for_chunks(uint32_t count, uint32_t threads, uint32_t chunk,
                         void (*fn)(void*, uint32_t, uint32_t), void* ctx);
} // namespace detail

// Runs fn(i) for i in [0, count) on up to `threads` threads (0 = all cores),
// handing out indices in chunks through an atomic counter.
template <class Fn>
void parallel_for(uint32_t count, Fn&& fn, uint32_t threads = 0, uint32_t chunk = 1) {
    if (count == 0) return;
    auto trampoline = [](void* ctx, uint32_t begin, uint32_t end) {
        auto& f = *static_cast<std::remove_reference_t<Fn>*>(ctx);
        for (uint32_t i = begin; i < end; ++i) f(i);
    };
    detail::parallel_for_chunks(count, threads, chunk, trampoline, &fn);
}

} // namespace rs
