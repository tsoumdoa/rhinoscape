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
set(RS_CYCLES_FLAVOR "auto" CACHE STRING "Cycles build to link: auto (hip if built, else cpu), hip or cpu")
set_property(CACHE RS_CYCLES_FLAVOR PROPERTY STRINGS auto hip cpu)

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
set(CYCLES_BUILD "${RS_DEPS_DIR}/build/cycles-${_flavor}")
set(CYCLES_INSTALL "${RS_DEPS_DIR}/install/cycles-${_flavor}")
foreach(_p "${CYCLES_SRC}/src/session/session.h" "${CYCLES_BUILD}/lib/cycles_session.lib" "${CYCLES_INSTALL}")
  if(NOT EXISTS "${_p}")
    message(FATAL_ERROR "Cycles (${_flavor}) not found: ${_p} is missing. "
                        "Run tools/cycles/fetch.ps1 and tools/cycles/build.ps1 [-Hip] first, "
                        "or set RS_DEPS_DIR / RS_CYCLES_FLAVOR.")
  endif()
endforeach()
# HIP RT builds need HIPRT_LIBRARIES, the hiprt DLL and WITH_HIPRT, which
# this target does not set up yet: refuse them here instead of failing at link.
set(_cycles_cache "${CYCLES_BUILD}/CMakeCache.txt")
if(EXISTS "${_cycles_cache}")
  file(STRINGS "${_cycles_cache}" _hiprt_line REGEX "^WITH_CYCLES_DEVICE_HIPRT:BOOL=")
  if(_hiprt_line MATCHES "=(ON|TRUE|1)$")
    message(FATAL_ERROR "Cycles in ${CYCLES_BUILD} was built with HIP RT (build.ps1 -HipRT), "
                        "which rs_backend_cycles does not support yet. Rebuild it without -HipRT "
                        "(pwsh tools/cycles/build.ps1 -Hip). See docs/cycles-build.md.")
  endif()
endif()
message(STATUS "rhinoscape: Cycles backend, flavor '${_flavor}' from ${RS_DEPS_DIR}")

add_library(rs_backend_cycles STATIC cycles_backend.cpp)
target_link_libraries(rs_backend_cycles PUBLIC rs_core_headers)

# Same configuration macros Cycles itself was compiled with (from its build.ninja):
# they change class layouts in the headers we include, so they must match.
set(_cycles_defs
  "CCL_NAMESPACE_BEGIN=namespace ccl {" "CCL_NAMESPACE_END=}"
  EMBREE_MAJOR_VERSION=4 WITH_EMBREE WITH_KERNEL_AVX2 WITH_KERNEL_SSE42 WITH_OCIO
  WITH_OPENIMAGEDENOISE WITH_PUGIXML WITH_SYSTEM_PUGIXML WITH_TBB _USE_MATH_DEFINES)
if(_flavor STREQUAL "hip")
  list(APPEND _cycles_defs WITH_HIP WITH_HIP_DYNLOAD)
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

set(_cycles_static
  cycles_session cycles_integrator cycles_scene cycles_bvh cycles_subd cycles_device
  cycles_kernel_cpu cycles_graph cycles_util extern_sky)
if(_flavor STREQUAL "hip")
  list(APPEND _cycles_static extern_hipew)
endif()
set(_cycles_link "")
foreach(_l ${_cycles_static})
  list(APPEND _cycles_link "${CYCLES_BUILD}/lib/${_l}.lib")
endforeach()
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
set(_rt_out "${CMAKE_RUNTIME_OUTPUT_DIRECTORY}")
set(_rt_cmds COMMAND ${CMAKE_COMMAND} -E make_directory "${_rt_out}/lib"
             COMMAND ${CMAKE_COMMAND} -E copy_if_different ${_cycles_dlls} "${_rt_out}")
if(_cycles_kernels)
  list(APPEND _rt_cmds COMMAND ${CMAKE_COMMAND} -E copy_if_different ${_cycles_kernels} "${_rt_out}/lib")
endif()
add_custom_target(rs_cycles_runtime ALL ${_rt_cmds}
  COMMENT "Copying Cycles runtime DLLs and kernels to ${_rt_out}" VERBATIM)
add_dependencies(rs_backend_cycles rs_cycles_runtime)
