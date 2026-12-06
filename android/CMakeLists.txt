cmake_minimum_required(VERSION 3.22)
project(bedd_android LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(ANDROID AND NOT CMAKE_ANDROID_ARCH_ABI AND ANDROID_ABI)
    set(CMAKE_ANDROID_ARCH_ABI "${ANDROID_ABI}")
endif()

set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/manifest.json")
file(READ "${CMAKE_CURRENT_SOURCE_DIR}/manifest.json" BEDD_ANDROID_MANIFEST_JSON)
string(JSON BEDD_ANDROID_MOD_VERSION GET "${BEDD_ANDROID_MANIFEST_JSON}" version)
if(NOT BEDD_ANDROID_MOD_VERSION)
    message(FATAL_ERROR "Failed to read version from ${CMAKE_CURRENT_SOURCE_DIR}/manifest.json")
endif()

include(FetchContent)

# Direct dependency (nlohmann_json) plus preloader_android's transitive dependencies
# (boost_pfr, magic_enum, fmt, lunasvg) declared upfront with SHA256-pinned release
# archives so preloader_android reuses verified tarballs instead of unpinned git clones.
FetchContent_Declare(
    nlohmann_json
    URL https://github.com/nlohmann/json/releases/download/v3.11.3/json.tar.xz
    URL_HASH SHA256=d6c65aca6b1ed68e7a182f4757257b107ae403032760ed6ef121c9d55e81757d
)
FetchContent_Declare(
    boost_pfr
    URL https://github.com/boostorg/pfr/archive/refs/tags/boost-1.88.0.tar.gz
    URL_HASH SHA256=56104541553dddb94079f66376a38b965cb2d9fc3e3b15fc0ea0fbfdfc56a6e6
)
FetchContent_Declare(
    magic_enum
    URL https://github.com/Neargye/magic_enum/archive/refs/tags/v0.9.7.tar.gz
    URL_HASH SHA256=b403d3dad4ef542fdc3024fa37d3a6cedb4ad33c72e31b6d9bab89dcaf69edf7
)
FetchContent_Declare(
    fmt
    URL https://github.com/fmtlib/fmt/archive/refs/tags/11.2.0.tar.gz
    URL_HASH SHA256=bc23066d87ab3168f27cef3e97d545fa63314f5c79df5ea444d41d56f962c6af
)
FetchContent_Declare(
    lunasvg
    URL https://github.com/sammycage/lunasvg/archive/refs/tags/v3.5.0.tar.gz
    URL_HASH SHA256=1abf1472ee6c4d19797916e8cc3c2e4b628e0d81178ffac60bdb0d457e32c690
    EXCLUDE_FROM_ALL
)

FetchContent_Declare(
    preloader_android
    GIT_REPOSITORY https://github.com/LiteLDev/preloader-android.git
    GIT_TAG 99c0ae753a4623b8482dde6f4d59cf442283375d # v0.2.2
)

set(JSON_BuildTests OFF CACHE BOOL "" FORCE)
set(JSON_Install OFF CACHE BOOL "" FORCE)
FetchContent_MakeAvailable(nlohmann_json preloader_android)

# fmt 11.2.0 (pulled by preloader_android) calls unqualified malloc/free in fmt/format.h
# without including <stdlib.h>, which fails under NDK r30 / libc++ 21 transitive-header pruning.
if(TARGET fmt)
    target_compile_options(fmt PRIVATE
        $<$<CXX_COMPILER_ID:Clang,GNU>:-include>
        $<$<CXX_COMPILER_ID:Clang,GNU>:stdlib.h>
    )
endif()

add_library(bedd_android_core STATIC
    PosixWsServer.cpp
    MiniPng.cpp
    MiniJpeg.cpp
    SymbolProbe.cpp
    OreUiAndroid.cpp
    GameAnchors.cpp
    UiJsonAndroid.cpp
    BeddGameOps.cpp
    BeddNetOps.cpp
    BeddRpc.cpp
)
set_target_properties(bedd_android_core PROPERTIES POSITION_INDEPENDENT_CODE ON)
target_include_directories(bedd_android_core PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}")
target_compile_definitions(bedd_android_core PUBLIC
    BEDD_ANDROID_MOD_VERSION="${BEDD_ANDROID_MOD_VERSION}"
)
target_link_libraries(bedd_android_core PUBLIC nlohmann_json::nlohmann_json dl z)
if(ANDROID)
    target_link_libraries(bedd_android_core PUBLIC log)
endif()
target_compile_options(bedd_android_core PRIVATE
    -Wall
    -Wextra
    -fvisibility=hidden
    -fvisibility-inlines-hidden
    $<$<CONFIG:Release>:-O3>
)

# Android Native Mod: libbedd_android.so
add_library(bedd_android SHARED
    BeddAndroidMod.cpp
)
target_link_libraries(bedd_android
    PRIVATE
    bedd_android_core
    preloader
    dl
    log
)
target_compile_options(bedd_android PRIVATE
    -Wall
    -Wextra
    -fvisibility=hidden
    -fvisibility-inlines-hidden
    $<$<CONFIG:Release>:-O3>
)
target_link_options(bedd_android PRIVATE
    -Wl,-z,max-page-size=16384
    -Wl,-z,common-page-size=16384
    -Wl,--exclude-libs,ALL
)

# Standalone arm64-v8a test binary (no libpreloader.so dependency)
add_executable(bedd_android_selftest
    BeddSelftestMain.cpp
)
target_link_libraries(bedd_android_selftest
    PRIVATE
    bedd_android_core
    log
)
target_compile_options(bedd_android_selftest PRIVATE
    -Wall
    -Wextra
)
target_link_options(bedd_android_selftest PRIVATE
    -Wl,-z,max-page-size=16384
    -Wl,-z,common-page-size=16384
)

# Package .levipack (ZIP containing bedd_android/manifest.json + bedd_android/libbedd_android.so)
set(LEVIPACK_STAGE_DIR "${CMAKE_BINARY_DIR}/levipack_stage")
set(LEVIPACK_OUTPUT "${CMAKE_BINARY_DIR}/bedd_android-${BEDD_ANDROID_MOD_VERSION}-arm64-v8a.levipack")

add_custom_command(
    OUTPUT "${LEVIPACK_OUTPUT}"
    DEPENDS bedd_android "${CMAKE_CURRENT_SOURCE_DIR}/manifest.json"
    COMMAND "${CMAKE_COMMAND}" -E rm -rf "${LEVIPACK_STAGE_DIR}"
    COMMAND "${CMAKE_COMMAND}" -E make_directory "${LEVIPACK_STAGE_DIR}/bedd_android"
    COMMAND "${CMAKE_COMMAND}" -E copy_if_different
        "${CMAKE_CURRENT_SOURCE_DIR}/manifest.json"
        "${LEVIPACK_STAGE_DIR}/bedd_android/manifest.json"
    COMMAND "${CMAKE_COMMAND}" -E copy_if_different
        "$<TARGET_FILE:bedd_android>"
        "${LEVIPACK_STAGE_DIR}/bedd_android/libbedd_android.so"
    COMMAND "${CMAKE_COMMAND}" -E chdir "${LEVIPACK_STAGE_DIR}"
        "${CMAKE_COMMAND}" -E tar cf "${LEVIPACK_OUTPUT}" --format=zip bedd_android
    COMMENT "Packaging ${LEVIPACK_OUTPUT}"
    VERBATIM
)

add_custom_target(bedd_android_levipack ALL DEPENDS "${LEVIPACK_OUTPUT}")
