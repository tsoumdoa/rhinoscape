cmake_minimum_required(VERSION 3.24)
project(rhinoscape_core VERSION 0.1.0 LANGUAGES CXX)

option(RS_WITH_CYCLES "Build the Cycles backend (needs core/src/backends/cycles)" OFF)
option(RS_BUILD_TESTS "Build unit tests" ON)
option(RS_BUILD_TOOLS "Build rscore-cli" ON)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
if(NOT CMAKE_BUILD_TYPE AND NOT CMAKE_CONFIGURATION_TYPES)
  set(CMAKE_BUILD_TYPE Release CACHE STRING "" FORCE)
endif()

# Put every exe and dll in one folder so tests and tools find rhinoscape_core.dll.
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/bin)
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/bin)
set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/lib)

# Optimisation flags are spelled out per config rather than relying on
# CMAKE_CXX_FLAGS_<CONFIG>: in the Ninja + cl Cycles configuration that cache
# entry ends up empty, which silently built "Release" unoptimised.
if(MSVC)
  add_compile_options(/W4 /permissive- /Zc:__cplusplus /utf-8 /EHsc
                      /wd4100 /wd4201 /wd4324
                      "$<$<CONFIG:Release>:/O2;/Ob2;/DNDEBUG>"
                      "$<$<CONFIG:RelWithDebInfo>:/O2;/Ob1;/DNDEBUG>")
  add_compile_definitions(NOMINMAX WIN32_LEAN_AND_MEAN _CRT_SECURE_NO_WARNINGS)
else()
  add_compile_options(-Wall -Wextra -Wno-unused-parameter
                      "$<$<CONFIG:Release>:-O3;-DNDEBUG>"
                      "$<$<CONFIG:RelWithDebInfo>:-O2;-DNDEBUG>")
endif()

# Headers shared by the core and by backends (backend.h lives in src/).
# Backends built in subdirectories (e.g. cycles) link this to get
# <rhinoscape/core.h> and "backend.h".
add_library(rs_core_headers INTERFACE)
target_include_directories(rs_core_headers INTERFACE
  ${CMAKE_CURRENT_SOURCE_DIR}/include
  ${CMAKE_CURRENT_SOURCE_DIR}/src)
target_compile_definitions(rs_core_headers INTERFACE RS_CORE_BUILD)

# All core code as an object library: linked (directly, so its objects are
# included) into the DLL, and into
# the tests and the CLI so they can inspect internals (change flags, BVH stats).
add_library(rs_core_obj OBJECT
  src/api.cpp
  src/parallel.cpp
  src/session.cpp
  src/device_select.cpp
  src/look/look.cpp
  src/look/diagram.cpp
  src/backends/reference/bvh.cpp
  src/backends/reference/reference_backend.cpp)
target_link_libraries(rs_core_obj PUBLIC rs_core_headers)
# Bake the paper height map into the DLL. No runtime dependency on a
# working directory, image codec or external texture search path.
set(RS_PAPER "${CMAKE_CURRENT_SOURCE_DIR}/../assets/paper001.r8")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${RS_PAPER}")
file(READ "${RS_PAPER}" RS_PAPER_HEX HEX)
string(REGEX REPLACE "([0-9a-f][0-9a-f])" "0x\\1," RS_PAPER_DATA "${RS_PAPER_HEX}")
file(GENERATE OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/paper_data.inc" CONTENT "${RS_PAPER_DATA}\n")
target_include_directories(rs_core_obj PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
find_package(Threads REQUIRED)
target_link_libraries(rs_core_obj PUBLIC Threads::Threads)

if(RS_WITH_CYCLES)
  if(EXISTS ${CMAKE_CURRENT_SOURCE_DIR}/src/backends/cycles/CMakeLists.txt)
    add_subdirectory(src/backends/cycles)
    target_link_libraries(rs_core_obj PUBLIC rs_backend_cycles)
    target_compile_definitions(rs_core_obj PUBLIC RS_WITH_CYCLES)
  else()
    message(WARNING "RS_WITH_CYCLES=ON but src/backends/cycles/CMakeLists.txt is missing; building without Cycles")
  endif()
endif()

add_library(rhinoscape_core SHARED)
target_link_libraries(rhinoscape_core PRIVATE rs_core_obj)
target_include_directories(rhinoscape_core PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include)
# Same file name on every toolchain (MinGW/Zig would otherwise add a "lib" prefix).
set_target_properties(rhinoscape_core PROPERTIES OUTPUT_NAME rhinoscape_core PREFIX "" IMPORT_PREFIX "")

if(RS_BUILD_TESTS)
  enable_testing()
  include(FetchContent)
  FetchContent_Declare(doctest
    URL https://github.com/doctest/doctest/archive/refs/tags/v2.4.11.tar.gz
    URL_HASH SHA256=632ed2c05a7f53fa961381497bf8069093f0d6628c5f26286161fbd32a560186
    DOWNLOAD_EXTRACT_TIMESTAMP TRUE
    SOURCE_SUBDIR _header_only_do_not_add) # we only need doctest/doctest.h
  FetchContent_MakeAvailable(doctest)
  add_library(doctest_header INTERFACE)
  target_include_directories(doctest_header INTERFACE ${doctest_SOURCE_DIR})

  add_executable(rs_core_tests
    tests/test_main.cpp
    tests/test_api.cpp
    tests/test_look.cpp
    tests/test_diagram.cpp
    tests/test_reference.cpp
    tests/test_materials.cpp
    tests/test_device_select.cpp
    tests/test_parallel.cpp)
  if(TARGET rs_backend_cycles)
    target_sources(rs_core_tests PRIVATE tests/test_cycles.cpp tests/test_cycles_materials.cpp)
  endif()
  target_link_libraries(rs_core_tests PRIVATE rs_core_obj doctest_header)
  target_include_directories(rs_core_tests PRIVATE tools)

  # Smoke test of the real DLL through the exported C API only.
  add_executable(rs_core_dll_smoke tests/dll_smoke.cpp)
  target_link_libraries(rs_core_dll_smoke PRIVATE rhinoscape_core)

  add_test(NAME rs_core_tests COMMAND rs_core_tests)
  add_test(NAME rs_core_dll_smoke COMMAND rs_core_dll_smoke)
endif()

if(RS_BUILD_TOOLS)
  add_executable(rscore-cli tools/rscore_cli.cpp)
  target_link_libraries(rscore-cli PRIVATE rs_core_obj)
endif()
