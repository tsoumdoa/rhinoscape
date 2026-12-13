#include <doctest/doctest.h>

#include "parallel.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <future>
#include <stdexcept>
#include <thread>

namespace {

// Runs fn on a helper thread and fails hard if it does not finish in time, so a
// pool deadlock shows up as a test failure instead of a hung test run.
template <class Fn>
void run_with_deadline(Fn&& fn, std::chrono::seconds deadline) {
    std::packaged_task<void()> task(std::forward<Fn>(fn));
    auto done = task.get_future();
    std::thread(std::move(task)).detach();
    if (done.wait_for(deadline) != std::future_status::ready) {
        std::fprintf(stderr, "parallel_for did not finish within %llds (deadlock?)\n",
                     static_cast<long long>(deadline.count()));
        std::fflush(stderr);
        std::_Exit(1);
    }
    done.get();
}

} // namespace

TEST_CASE("parallel_for covers every index exactly once") {
    constexpr uint32_t kCount = 10007;
    std::vector<std::atomic<uint32_t>> hits(kCount);
    rs::parallel_for(kCount, [&](uint32_t i) { hits[i].fetch_add(1, std::memory_order_relaxed); }, 0, 13);
    uint32_t bad = 0;
    for (auto& h : hits) bad += h.load() != 1 ? 1u : 0u;
    CHECK(bad == 0);
}

TEST_CASE("nested parallel_for does not deadlock") {
    // Every outer iteration runs an inner parallel_for on the shared pool. With
    // more outer iterations than pool workers, every worker ends up waiting on
    // an inner job; that must not wait for queued callbacks that can never run.
    const uint32_t outer = rs::hardware_threads() * 4;
    constexpr uint32_t kInner = 257;
    std::atomic<uint64_t> total{0};
    run_with_deadline([&] {
        for (int rep = 0; rep < 8; ++rep) {
            rs::parallel_for(outer, [&](uint32_t) {
                rs::parallel_for(kInner, [&](uint32_t) {
                    rs::parallel_for(3, [&](uint32_t) { total.fetch_add(1, std::memory_order_relaxed); });
                });
            });
        }
    }, std::chrono::seconds(60));
    CHECK(total.load() == uint64_t(8) * outer * kInner * 3);
}

TEST_CASE("concurrent parallel_for callers finish independently") {
    std::atomic<uint64_t> total{0};
    run_with_deadline([&] {
        std::vector<std::thread> callers;
        for (int c = 0; c < 4; ++c) {
            callers.emplace_back([&] {
                for (int rep = 0; rep < 16; ++rep)
                    rs::parallel_for(1000, [&](uint32_t) { total.fetch_add(1, std::memory_order_relaxed); });
            });
        }
        for (auto& t : callers) t.join();
    }, std::chrono::seconds(60));
    CHECK(total.load() == uint64_t(4) * 16 * 1000);
}

TEST_CASE("parallel_for rethrows the first exception") {
    CHECK_THROWS_AS(rs::parallel_for(1000, [](uint32_t i) {
                        if (i == 500) throw std::runtime_error("boom");
                    }),
                    std::runtime_error);
}
