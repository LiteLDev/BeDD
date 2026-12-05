cmake_minimum_required(VERSION 3.22)
project(bedd_android LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(ANDROID AND NOT CMAKE_ANDROID_ARCH_ABI AND ANDROID_ABI)
    set(CMAKE_ANDROID_ARCH_ABI "${ANDROID_ABI}")
endif()

include(FetchContent)

FetchContent_Declare(
    nlohmann_json
    URL https://github.com/nlohmann/json/releases/download/v3.11.3/json.tar.xz
)
FetchContent_Declare(
    boost_pfr
    URL https://github.com/boostorg/pfr/archive/refs/tags/boost-1.88.0.tar.gz
)
FetchContent_Declare(
    magic_enum
    URL https://github.com/Neargye/magic_enum/archive/refs/tags/v0.9.7.tar.gz
)
FetchContent_Declare(
    fmt
    URL https://github.com/fmtlib/fmt/archive/refs/tags/11.2.0.tar.gz
)
FetchContent_Declare(
    lunasvg
    URL https://github.com/sammycage/lunasvg/archive/refs/tags/v3.5.0.tar.gz
    EXCLUDE_FROM_ALL
)

FetchContent_Declare(
    preloader_android
    GIT_REPOSITORY https://github.com/LiteLDev/preloader-android.git
    GIT_TAG 0.2.2
    GIT_SHALLOW TRUE
)

set(JSON_BuildTests OFF CACHE BOOL "" FORCE)
set(JSON_Install OFF CACHE BOOL "" FORCE)
FetchContent_MakeAvailable(nlohmann_json preloader_android)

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
set(LEVIPACK_OUTPUT "${CMAKE_BINARY_DIR}/bedd_android-0.1.0-arm64-v8a.levipack")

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
