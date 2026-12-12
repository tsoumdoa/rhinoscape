# Fallback toolchain: Zig's bundled clang + libc++ targeting x86_64-windows-gnu.
# Use when MSVC / the Windows SDK is unavailable (needs `zig` on PATH, 0.13+).
# The DLL exposes the same plain-C ABI, so P/Invoke callers are unaffected.
# The Cycles backend is not supported with this toolchain.
set(CMAKE_SYSTEM_NAME Windows)
set(CMAKE_C_COMPILER   "${CMAKE_CURRENT_LIST_DIR}/zig/zig-cc.cmd")
set(CMAKE_CXX_COMPILER "${CMAKE_CURRENT_LIST_DIR}/zig/zig-c++.cmd")
set(CMAKE_AR           "${CMAKE_CURRENT_LIST_DIR}/zig/zig-ar.cmd")
set(CMAKE_RANLIB       "${CMAKE_CURRENT_LIST_DIR}/zig/zig-ranlib.cmd")
set(CMAKE_RC_COMPILER  "${CMAKE_CURRENT_LIST_DIR}/zig/zig-rc.cmd")
