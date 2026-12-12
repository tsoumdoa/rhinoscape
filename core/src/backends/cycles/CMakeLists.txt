# Cycles backend (rs_backend_cycles). Links the static Cycles libraries built by
# tools/cycles/build.ps1 and Blender's precompiled library bundle fetched by
# tools/cycles/fetch.ps1 (see docs/cycles-build.md). Release / RelWithDebInfo
# only: Cycles and the bundle are /MD Release builds.
if(NOT MSVC)
  message(FATAL_ERROR "RS_WITH_CYCLES needs MSVC (the Cycles libraries are MSVC /MD builds)")
endif()
if(CMAKE_BUILD_TYPE STREQUAL "Debug")
  message(FATAL_ERROR "RS_WITH_CYCLES needs a Release or RelWithDebInfo build (/MD)")
endif()

if(DEFINED ENV{RS_DEPS_DIR})
  set(_rs_deps_default "$ENV{RS_DEPS_DIR}")
else()
  set(_rs_deps_default "$ENV{USERPROFILE}/rhinoscape-deps")
endif()
file(TO_CMAKE_PATH "${_rs_deps_default}" _rs_deps_default)
set(RS_DEPS_DIR "${_rs_deps_default}" CACHE PATH "Folder with cycles/, build/cycles-*, install/cycles-* (tools/cycles)")
set(RS_CYCLES_FLAVOR "auto" CACHE STRING
  "Cycles build to link: auto (hip if built, else cpu), or a build.ps1 flavor name (cpu, hip, cuda-hip, ...)")
set_property(CACHE RS_CYCLES_FLAVOR PROPERTY STRINGS auto hip cpu)
# Isolation: link a Cycles build somewhere else (e.g. a temp build.ps1 -BuildDir/-InstallDir).
set(RS_CYCLES_BUILD_DIR "" CACHE PATH "Cycles build tree (default: RS_DEPS_DIR/build/cycles-<flavor>)")
set(RS_CYCLES_INSTALL_DIR "" CACHE PATH "Cycles install folder (default: RS_DEPS_DIR/install/cycles-<flavor>)")
# Extra precompiled GPU kernels (build.ps1 -KernelsOnly output folders, each with
# kernels-manifest.json) staged into bin/lib next to the install's own kernels.
set(RS_CYCLES_EXTRA_KERNELS_DIR "" CACHE STRING "Folders with extra kernel_<arch>.fatbin.zst files (;-separated)")
option(RS_CYCLES_EXTRA_KERNELS_ALLOW_MISMATCH
  "Stage extra kernels even if their manifest names another Cycles commit (unsafe)" OFF)

set(_flavor "${RS_CYCLES_FLAVOR}")
if(_flavor STREQUAL "auto")
  if(EXISTS "${RS_DEPS_DIR}/build/cycles-hip/lib/cycles_device.lib")
    set(_flavor hip)
  else()
    set(_flavor cpu)
  endif()
endif()

set(CYCLES_SRC "${RS_DEPS_DIR}/cycles")
set(CYCLES_LIBS_DIR "${CYCLES_SRC}/lib/windows_x64")
if(NOT _flavor MATCHES "^[a-z0-9][a-z0-9_-]*$")
  message(FATAL_ERROR "RS_CYCLES_FLAVOR '${_flavor}' is not a build.ps1 flavor name")
endif()
set(CYCLES_BUILD "${RS_DEPS_DIR}/build/cycles-${_flavor}")
set(CYCLES_INSTALL "${RS_DEPS_DIR}/install/cycles-${_flavor}")
if(RS_CYCLES_BUILD_DIR)
  file(TO_CMAKE_PATH "${RS_CYCLES_BUILD_DIR}" CYCLES_BUILD)
endif()
if(RS_CYCLES_INSTALL_DIR)
  file(TO_CMAKE_PATH "${RS_CYCLES_INSTALL_DIR}" CYCLES_INSTALL)
endif()
foreach(_p "${CYCLES_SRC}/src/session/session.h" "${CYCLES_BUILD}/lib/cycles_session.lib" "${CYCLES_INSTALL}")
  if(NOT EXISTS "${_p}")
    message(FATAL_ERROR "Cycles (${_flavor}) not found: ${_p} is missing. "
                        "Run tools/cycles/fetch.ps1 and tools/cycles/build.ps1 [-Hip] first, "
                        "or set RS_DEPS_DIR / RS_CYCLES_FLAVOR.")
  endif()
endforeach()
# Which devices the Cycles build has compiled in, from its CMakeCache.txt. The
# backend must be compiled with the same WITH_* device defines (cycles_devices.cpp
# enumerates exactly those) and link the matching wrangler libraries.
set(_cycles_cache "${CYCLES_BUILD}/CMakeCache.txt")
if(NOT EXISTS "${_cycles_cache}")
  message(FATAL_ERROR "Cycles (${_flavor}): ${_cycles_cache} is missing; cannot tell which devices it has")
endif()
function(_rs_cycles_cache_bool var out)
  file(STRINGS "${_cycles_cache}" _line REGEX "^${var}:BOOL=")
  if(_line MATCHES "=(ON|TRUE|1|YES)$")
    set(${out} ON PARENT_SCOPE)
  else()
    set(${out} OFF PARENT_SCOPE)
  endif()
endfunction()
_rs_cycles_cache_bool(WITH_CYCLES_DEVICE_HIP _cy_hip)
_rs_cycles_cache_bool(WITH_CYCLES_DEVICE_HIPRT _cy_hiprt)
_rs_cycles_cache_bool(WITH_CYCLES_DEVICE_CUDA _cy_cuda)
_rs_cycles_cache_bool(WITH_CYCLES_DEVICE_OPTIX _cy_optix)
_rs_cycles_cache_bool(WITH_CYCLES_DEVICE_ONEAPI _cy_oneapi)
_rs_cycles_cache_bool(WITH_CYCLES_ONEAPI_BINARIES _cy_oneapi_aot)
_rs_cycles_cache_bool(WITH_CUDA_DYNLOAD _cy_cuda_dynload)
# HIP RT builds need HIPRT_LIBRARIES, the hiprt DLL and WITH_HIPRT, which
# this target does not set up yet: refuse them here instead of failing at link.
if(_cy_hip AND _cy_hiprt)
  message(FATAL_ERROR "Cycles in ${CYCLES_BUILD} was built with HIP RT (build.ps1 -HipRT), "
                      "which rs_backend_cycles does not support yet. Rebuild it without -HipRT "
                      "(pwsh tools/cycles/build.ps1 -Hip). See docs/cycles-build.md.")
endif()
if((_cy_cuda OR _cy_optix) AND NOT _cy_cuda_dynload)
  message(FATAL_ERROR "Cycles in ${CYCLES_BUILD} links the CUDA driver statically (WITH_CUDA_DYNLOAD=OFF); "
                      "rhinoscape needs dynamic loading so it runs on machines without NVIDIA drivers.")
endif()
set(RS_CYCLES_DEVICES cpu)
foreach(_d hip cuda optix oneapi)
  if(_cy_${_d})
    list(APPEND RS_CYCLES_DEVICES ${_d})
  endif()
endforeach()
set(RS_CYCLES_DEVICES "${RS_CYCLES_DEVICES}" PARENT_SCOPE)
list(JOIN RS_CYCLES_DEVICES ", " _devs)
message(STATUS "rhinoscape: Cycles backend, flavor '${_flavor}' (${_devs}) from ${CYCLES_BUILD}")
if(_cy_cuda OR _cy_optix OR _cy_oneapi)
  message(WARNING "rhinoscape: CUDA/OptiX/oneAPI support in rs_backend_cycles is UNVERIFIED "
                  "(no such hardware or toolkits on the dev machine). See docs/devices.md.")
endif()

add_library(rs_backend_cycles STATIC cycles_backend.cpp cycles_devices.cpp cycles_devices.h
  cycles_materials.cpp cycles_materials.h)
target_link_libraries(rs_backend_cycles PUBLIC rs_core_headers)

# Same configuration macros Cycles itself was compiled with (from its build.ninja):
# they change class layouts in the headers we include, so they must match.
set(_cycles_defs
  "CCL_NAMESPACE_BEGIN=namespace ccl {" "CCL_NAMESPACE_END=}"
  EMBREE_MAJOR_VERSION=4 WITH_EMBREE WITH_KERNEL_AVX2 WITH_KERNEL_SSE42 WITH_OCIO
  WITH_OPENIMAGEDENOISE WITH_PUGIXML WITH_SYSTEM_PUGIXML WITH_TBB _USE_MATH_DEFINES)
if(_cy_hip)
  list(APPEND _cycles_defs WITH_HIP WITH_HIP_DYNLOAD)
endif()
if(_cy_cuda)
  list(APPEND _cycles_defs WITH_CUDA WITH_CUDA_DYNLOAD)
endif()
if(_cy_optix)
  list(APPEND _cycles_defs WITH_OPTIX)
endif()
if(_cy_oneapi)
  list(APPEND _cycles_defs WITH_ONEAPI)
endif()
target_compile_definitions(rs_backend_cycles PRIVATE ${_cycles_defs} RS_CYCLES_FLAVOR="${_flavor}")
# /J: Cycles is compiled with unsigned char; inline code from its headers must agree.
target_compile_options(rs_backend_cycles PRIVATE /J /bigobj /external:W0)
target_include_directories(rs_backend_cycles SYSTEM PRIVATE
  "${CYCLES_SRC}/src"
  "${CYCLES_SRC}/third_party/atomic"
  "${CYCLES_LIBS_DIR}/OpenImageIO/include"
  "${CYCLES_LIBS_DIR}/imath/include"
  "${CYCLES_LIBS_DIR}/imath/include/Imath"
  "${CYCLES_LIBS_DIR}/openexr/include"
  "${CYCLES_LIBS_DIR}/tbb/include"
  "${CYCLES_LIBS_DIR}/embree/include"
  "${CYCLES_LIBS_DIR}/pthreads/include"
  "${CYCLES_LIBS_DIR}/fmt/include")
if(_cy_hip)
  # cycles_devices.cpp uses Cycles' device/hip/util.h (hipew) to read the GPU arch.
  target_include_directories(rs_backend_cycles SYSTEM PRIVATE "${CYCLES_SRC}/third_party/hipew/include")
endif()

set(_cycles_static
  cycles_session cycles_integrator cycles_scene cycles_bvh cycles_subd cycles_device
  cycles_kernel_cpu cycles_graph cycles_util extern_sky)
if(_cy_hip)
  list(APPEND _cycles_static extern_hipew)
endif()
if(_cy_cuda OR _cy_optix)
  list(APPEND _cycles_static extern_cuew)
endif()
set(_cycles_link "")
foreach(_l ${_cycles_static})
  list(APPEND _cycles_link "${CYCLES_BUILD}/lib/${_l}.lib")
endforeach()
if(_cy_oneapi)
  # UNVERIFIED: Cycles links the oneAPI kernel import library (AOT or JIT) and SYCL.
  if(_cy_oneapi_aot)
    set(_oneapi_kernel_lib "${CYCLES_BUILD}/src/kernel/device/oneapi/cycles_kernel_oneapi_aot.lib")
  else()
    set(_oneapi_kernel_lib "${CYCLES_BUILD}/src/kernel/device/oneapi/cycles_kernel_oneapi_jit.lib")
  endif()
  if(NOT EXISTS "${_oneapi_kernel_lib}")
    message(FATAL_ERROR "oneAPI kernel import library not found: ${_oneapi_kernel_lib}")
  endif()
  list(APPEND _cycles_link "${_oneapi_kernel_lib}")
endif()
list(APPEND _cycles_link
  "${CYCLES_LIBS_DIR}/openimagedenoise/lib/OpenImageDenoise.lib"
  "${CYCLES_LIBS_DIR}/OpenImageIO/lib/OpenImageIO.lib"
  "${CYCLES_LIBS_DIR}/OpenImageIO/lib/OpenImageIO_Util.lib"
  "${CYCLES_LIBS_DIR}/embree/lib/embree4.lib"
  "${CYCLES_LIBS_DIR}/embree/lib/embree4_sycl.lib"
  "${CYCLES_LIBS_DIR}/dpcpp/lib/sycl8.lib"
  "${CYCLES_LIBS_DIR}/opencolorio/lib/OpenColorIO.lib"
  "${CYCLES_LIBS_DIR}/openexr/lib/OpenEXR.lib"
  "${CYCLES_LIBS_DIR}/openexr/lib/IlmThread.lib"
  "${CYCLES_LIBS_DIR}/openexr/lib/Iex.lib"
  "${CYCLES_LIBS_DIR}/openexr/lib/OpenEXRCore.lib"
  "${CYCLES_LIBS_DIR}/imath/lib/Imath.lib"
  "${CYCLES_LIBS_DIR}/tbb/lib/tbb12.lib"
  "${CYCLES_LIBS_DIR}/zstd/lib/zstd_static.lib"
  "${CYCLES_LIBS_DIR}/pugixml/lib/pugixml.lib"
  "${CYCLES_LIBS_DIR}/zlib/lib/libz_st.lib"
  "${CYCLES_LIBS_DIR}/pthreads/lib/pthreadVC3.lib"
  psapi Version Dbghelp Shlwapi)
target_link_libraries(rs_backend_cycles PUBLIC ${_cycles_link})

# Runtime files next to rhinoscape_core.dll: the library bundle's DLLs as
# installed by Cycles (minus the VC/UCRT redistributables and debug DLLs) and,
# for HIP, the precompiled kernels in lib/ (path_get("lib") resolves relative
# to the DLL, see cycles_backend.cpp).
file(GLOB _cycles_dlls "${CYCLES_INSTALL}/*.dll")
list(FILTER _cycles_dlls EXCLUDE REGEX "/(api-ms-|ucrtbase|msvcp|vcruntime|concrt|vccorlib)[^/]*$")
list(FILTER _cycles_dlls EXCLUDE REGEX "(_d_[0-9_]+|[0-9]d|_d)\\.dll$")
file(GLOB _cycles_kernels "${CYCLES_INSTALL}/lib/*")
set(_kernel_names "")
foreach(_k ${_cycles_kernels})
  get_filename_component(_n "${_k}" NAME)
  list(APPEND _kernel_names "${_n}")
endforeach()

# Extra kernels (build.ps1 -KernelsOnly). Kernels are only valid for the exact
# Cycles source they were compiled from, so the manifest's commit must match.
if(RS_CYCLES_EXTRA_KERNELS_DIR)
  find_package(Git QUIET)
  set(_cycles_head "")
  if(GIT_EXECUTABLE)
    execute_process(COMMAND "${GIT_EXECUTABLE}" -C "${CYCLES_SRC}" rev-parse HEAD
                    OUTPUT_VARIABLE _cycles_head OUTPUT_STRIP_TRAILING_WHITESPACE ERROR_QUIET)
  endif()
  foreach(_dir ${RS_CYCLES_EXTRA_KERNELS_DIR})
    file(TO_CMAKE_PATH "${_dir}" _dir)
    set(_manifest "${_dir}/kernels-manifest.json")
    if(NOT EXISTS "${_manifest}")
      message(FATAL_ERROR "RS_CYCLES_EXTRA_KERNELS_DIR: ${_manifest} is missing (use tools/cycles/build.ps1 -KernelsOnly)")
    endif()
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${_manifest}")
    file(READ "${_manifest}" _json)
    string(JSON _commit ERROR_VARIABLE _jerr GET "${_json}" cycles_commit)
    if(_jerr OR NOT _cycles_head OR NOT _commit STREQUAL _cycles_head)
      set(_msg "Extra kernels in ${_dir} were built from Cycles '${_commit}', but ${CYCLES_SRC} is at '${_cycles_head}'")
      if(RS_CYCLES_EXTRA_KERNELS_ALLOW_MISMATCH)
        message(WARNING "${_msg}; staging them anyway (RS_CYCLES_EXTRA_KERNELS_ALLOW_MISMATCH)")
      else()
        message(FATAL_ERROR "${_msg}. Rebuild them with build.ps1 -KernelsOnly.")
      endif()
    endif()
    if(NOT _cy_hip)
      message(WARNING "RS_CYCLES_EXTRA_KERNELS_DIR is set but Cycles (${_flavor}) has no HIP device; the kernels are unused")
    endif()
    file(GLOB _extra CONFIGURE_DEPENDS "${_dir}/kernel_*.fatbin.zst")
    string(JSON _expected LENGTH "${_json}" kernels)
    list(LENGTH _extra _actual)
    if(NOT _actual EQUAL _expected OR _actual LESS 1)
      message(FATAL_ERROR "HIP kernel count in ${_dir} does not match its manifest, or is zero")
    endif()
    set(_added "")
    foreach(_k ${_extra})
      get_filename_component(_n "${_k}" NAME)
      if(NOT _n MATCHES "^kernel_(gfx[0-9a-f]+)\\.fatbin\\.zst$")
        message(FATAL_ERROR "Unexpected HIP kernel filename ${_n}")
      endif()
      set(_arch "${CMAKE_MATCH_1}")
      set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${_k}")
      string(JSON _digest GET "${_json}" kernels "${_arch}" sha256)
      file(SHA256 "${_k}" _actual_digest)
      if(NOT _actual_digest STREQUAL _digest)
        message(FATAL_ERROR "HIP kernel ${_n} failed SHA-256 verification")
      endif()
      # The install's own kernels win: they were built together with the libraries we link.
      if(NOT _n IN_LIST _kernel_names)
        list(APPEND _cycles_kernels "${_k}")
        list(APPEND _kernel_names "${_n}")
        list(APPEND _added "${_arch}")
      endif()
    endforeach()
    list(JOIN _added " " _added)
    message(STATUS "rhinoscape: extra HIP kernels from ${_dir}: ${_added}")
  endforeach()
endif()
set(_hip_archs "")
foreach(_n ${_kernel_names})
  if(_n MATCHES "^kernel_(gfx[0-9a-f]+)\\.fatbin\\.zst$")
    list(APPEND _hip_archs "${CMAKE_MATCH_1}")
  endif()
endforeach()
if(_cy_hip)
  list(JOIN _hip_archs " " _hip_archs_str)
  message(STATUS "rhinoscape: staged HIP kernels: ${_hip_archs_str}")
  if(NOT "gfx1151" IN_LIST _hip_archs)
    message(WARNING "No gfx1151 HIP kernel staged: the dev machine's Radeon 8060S will fall back to the CPU")
  endif()
endif()
set(RS_CYCLES_HIP_ARCHS "${_hip_archs}" PARENT_SCOPE)

set(_rt_out "${CMAKE_RUNTIME_OUTPUT_DIRECTORY}")
set(_rt_cmds COMMAND ${CMAKE_COMMAND} -E make_directory "${_rt_out}/lib"
             COMMAND ${CMAKE_COMMAND} -E copy_if_different ${_cycles_dlls} "${_rt_out}")
if(_cycles_kernels)
  list(APPEND _rt_cmds COMMAND ${CMAKE_COMMAND} -E copy_if_different ${_cycles_kernels} "${_rt_out}/lib")
endif()
add_custom_target(rs_cycles_runtime ALL ${_rt_cmds}
  COMMENT "Copying Cycles runtime DLLs and kernels to ${_rt_out}" VERBATIM)
add_dependencies(rs_backend_cycles rs_cycles_runtime)
