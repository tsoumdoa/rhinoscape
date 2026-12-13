#include "parallel.h"

#include <exception>
#include <mutex>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace rs::detail {
namespace {

struct PoolJob {
    uint32_t count;
    uint32_t chunk;
    std::atomic<uint32_t> next{0};
    void (*fn)(void*, uint32_t, uint32_t);
    void* ctx;
    std::atomic<bool> failed{false};
    std::mutex err_mutex;
    std::exception_ptr err;

    void run() noexcept {
        for (;;) {
            if (failed.load(std::memory_order_relaxed)) break;
            const uint32_t begin = next.fetch_add(chunk, std::memory_order_relaxed);
            if (begin >= count) break;
            const uint32_t end = std::min(count, begin + chunk);
            try {
                fn(ctx, begin, end);
            } catch (...) {
                std::lock_guard<std::mutex> lock(err_mutex);
                if (!err) err = std::current_exception();
                failed.store(true, std::memory_order_relaxed);
                break;
            }
        }
    }
};

#ifdef _WIN32
struct Win32Pool {
    PTP_POOL pool = nullptr;
    TP_CALLBACK_ENVIRON env{};

    Win32Pool() {
        InitializeThreadpoolEnvironment(&env);
        pool = CreateThreadpool(nullptr);
        if (pool) {
            const DWORD workers = std::max<DWORD>(1, hardware_threads() > 1 ? hardware_threads() - 1 : 1);
            SetThreadpoolThreadMaximum(pool, workers);
            SetThreadpoolThreadMinimum(pool, workers);
            SetThreadpoolCallbackPool(&env, pool);
        }
    }
    // Intentionally never closed in a static destructor to avoid DllMain
    // teardown deadlocks on Windows; the OS reclaims pool handles at exit.
};

PTP_CALLBACK_ENVIRON win32_pool_env() {
    static Win32Pool* const instance = new Win32Pool();
    return instance->pool ? &instance->env : nullptr;
}

VOID CALLBACK win32_pool_cb(PTP_CALLBACK_INSTANCE, PVOID ctx, PTP_WORK) {
    static_cast<PoolJob*>(ctx)->run();
}
#endif

} // namespace

void parallel_for_chunks(uint32_t count, uint32_t threads, uint32_t chunk,
                         void (*fn)(void*, uint32_t, uint32_t), void* ctx) {
    if (count == 0) return;
    if (chunk == 0) chunk = 1;
    uint32_t n = threads ? threads : hardware_threads();
    n = std::min<uint32_t>(n, (count + chunk - 1) / chunk);
    if (n <= 1) {
        fn(ctx, 0, count);
        return;
    }

    PoolJob job;
    job.count = count;
    job.chunk = chunk;
    job.fn = fn;
    job.ctx = ctx;

#ifdef _WIN32
    // Dedicated OS thread pool pre-warmed to hardware_threads() - 1 workers:
    // avoids Windows' default pool 500ms ramp-up delay, avoids per-call thread
    // creation churn, and never deadlocks on DLL_PROCESS_DETACH.
    //
    // The caller always drains chunks itself, so once job.run() returns every
    // chunk has been claimed. Waiting with fCancelPendingCallbacks = TRUE then
    // only blocks on callbacks that already started (and are finishing their
    // claimed chunks); queued callbacks that never got a worker are cancelled.
    // That keeps this call from depending on pool workers that are busy with
    // other callers' jobs, so nested and concurrent parallel_for calls cannot
    // deadlock waiting for a free worker.
    if (PTP_WORK work = CreateThreadpoolWork(win32_pool_cb, &job, win32_pool_env())) {
        for (uint32_t t = 1; t < n; ++t) SubmitThreadpoolWork(work);
        job.run();
        WaitForThreadpoolWorkCallbacks(work, TRUE);
        CloseThreadpoolWork(work);
    } else {
        job.run();
    }
#else
    std::vector<std::thread> pool;
    try {
        pool.reserve(n - 1);
        for (uint32_t t = 1; t < n; ++t) pool.emplace_back([&] { job.run(); });
    } catch (...) {
        // Thread launch failed: the threads that started plus this one finish the work.
    }
    job.run();
    for (auto& t : pool) t.join();
#endif

    if (job.err) std::rethrow_exception(job.err);
}

} // namespace rs::detail
