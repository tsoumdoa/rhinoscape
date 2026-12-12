#pragma once

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <thread>
#include <vector>

namespace rs {

inline uint32_t hardware_threads() {
    unsigned n = std::thread::hardware_concurrency();
    return n == 0 ? 4u : n;
}

// Runs fn(i) for i in [0, count) on up to `threads` threads (0 = all cores),
// handing out indices in chunks through an atomic counter.
template <class Fn>
void parallel_for(uint32_t count, Fn&& fn, uint32_t threads = 0, uint32_t chunk = 1) {
    if (count == 0) return;
    uint32_t n = threads ? threads : hardware_threads();
    n = std::min<uint32_t>(n, (count + chunk - 1) / chunk);
    if (n <= 1) {
        for (uint32_t i = 0; i < count; ++i) fn(i);
        return;
    }
    std::atomic<uint32_t> next{0};
    auto worker = [&] {
        for (;;) {
            uint32_t begin = next.fetch_add(chunk);
            if (begin >= count) break;
            uint32_t end = std::min(count, begin + chunk);
            for (uint32_t i = begin; i < end; ++i) fn(i);
        }
    };
    std::vector<std::thread> pool;
    try {
        pool.reserve(n - 1);
        for (uint32_t t = 1; t < n; ++t) pool.emplace_back(worker);
    } catch (...) {
        // Thread launch failed: the threads that started plus this one finish the work.
    }
    worker();
    for (auto& t : pool) t.join();
}

} // namespace rs
