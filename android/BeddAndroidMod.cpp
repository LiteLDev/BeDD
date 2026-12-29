#include "InitWorker.h"
#include "BeddGameOps.h"
#include "BeddNetOps.h"
#include "BeddRpc.h"
#include "MiniJpeg.h"
#include "MiniPng.h"
#include "OreUiAndroid.h"
#include "PosixWsServer.h"
#include "SymbolProbe.h"

#include <dlfcn.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstddef>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <vector>

#include <nlohmann/json.hpp>
#include <pl/Input.hpp>
#include <pl/Logger.hpp>
#include <pl/Mod.hpp>
#include <pl/memory/Hook.hpp>

namespace {

using EglSwapBuffersFn           = unsigned int (*)(void*, void*);
using EglQuerySurfaceFn          = unsigned int (*)(void*, void*, int, int*);
using EglGetCurrentContextFn     = void* (*)();
using GlReadPixelsFn             = void (*)(int, int, int, int, unsigned int, unsigned int, void*);
using GlGetIntegervFn            = void (*)(unsigned int, int*);
using GlGetStringFn              = unsigned char const* (*)(unsigned int);
using GlPixelStoreiFn            = void (*)(unsigned int, int);
using GlGenFramebuffersFn        = void (*)(int, unsigned int*);
using GlDeleteFramebuffersFn     = void (*)(int, unsigned int const*);
using GlBindFramebufferFn        = void (*)(unsigned int, unsigned int);
using GlCheckFramebufferStatusFn = unsigned int (*)(unsigned int);
using GlGenRenderbuffersFn       = void (*)(int, unsigned int*);
using GlDeleteRenderbuffersFn    = void (*)(int, unsigned int const*);
using GlBindRenderbufferFn       = void (*)(unsigned int, unsigned int);
using GlRenderbufferStorageFn    = void (*)(unsigned int, unsigned int, int, int);
using GlFramebufferRenderbufferFn = void (*)(unsigned int, unsigned int, unsigned int, unsigned int);
using GlBlitFramebufferFn        = void (*)(int, int, int, int, int, int, int, int, unsigned int, unsigned int);
using GlGenBuffersFn             = void (*)(int, unsigned int*);
using GlDeleteBuffersFn          = void (*)(int, unsigned int const*);
using GlBindBufferFn             = void (*)(unsigned int, unsigned int);
using GlBufferDataFn             = void (*)(unsigned int, ptrdiff_t, void const*, unsigned int);
using GlMapBufferRangeFn         = void* (*)(unsigned int, ptrdiff_t, ptrdiff_t, unsigned int);
using GlUnmapBufferFn            = unsigned char (*)(unsigned int);
using GlGetErrorFn               = unsigned int (*)();
using GlIsEnabledFn              = unsigned char (*)(unsigned int);
using GlEnableFn                 = void (*)(unsigned int);
using GlDisableFn                = void (*)(unsigned int);
using GlFenceSyncFn              = void* (*)(unsigned int, unsigned int);
using GlClientWaitSyncFn         = unsigned int (*)(void*, unsigned int, uint64_t);
using GlDeleteSyncFn             = void (*)(void*);

constexpr int          kEglWidth                  = 0x3057;
constexpr int          kEglHeight                 = 0x3056;
constexpr unsigned int kGlRgba                    = 0x1908u;
constexpr unsigned int kGlRgba8                   = 0x8058u;
constexpr unsigned int kGlUnsignedByte            = 0x1401u;
constexpr unsigned int kGlVersion                 = 0x1F02u;
constexpr unsigned int kGlPackRowLength           = 0x0D02u;
constexpr unsigned int kGlPackSkipRows            = 0x0D03u;
constexpr unsigned int kGlPackSkipPixels          = 0x0D04u;
constexpr unsigned int kGlPackAlignment           = 0x0D05u;
constexpr unsigned int kGlScissorTest             = 0x0C11u;
constexpr unsigned int kGlColorBufferBit          = 0x00004000u;
constexpr unsigned int kGlNearest                 = 0x2600u;
constexpr unsigned int kGlLinear                  = 0x2601u;
constexpr unsigned int kGlFramebuffer             = 0x8D40u;
constexpr unsigned int kGlFramebufferBinding      = 0x8CA6u;
constexpr unsigned int kGlRenderbuffer            = 0x8D41u;
constexpr unsigned int kGlRenderbufferBinding     = 0x8CA7u;
constexpr unsigned int kGlColorAttachment0        = 0x8CE0u;
constexpr unsigned int kGlFramebufferComplete     = 0x8CD5u;
constexpr unsigned int kGlReadFramebuffer         = 0x8CA8u;
constexpr unsigned int kGlDrawFramebuffer         = 0x8CA9u;
constexpr unsigned int kGlReadFramebufferBinding  = 0x8CAAu;
constexpr unsigned int kGlDrawFramebufferBinding  = 0x8CA6u;
constexpr unsigned int kGlPixelPackBuffer         = 0x88EBu;
constexpr unsigned int kGlPixelPackBufferBinding  = 0x88EDu;
constexpr unsigned int kGlStreamRead              = 0x88E1u;
constexpr unsigned int kGlMapReadBit              = 0x0001u;
constexpr unsigned int                   kGlSyncGpuCommandsComplete = 0x9117u;
[[maybe_unused]] constexpr unsigned int  kGlAlreadySignaled         = 0x911Au;
constexpr unsigned int                   kGlTimeoutExpired          = 0x911Bu;
[[maybe_unused]] constexpr unsigned int  kGlConditionSatisfied      = 0x911Cu;
[[maybe_unused]] constexpr unsigned int  kGlWaitFailed              = 0x911Du;
constexpr int          kStreamPboCount            = 3;
constexpr size_t       kFpsRingCapacity           = 512u;
constexpr int64_t      kFpsWindowUs               = 1'000'000;
constexpr int64_t      kFpsStaleUs                = 2'000'000;

std::atomic<uint64_t> gEglFrames{0};
std::atomic<uint64_t> gTouchCount{0};
std::atomic<uint64_t> gKeyCount{0};
std::atomic<int>      gClientWidth{0};
std::atomic<int>      gClientHeight{0};
std::atomic<bool>     gEnabled{false};
std::atomic<bool>     gEglHooked{false};
std::atomic<bool>     gInputHooked{false};
std::atomic<bool>     gAudioMuted{false};

void*              gOrigEglSwapBuffers = nullptr;
std::atomic<void*> gEglQuerySurface{nullptr};
std::atomic<void*> gEglGetCurrentContext{nullptr};
std::atomic<void*> gGlReadPixels{nullptr};
std::atomic<void*> gGlGetIntegerv{nullptr};
std::atomic<void*> gGlGetString{nullptr};
std::atomic<void*> gGlPixelStorei{nullptr};
std::atomic<void*> gGlGenFramebuffers{nullptr};
std::atomic<void*> gGlDeleteFramebuffers{nullptr};
std::atomic<void*> gGlBindFramebuffer{nullptr};
std::atomic<void*> gGlCheckFramebufferStatus{nullptr};
std::atomic<void*> gGlGenRenderbuffers{nullptr};
std::atomic<void*> gGlDeleteRenderbuffers{nullptr};
std::atomic<void*> gGlBindRenderbuffer{nullptr};
std::atomic<void*> gGlRenderbufferStorage{nullptr};
std::atomic<void*> gGlFramebufferRenderbuffer{nullptr};
std::atomic<void*> gGlBlitFramebuffer{nullptr};
std::atomic<void*> gGlGenBuffers{nullptr};
std::atomic<void*> gGlDeleteBuffers{nullptr};
std::atomic<void*> gGlBindBuffer{nullptr};
std::atomic<void*> gGlBufferData{nullptr};
std::atomic<void*> gGlMapBufferRange{nullptr};
std::atomic<void*> gGlUnmapBuffer{nullptr};
std::atomic<void*> gGlGetError{nullptr};
std::atomic<void*> gGlIsEnabled{nullptr};
std::atomic<void*> gGlEnable{nullptr};
std::atomic<void*> gGlDisable{nullptr};
std::atomic<void*> gGlFenceSync{nullptr};
std::atomic<void*> gGlClientWaitSync{nullptr};
std::atomic<void*> gGlDeleteSync{nullptr};
std::atomic<bool>  gLazyGlResolved{false};

// Frame sync + rolling 1-second FPS ring buffer
std::mutex                            gFrameMutex;
std::condition_variable               gFrameCv;
std::array<int64_t, kFpsRingCapacity> gFpsRingUs{};
size_t                                gFpsHead  = 0;
size_t                                gFpsCount = 0;

// In-process EGL glReadPixels capture synchronization
std::mutex              gCaptureRequestMutex; // Held only by RPC threads
std::mutex              gCaptureMutex;        // Shared briefly with EGL thread when capture is pending
std::condition_variable gCaptureCv;
std::atomic<bool>       gCapturePending{false};
bool                    gCaptureDone = false;
bool                    gCaptureOk   = false;
int                     gCaptureW    = 0;
int                     gCaptureH    = 0;
std::vector<uint8_t>    gCaptureBuf;
std::string             gCaptureErr;

// High-framerate preview streaming state (GLES 3.0 FBO + triple-PBO + fence sync + background JPEG encoder)
struct StreamSubscriber {
    std::weak_ptr<bedd::ws::Connection> conn;
    int                                 fps      = 30;
    int                                 maxWidth = 640;
    int                                 quality  = 75;
};

struct StreamFrameStaging {
    std::vector<uint8_t> rgba;
    int                  width          = 0;
    int                  height         = 0;
    int                  origWidth      = 0;
    int                  origHeight     = 0;
    int                  targetMaxW     = 640;
    bool                 needsDownscale = false;
    bool                 ready          = false;
};

struct StreamGlFuncs {
    bool                        loaded         = false;
    bool                        hasGles3       = false;
    GlReadPixelsFn              readPixels     = nullptr;
    GlGetIntegervFn             getInt         = nullptr;
    GlGetStringFn               getString      = nullptr;
    GlPixelStoreiFn             pixelStore     = nullptr;
    GlGenFramebuffersFn         genFbo         = nullptr;
    GlDeleteFramebuffersFn      delFbo         = nullptr;
    GlBindFramebufferFn         bindFbo        = nullptr;
    GlCheckFramebufferStatusFn  checkFbo       = nullptr;
    GlGenRenderbuffersFn        genRbo         = nullptr;
    GlDeleteRenderbuffersFn     delRbo         = nullptr;
    GlBindRenderbufferFn        bindRbo        = nullptr;
    GlRenderbufferStorageFn     rboStore       = nullptr;
    GlFramebufferRenderbufferFn fboRbo         = nullptr;
    GlBlitFramebufferFn         blitFbo        = nullptr;
    GlGenBuffersFn              genBuf         = nullptr;
    GlDeleteBuffersFn           delBuf         = nullptr;
    GlBindBufferFn              bindBuf        = nullptr;
    GlBufferDataFn              bufData        = nullptr;
    GlMapBufferRangeFn          mapRange       = nullptr;
    GlUnmapBufferFn             unmapBuf       = nullptr;
    GlGetErrorFn                getErr         = nullptr;
    GlIsEnabledFn               isEnabled      = nullptr;
    GlEnableFn                  enable         = nullptr;
    GlDisableFn                 disable        = nullptr;
    GlFenceSyncFn               fenceSync      = nullptr;
    GlClientWaitSyncFn          clientWaitSync = nullptr;
    GlDeleteSyncFn              deleteSync     = nullptr;
};

struct StreamGlState {
    void*                                     context           = nullptr;
    bool                                      isGles3Context    = false;
    bool                                      glesVersionProbed = false;
    int                                       width             = 0;
    int                                       height            = 0;
    int                                       lastSrcW          = 0;
    int                                       lastSrcH          = 0;
    unsigned int                              fbo               = 0;
    unsigned int                              rbo               = 0;
    std::array<unsigned int, kStreamPboCount> pbos              = {0u, 0u, 0u};
    std::array<void*, kStreamPboCount>        pboSyncs          = {nullptr, nullptr, nullptr};
    std::array<bool, kStreamPboCount>         pboPending        = {false, false, false};
    std::array<int, kStreamPboCount>          pboWidth          = {0, 0, 0};
    std::array<int, kStreamPboCount>          pboHeight         = {0, 0, 0};
    std::array<int, kStreamPboCount>          pboOrigWidth      = {0, 0, 0};
    std::array<int, kStreamPboCount>          pboOrigHeight     = {0, 0, 0};
    int                                       writeIdx          = 0;
    int                                       readIdx           = 0;
    int                                       pendingCount      = 0;
    unsigned int                              blitFilter        = kGlLinear;
    bool                                      blitVerified      = false;
    bool                                      pboReady          = false;
    bool                                      pboFailed         = false;
    int64_t                                   nextCaptureUs     = 0;
    StreamGlFuncs                             gl;
};

std::mutex                                     gStreamSubMutex;
std::unordered_map<uint64_t, StreamSubscriber> gStreamSubscribers;
std::atomic<int>                               gStreamSubscriberCount{0};
std::atomic<int>                               gStreamTargetFps{30};
std::atomic<int>                               gStreamTargetMaxWidth{640};
std::atomic<int>                               gStreamTargetQuality{75};
std::atomic<bool>                              gStreamPboActive{false};
std::atomic<uint64_t>                          gStreamFramesSent{0};

std::mutex              gStreamFrameMutex;
std::condition_variable gStreamFrameCv;
StreamFrameStaging      gStreamStaging;
std::atomic<bool>       gStreamStagingReady{false};
std::atomic<bool>       gStreamThreadStop{false};
std::mutex              gStreamThreadMutex;
std::thread             gStreamEncoderThread;

int64_t steadyNowUs() {
    return std::chrono::duration_cast<std::chrono::microseconds>(
               std::chrono::steady_clock::now().time_since_epoch()
    )
        .count();
}

void* resolveSymbol(char const* name, std::initializer_list<char const*> fallbackLibs) {
    if (void* sym = ::dlsym(RTLD_DEFAULT, name)) {
        return sym;
    }
    for (char const* libName : fallbackLibs) {
        if (void* handle = ::dlopen(libName, RTLD_NOLOAD | RTLD_NOW)) {
            void* sym = ::dlsym(handle, name);
            ::dlclose(handle);
            if (sym) return sym;
        }
    }
    return nullptr;
}

void resolveOneSymbol(std::atomic<void*>& slot, char const* name, std::initializer_list<char const*> libs) {
    if (!slot.load(std::memory_order_acquire)) {
        if (void* sym = resolveSymbol(name, libs)) {
            slot.store(sym, std::memory_order_release);
        }
    }
}

void resolveEglAndGlSymbols() {
    resolveOneSymbol(gEglQuerySurface, "eglQuerySurface", {"libEGL.so"});
    resolveOneSymbol(gEglGetCurrentContext, "eglGetCurrentContext", {"libEGL.so"});

    auto const glLibs = {"libGLESv3.so", "libGLESv2.so", "libEGL.so"};
    resolveOneSymbol(gGlReadPixels, "glReadPixels", glLibs);
    resolveOneSymbol(gGlGetIntegerv, "glGetIntegerv", glLibs);
    resolveOneSymbol(gGlGetString, "glGetString", glLibs);
    resolveOneSymbol(gGlPixelStorei, "glPixelStorei", glLibs);
    resolveOneSymbol(gGlGenFramebuffers, "glGenFramebuffers", glLibs);
    resolveOneSymbol(gGlDeleteFramebuffers, "glDeleteFramebuffers", glLibs);
    resolveOneSymbol(gGlBindFramebuffer, "glBindFramebuffer", glLibs);
    resolveOneSymbol(gGlCheckFramebufferStatus, "glCheckFramebufferStatus", glLibs);
    resolveOneSymbol(gGlGenRenderbuffers, "glGenRenderbuffers", glLibs);
    resolveOneSymbol(gGlDeleteRenderbuffers, "glDeleteRenderbuffers", glLibs);
    resolveOneSymbol(gGlBindRenderbuffer, "glBindRenderbuffer", glLibs);
    resolveOneSymbol(gGlRenderbufferStorage, "glRenderbufferStorage", glLibs);
    resolveOneSymbol(gGlFramebufferRenderbuffer, "glFramebufferRenderbuffer", glLibs);
    resolveOneSymbol(gGlBlitFramebuffer, "glBlitFramebuffer", glLibs);
    resolveOneSymbol(gGlGenBuffers, "glGenBuffers", glLibs);
    resolveOneSymbol(gGlDeleteBuffers, "glDeleteBuffers", glLibs);
    resolveOneSymbol(gGlBindBuffer, "glBindBuffer", glLibs);
    resolveOneSymbol(gGlBufferData, "glBufferData", glLibs);
    resolveOneSymbol(gGlMapBufferRange, "glMapBufferRange", glLibs);
    resolveOneSymbol(gGlUnmapBuffer, "glUnmapBuffer", glLibs);
    resolveOneSymbol(gGlGetError, "glGetError", glLibs);
    resolveOneSymbol(gGlIsEnabled, "glIsEnabled", glLibs);
    resolveOneSymbol(gGlEnable, "glEnable", glLibs);
    resolveOneSymbol(gGlDisable, "glDisable", glLibs);
    resolveOneSymbol(gGlFenceSync, "glFenceSync", glLibs);
    resolveOneSymbol(gGlClientWaitSync, "glClientWaitSync", glLibs);
    resolveOneSymbol(gGlDeleteSync, "glDeleteSync", glLibs);
}

void recomputeStreamTargetsLocked() {
    int maxFps = 0;
    int maxW   = 0;
    int maxQ   = 0;
    for (auto it = gStreamSubscribers.begin(); it != gStreamSubscribers.end();) {
        auto sp = it->second.conn.lock();
        if (!sp || sp->closed()) {
            it = gStreamSubscribers.erase(it);
            continue;
        }
        maxFps = std::max(maxFps, it->second.fps);
        maxW   = std::max(maxW, it->second.maxWidth);
        maxQ   = std::max(maxQ, it->second.quality);
        ++it;
    }

    int const count = static_cast<int>(gStreamSubscribers.size());
    if (count > 0) {
        gStreamTargetFps.store(std::clamp(maxFps, 1, 60), std::memory_order_relaxed);
        gStreamTargetMaxWidth.store(std::clamp(maxW, 160, 1920), std::memory_order_relaxed);
        gStreamTargetQuality.store(std::clamp(maxQ, 20, 95), std::memory_order_relaxed);
    } else {
        gStreamTargetFps.store(30, std::memory_order_relaxed);
        gStreamTargetMaxWidth.store(640, std::memory_order_relaxed);
        gStreamTargetQuality.store(75, std::memory_order_relaxed);
    }
    gStreamSubscriberCount.store(count, std::memory_order_release);
}

void removeStreamSubscriber(uint64_t connId) {
    std::lock_guard lock(gStreamSubMutex);
    if (gStreamSubscribers.erase(connId) > 0) {
        recomputeStreamTargetsLocked();
    }
}

nlohmann::json handleStreamRpc(nlohmann::json const& req, std::shared_ptr<bedd::ws::Connection> const& conn) {
    std::string action = "status";
    if (req.contains("action") && !req["action"].is_null()) {
        if (!req["action"].is_string()) {
            return {
                {"ok",    false                         },
                {"code",  "bad_request"                 },
                {"error", "stream action must be string"},
            };
        }
        action = req["action"].get<std::string>();
    }

    if (action == "start" || action == "subscribe") {
        if (!conn) {
            return {
                {"ok",    false                      },
                {"code",  "bad_request"              },
                {"error", "missing client connection"},
            };
        }

        int fps      = 30;
        int maxWidth = 640;
        int quality  = 75;

        if (req.contains("fps") && !req["fps"].is_null()) {
            if (!req["fps"].is_number()) {
                return {
                    {"ok",    false                  },
                    {"code",  "bad_request"          },
                    {"error", "fps must be a number" },
                };
            }
            fps = std::clamp(req["fps"].get<int>(), 1, 60);
        }
        if (req.contains("maxWidth") && !req["maxWidth"].is_null()) {
            if (!req["maxWidth"].is_number()) {
                return {
                    {"ok",    false                       },
                    {"code",  "bad_request"               },
                    {"error", "maxWidth must be a number" },
                };
            }
            maxWidth = std::clamp(req["maxWidth"].get<int>(), 160, 1920);
        }
        if (req.contains("quality") && !req["quality"].is_null()) {
            if (!req["quality"].is_number()) {
                return {
                    {"ok",    false                      },
                    {"code",  "bad_request"              },
                    {"error", "quality must be a number" },
                };
            }
            quality = std::clamp(req["quality"].get<int>(), 20, 95);
        }

        int subscribers = 0;
        {
            std::lock_guard lock(gStreamSubMutex);
            gStreamSubscribers[conn->id()] = StreamSubscriber{conn, fps, maxWidth, quality};
            recomputeStreamTargetsLocked();
            subscribers = static_cast<int>(gStreamSubscribers.size());
        }

        return {
            {"ok",          true       },
            {"streaming",   true       },
            {"fps",         fps        },
            {"maxWidth",    maxWidth   },
            {"quality",     quality    },
            {"format",      "jpeg"     },
            {"magic",       "BDFR"     },
            {"subscribers", subscribers},
        };
    }

    if (action == "stop" || action == "unsubscribe") {
        int subscribers = 0;
        {
            std::lock_guard lock(gStreamSubMutex);
            if (conn) {
                gStreamSubscribers.erase(conn->id());
            }
            recomputeStreamTargetsLocked();
            subscribers = static_cast<int>(gStreamSubscribers.size());
        }
        return {
            {"ok",          true       },
            {"streaming",   false      },
            {"subscribers", subscribers},
        };
    }

    if (action == "status") {
        int subscribers = 0;
        {
            std::lock_guard lock(gStreamSubMutex);
            recomputeStreamTargetsLocked();
            subscribers = static_cast<int>(gStreamSubscribers.size());
        }
        return {
            {"ok",          true                                                  },
            {"streaming",   subscribers > 0                                       },
            {"subscribers", subscribers                                           },
            {"fps",         gStreamTargetFps.load(std::memory_order_relaxed)      },
            {"maxWidth",    gStreamTargetMaxWidth.load(std::memory_order_relaxed) },
            {"quality",     gStreamTargetQuality.load(std::memory_order_relaxed)  },
            {"pboActive",   gStreamPboActive.load(std::memory_order_relaxed)      },
            {"framesSent",  gStreamFramesSent.load(std::memory_order_relaxed)     },
        };
    }

    return {
        {"ok",    false                  },
        {"code",  "bad_request"          },
        {"error", "unknown stream action"},
    };
}

void computeStreamTargetSize(int srcW, int srcH, int maxWidth, int& dstW, int& dstH) {
    if (srcW <= 0 || srcH <= 0) {
        dstW = 0;
        dstH = 0;
        return;
    }
    if (maxWidth > 0 && srcW > maxWidth) {
        dstW = maxWidth;
        dstH = static_cast<int>(
            std::lround(static_cast<double>(srcH) * static_cast<double>(dstW) / static_cast<double>(srcW))
        );
    } else {
        dstW = srcW;
        dstH = srcH;
    }
    if (srcW >= 2) {
        dstW = std::clamp(dstW & ~1, 2, srcW);
    } else {
        dstW = srcW;
    }
    if (srcH >= 2) {
        dstH = std::clamp(dstH & ~1, 2, srcH);
    } else {
        dstH = srcH;
    }
}

bool probeIsGles3Context(GlGetStringFn getStringFn) {
    if (!getStringFn) {
        return false;
    }
    unsigned char const* raw = getStringFn(kGlVersion);
    if (!raw) {
        return false;
    }
    std::string_view const     ver(reinterpret_cast<char const*>(raw));
    constexpr std::string_view kPrefix = "OpenGL ES ";
    size_t const               pos     = ver.find(kPrefix);
    if (pos == std::string_view::npos) {
        return false;
    }
    size_t i = pos + kPrefix.size();
    if (i >= ver.size() || ver[i] < '0' || ver[i] > '9') {
        return false;
    }
    int major = 0;
    while (i < ver.size() && ver[i] >= '0' && ver[i] <= '9') {
        if (major < 100) {
            major = major * 10 + (ver[i] - '0');
        }
        ++i;
    }
    return major >= 3;
}

void populateStreamGlFuncs(StreamGlFuncs& gl) {
    if (gl.loaded) {
        return;
    }
    gl.readPixels     = reinterpret_cast<GlReadPixelsFn>(gGlReadPixels.load(std::memory_order_acquire));
    gl.getInt         = reinterpret_cast<GlGetIntegervFn>(gGlGetIntegerv.load(std::memory_order_acquire));
    gl.getString      = reinterpret_cast<GlGetStringFn>(gGlGetString.load(std::memory_order_acquire));
    gl.pixelStore     = reinterpret_cast<GlPixelStoreiFn>(gGlPixelStorei.load(std::memory_order_acquire));
    gl.genFbo         = reinterpret_cast<GlGenFramebuffersFn>(gGlGenFramebuffers.load(std::memory_order_acquire));
    gl.delFbo         = reinterpret_cast<GlDeleteFramebuffersFn>(gGlDeleteFramebuffers.load(std::memory_order_acquire));
    gl.bindFbo        = reinterpret_cast<GlBindFramebufferFn>(gGlBindFramebuffer.load(std::memory_order_acquire));
    gl.checkFbo       = reinterpret_cast<GlCheckFramebufferStatusFn>(gGlCheckFramebufferStatus.load(std::memory_order_acquire));
    gl.genRbo         = reinterpret_cast<GlGenRenderbuffersFn>(gGlGenRenderbuffers.load(std::memory_order_acquire));
    gl.delRbo         = reinterpret_cast<GlDeleteRenderbuffersFn>(gGlDeleteRenderbuffers.load(std::memory_order_acquire));
    gl.bindRbo        = reinterpret_cast<GlBindRenderbufferFn>(gGlBindRenderbuffer.load(std::memory_order_acquire));
    gl.rboStore       = reinterpret_cast<GlRenderbufferStorageFn>(gGlRenderbufferStorage.load(std::memory_order_acquire));
    gl.fboRbo         = reinterpret_cast<GlFramebufferRenderbufferFn>(gGlFramebufferRenderbuffer.load(std::memory_order_acquire));
    gl.blitFbo        = reinterpret_cast<GlBlitFramebufferFn>(gGlBlitFramebuffer.load(std::memory_order_acquire));
    gl.genBuf         = reinterpret_cast<GlGenBuffersFn>(gGlGenBuffers.load(std::memory_order_acquire));
    gl.delBuf         = reinterpret_cast<GlDeleteBuffersFn>(gGlDeleteBuffers.load(std::memory_order_acquire));
    gl.bindBuf        = reinterpret_cast<GlBindBufferFn>(gGlBindBuffer.load(std::memory_order_acquire));
    gl.bufData        = reinterpret_cast<GlBufferDataFn>(gGlBufferData.load(std::memory_order_acquire));
    gl.mapRange       = reinterpret_cast<GlMapBufferRangeFn>(gGlMapBufferRange.load(std::memory_order_acquire));
    gl.unmapBuf       = reinterpret_cast<GlUnmapBufferFn>(gGlUnmapBuffer.load(std::memory_order_acquire));
    gl.getErr         = reinterpret_cast<GlGetErrorFn>(gGlGetError.load(std::memory_order_acquire));
    gl.isEnabled      = reinterpret_cast<GlIsEnabledFn>(gGlIsEnabled.load(std::memory_order_acquire));
    gl.enable         = reinterpret_cast<GlEnableFn>(gGlEnable.load(std::memory_order_acquire));
    gl.disable        = reinterpret_cast<GlDisableFn>(gGlDisable.load(std::memory_order_acquire));
    gl.fenceSync      = reinterpret_cast<GlFenceSyncFn>(gGlFenceSync.load(std::memory_order_acquire));
    gl.clientWaitSync = reinterpret_cast<GlClientWaitSyncFn>(gGlClientWaitSync.load(std::memory_order_acquire));
    gl.deleteSync     = reinterpret_cast<GlDeleteSyncFn>(gGlDeleteSync.load(std::memory_order_acquire));

    gl.hasGles3 = gl.readPixels && gl.getInt && gl.pixelStore && gl.genFbo && gl.delFbo && gl.bindFbo && gl.checkFbo
               && gl.genRbo && gl.delRbo && gl.bindRbo && gl.rboStore && gl.fboRbo && gl.blitFbo && gl.genBuf
               && gl.delBuf && gl.bindBuf && gl.bufData && gl.mapRange && gl.unmapBuf && gl.getErr;
    gl.loaded   = (gl.readPixels != nullptr);
}

bool hasAnyStreamGlResources(StreamGlState const& st) {
    if (st.pboReady || st.fbo != 0u || st.rbo != 0u) {
        return true;
    }
    for (int i = 0; i < kStreamPboCount; ++i) {
        if (st.pbos[static_cast<size_t>(i)] != 0u || st.pboSyncs[static_cast<size_t>(i)] != nullptr) {
            return true;
        }
    }
    return false;
}

void destroyStreamGlResources(StreamGlState& st, bool deleteOnGl) {
    if (deleteOnGl) {
        auto delSyncFn = st.gl.deleteSync
                           ? st.gl.deleteSync
                           : reinterpret_cast<GlDeleteSyncFn>(gGlDeleteSync.load(std::memory_order_acquire));
        if (delSyncFn) {
            for (void* sync : st.pboSyncs) {
                if (sync != nullptr) {
                    delSyncFn(sync);
                }
            }
        }
        bool const hasAnyPbo = std::any_of(st.pbos.begin(), st.pbos.end(), [](unsigned int id) { return id != 0u; });
        if (hasAnyPbo) {
            auto fn = st.gl.delBuf
                        ? st.gl.delBuf
                        : reinterpret_cast<GlDeleteBuffersFn>(gGlDeleteBuffers.load(std::memory_order_acquire));
            if (fn) {
                fn(kStreamPboCount, st.pbos.data());
            }
        }
        if (st.rbo != 0u) {
            auto fn = st.gl.delRbo
                        ? st.gl.delRbo
                        : reinterpret_cast<GlDeleteRenderbuffersFn>(gGlDeleteRenderbuffers.load(std::memory_order_acquire));
            if (fn) {
                fn(1, &st.rbo);
            }
        }
        if (st.fbo != 0u) {
            auto fn = st.gl.delFbo
                        ? st.gl.delFbo
                        : reinterpret_cast<GlDeleteFramebuffersFn>(gGlDeleteFramebuffers.load(std::memory_order_acquire));
            if (fn) {
                fn(1, &st.fbo);
            }
        }
    }
    st.fbo = 0u;
    st.rbo = 0u;
    st.pbos.fill(0u);
    st.pboSyncs.fill(nullptr);
    st.pboPending.fill(false);
    st.pboWidth.fill(0);
    st.pboHeight.fill(0);
    st.pboOrigWidth.fill(0);
    st.pboOrigHeight.fill(0);
    st.writeIdx     = 0;
    st.readIdx      = 0;
    st.pendingCount = 0;
    st.width        = 0;
    st.height       = 0;
    st.lastSrcW     = 0;
    st.lastSrcH     = 0;
    st.blitFilter   = kGlLinear;
    st.blitVerified = false;
    st.pboReady     = false;
}

void streamEncoderLoop() {
    std::vector<uint8_t>                               workRgba;
    std::vector<uint8_t>                               scaledRgba;
    std::vector<uint8_t>                               packetBuf;
    std::vector<std::shared_ptr<bedd::ws::Connection>> targets;
    std::vector<uint64_t>                              deadIds;

    while (!gStreamThreadStop.load(std::memory_order_acquire)) {
        int  w              = 0;
        int  h              = 0;
        int  origW          = 0;
        int  origH          = 0;
        int  targetMaxW     = 640;
        bool needsDownscale = false;

        {
            std::unique_lock lock(gStreamFrameMutex);
            gStreamFrameCv.wait(lock, []() {
                return gStreamStaging.ready || gStreamThreadStop.load(std::memory_order_acquire);
            });
            if (gStreamThreadStop.load(std::memory_order_acquire)) {
                break;
            }
            workRgba.swap(gStreamStaging.rgba);
            w                    = gStreamStaging.width;
            h                    = gStreamStaging.height;
            origW                = gStreamStaging.origWidth;
            origH                = gStreamStaging.origHeight;
            targetMaxW           = gStreamStaging.targetMaxW;
            needsDownscale       = gStreamStaging.needsDownscale;
            gStreamStaging.ready = false;
            gStreamStagingReady.store(false, std::memory_order_release);
        }

        if (gStreamSubscriberCount.load(std::memory_order_acquire) <= 0) {
            continue;
        }
        if (w <= 0 || h <= 0 || workRgba.size() < static_cast<size_t>(w) * static_cast<size_t>(h) * 4u) {
            continue;
        }

        uint8_t const* encPtr = workRgba.data();
        int            encW   = w;
        int            encH   = h;
        if (needsDownscale && targetMaxW > 0 && w > targetMaxW) {
            bedd::android::downscaleNearestRgba(workRgba, w, h, targetMaxW, scaledRgba, encW, encH);
            encPtr = scaledRgba.data();
        }

        int const quality = std::clamp(gStreamTargetQuality.load(std::memory_order_relaxed), 20, 95);

        packetBuf.resize(16u);
        packetBuf[0] = 'B';
        packetBuf[1] = 'D';
        packetBuf[2] = 'F';
        packetBuf[3] = 'R';
        packetBuf[4] = 1u; // version
        packetBuf[5] = 1u; // format: 1 = JPEG
        auto writeLe16 = [](uint8_t* p, uint16_t v) {
            p[0] = static_cast<uint8_t>(v & 0xFFu);
            p[1] = static_cast<uint8_t>((v >> 8) & 0xFFu);
        };
        writeLe16(packetBuf.data() + 6, static_cast<uint16_t>(std::clamp(encW, 0, 65535)));
        writeLe16(packetBuf.data() + 8, static_cast<uint16_t>(std::clamp(encH, 0, 65535)));
        writeLe16(packetBuf.data() + 10, static_cast<uint16_t>(std::clamp(origW, 0, 65535)));
        writeLe16(packetBuf.data() + 12, static_cast<uint16_t>(std::clamp(origH, 0, 65535)));
        writeLe16(packetBuf.data() + 14, 0u); // flags

        if (!bedd::encodeJpegRgbaInto(encPtr, encW, encH, quality, /*flipVertical=*/true, packetBuf)
            || packetBuf.size() <= 16u) {
            continue;
        }

        targets.clear();
        deadIds.clear();
        {
            std::lock_guard lock(gStreamSubMutex);
            bool            pruned = false;
            for (auto it = gStreamSubscribers.begin(); it != gStreamSubscribers.end();) {
                auto sp = it->second.conn.lock();
                if (!sp || sp->closed()) {
                    it     = gStreamSubscribers.erase(it);
                    pruned = true;
                } else {
                    targets.push_back(std::move(sp));
                    ++it;
                }
            }
            if (pruned) {
                recomputeStreamTargetsLocked();
            }
        }

        if (targets.empty()) {
            continue;
        }

        std::string_view const packetView(reinterpret_cast<char const*>(packetBuf.data()), packetBuf.size());
        bool                   sentAny = false;
        for (auto const& conn : targets) {
            bool dropped = false;
            if (conn->closed() || !conn->sendBinaryStream(packetView, /*maxStallMs=*/300, &dropped)) {
                deadIds.push_back(conn->id());
            } else if (!dropped) {
                sentAny = true;
            }
        }

        if (sentAny) {
            gStreamFramesSent.fetch_add(1, std::memory_order_relaxed);
        }

        if (!deadIds.empty()) {
            std::lock_guard lock(gStreamSubMutex);
            for (uint64_t id : deadIds) {
                gStreamSubscribers.erase(id);
            }
            recomputeStreamTargetsLocked();
        }
    }
}

void startStreamEncoderThread() {
    std::lock_guard lock(gStreamThreadMutex);
    gStreamThreadStop.store(false, std::memory_order_release);
    if (gStreamEncoderThread.joinable()) {
        return;
    }
    gStreamEncoderThread = std::thread(&streamEncoderLoop);
}

void stopStreamEncoderThread() {
    {
        std::lock_guard lock(gStreamSubMutex);
        gStreamSubscribers.clear();
        recomputeStreamTargetsLocked();
    }
    {
        std::lock_guard lock(gStreamFrameMutex);
        gStreamStaging.ready = false;
        gStreamStagingReady.store(false, std::memory_order_release);
        gStreamStaging.rgba.clear();
        gStreamThreadStop.store(true, std::memory_order_release);
    }
    gStreamFrameCv.notify_all();

    std::lock_guard lock(gStreamThreadMutex);
    if (gStreamEncoderThread.joinable()) {
        gStreamEncoderThread.join();
    }
}

void handleStreamCaptureOnEglThread(int surfaceW, int surfaceH) {
    thread_local StreamGlState st;

    auto eglGetCtxFn =
        reinterpret_cast<EglGetCurrentContextFn>(gEglGetCurrentContext.load(std::memory_order_acquire));
    void* const curCtx = eglGetCtxFn ? eglGetCtxFn() : nullptr;

    if (gStreamSubscriberCount.load(std::memory_order_acquire) <= 0) {
        if (hasAnyStreamGlResources(st)) {
            destroyStreamGlResources(st, curCtx != nullptr && curCtx == st.context);
        }
        st.nextCaptureUs = 0;
        st.pboFailed     = false;
        gStreamPboActive.store(false, std::memory_order_relaxed);
        return;
    }

    int const srcW = surfaceW > 0 ? surfaceW : gClientWidth.load(std::memory_order_relaxed);
    int const srcH = surfaceH > 0 ? surfaceH : gClientHeight.load(std::memory_order_relaxed);
    if (srcW <= 0 || srcH <= 0) {
        return;
    }

    if (curCtx != st.context) {
        destroyStreamGlResources(st, false);
        st.context           = curCtx;
        st.isGles3Context    = false;
        st.glesVersionProbed = false;
        st.pboFailed         = false;
        st.nextCaptureUs     = 0;
    }
    if (eglGetCtxFn != nullptr && curCtx == nullptr) {
        return;
    }

    populateStreamGlFuncs(st.gl);
    if (!st.glesVersionProbed && st.gl.getString) {
        st.isGles3Context    = probeIsGles3Context(st.gl.getString);
        st.glesVersionProbed = true;
    }

    int64_t const nowUs      = steadyNowUs();
    int const     targetFps  = std::clamp(gStreamTargetFps.load(std::memory_order_relaxed), 1, 60);
    int64_t const intervalUs = 1'000'000LL / targetFps;
    if (st.nextCaptureUs > nowUs + intervalUs + 5000LL) {
        st.nextCaptureUs = nowUs;
    }
    bool const dueForCapture = (st.nextCaptureUs == 0) || (nowUs + 2500LL >= st.nextCaptureUs);

    // If not yet due to kick a new capture and no pending PBOs can be harvested, skip all GL state work.
    if (!dueForCapture && (!st.pboReady || st.pboFailed || st.pendingCount <= 0)) {
        return;
    }

    int const maxWidth = std::clamp(gStreamTargetMaxWidth.load(std::memory_order_relaxed), 160, 1920);
    int       dstW     = 0;
    int       dstH     = 0;
    computeStreamTargetSize(srcW, srcH, maxWidth, dstW, dstH);
    if (dstW <= 0 || dstH <= 0) {
        return;
    }

    auto const& gl         = st.gl;
    bool const  hasGles3   = gl.hasGles3 && st.isGles3Context;
    bool const  savedGles3 = hasGles3;

    // Save GL state and restore unconditionally on scope exit
    int           prevReadFbo       = 0;
    int           prevDrawFbo       = 0;
    int           prevFbo           = 0;
    bool          savedGles2Fbo     = false;
    int           prevPbo           = 0;
    int           prevPackAlign     = 4;
    int           prevPackRowLength = 0;
    int           prevPackSkipRows  = 0;
    int           prevPackSkipPix   = 0;
    unsigned char prevScissor       = 0u;
    if (savedGles3) {
        gl.getInt(kGlReadFramebufferBinding, &prevReadFbo);
        gl.getInt(kGlDrawFramebufferBinding, &prevDrawFbo);
        gl.getInt(kGlPixelPackBufferBinding, &prevPbo);
        gl.getInt(kGlPackRowLength, &prevPackRowLength);
        gl.getInt(kGlPackSkipRows, &prevPackSkipRows);
        gl.getInt(kGlPackSkipPixels, &prevPackSkipPix);
    } else if (gl.getInt && gl.bindFbo) {
        gl.getInt(kGlFramebufferBinding, &prevFbo);
        savedGles2Fbo = true;
    }
    if (gl.getInt) {
        gl.getInt(kGlPackAlignment, &prevPackAlign);
    }
    if (gl.isEnabled) {
        prevScissor = gl.isEnabled(kGlScissorTest);
    }

    struct GlStateGuard {
        bool                savedGles3;
        bool                savedGles2Fbo;
        unsigned char       prevScissor;
        int                 prevReadFbo;
        int                 prevDrawFbo;
        int                 prevFbo;
        int                 prevPbo;
        int                 prevPackAlign;
        int                 prevPackRowLength;
        int                 prevPackSkipRows;
        int                 prevPackSkipPix;
        GlEnableFn          enableFn;
        GlBindBufferFn      bindBufFn;
        GlBindFramebufferFn bindFboFn;
        GlPixelStoreiFn     pixelStoreFn;

        ~GlStateGuard() {
            if (prevScissor && enableFn) {
                enableFn(kGlScissorTest);
            }
            if (savedGles3) {
                if (bindBufFn) {
                    bindBufFn(kGlPixelPackBuffer, static_cast<unsigned int>(prevPbo));
                }
                if (bindFboFn) {
                    bindFboFn(kGlReadFramebuffer, static_cast<unsigned int>(prevReadFbo));
                    bindFboFn(kGlDrawFramebuffer, static_cast<unsigned int>(prevDrawFbo));
                }
                if (pixelStoreFn) {
                    pixelStoreFn(kGlPackRowLength, prevPackRowLength);
                    pixelStoreFn(kGlPackSkipRows, prevPackSkipRows);
                    pixelStoreFn(kGlPackSkipPixels, prevPackSkipPix);
                }
            } else if (savedGles2Fbo && bindFboFn) {
                bindFboFn(kGlFramebuffer, static_cast<unsigned int>(prevFbo));
            }
            if (pixelStoreFn) {
                pixelStoreFn(kGlPackAlignment, prevPackAlign);
            }
        }
    } guard{savedGles3,
            savedGles2Fbo,
            prevScissor,
            prevReadFbo,
            prevDrawFbo,
            prevFbo,
            prevPbo,
            prevPackAlign,
            prevPackRowLength,
            prevPackSkipRows,
            prevPackSkipPix,
            gl.enable,
            gl.bindBuf,
            gl.bindFbo,
            gl.pixelStore};

    if (hasGles3 && !st.pboFailed && dueForCapture) {
        if (!st.pboReady || st.width != dstW || st.height != dstH) {
            if (hasAnyStreamGlResources(st)) {
                destroyStreamGlResources(st, true);
            }

            // Drain any pre-existing GL errors before checking our setup
            for (int i = 0; i < 16 && gl.getErr() != 0u; ++i) {
            }

            int prevRbo = 0;
            gl.getInt(kGlRenderbufferBinding, &prevRbo);

            gl.genFbo(1, &st.fbo);
            gl.genRbo(1, &st.rbo);
            gl.bindRbo(kGlRenderbuffer, st.rbo);
            gl.rboStore(kGlRenderbuffer, kGlRgba8, dstW, dstH);
            gl.bindFbo(kGlFramebuffer, st.fbo);
            gl.fboRbo(kGlFramebuffer, kGlColorAttachment0, kGlRenderbuffer, st.rbo);
            unsigned int const fboStatus = gl.checkFbo(kGlFramebuffer);
            gl.bindRbo(kGlRenderbuffer, static_cast<unsigned int>(prevRbo));

            size_t const byteSize = static_cast<size_t>(dstW) * static_cast<size_t>(dstH) * 4u;
            gl.genBuf(kStreamPboCount, st.pbos.data());
            for (int i = 0; i < kStreamPboCount; ++i) {
                gl.bindBuf(kGlPixelPackBuffer, st.pbos[static_cast<size_t>(i)]);
                gl.bufData(kGlPixelPackBuffer, static_cast<ptrdiff_t>(byteSize), nullptr, kGlStreamRead);
            }

            unsigned int const glErr = gl.getErr();
            bool const         allPbosOk =
                st.pbos[0] != 0u && st.pbos[1] != 0u && st.pbos[2] != 0u;
            if (fboStatus == kGlFramebufferComplete && glErr == 0u && st.fbo != 0u && st.rbo != 0u && allPbosOk) {
                st.width        = dstW;
                st.height       = dstH;
                st.lastSrcW     = srcW;
                st.lastSrcH     = srcH;
                st.writeIdx     = 0;
                st.readIdx      = 0;
                st.pendingCount = 0;
                st.pboPending.fill(false);
                st.pboSyncs.fill(nullptr);
                st.blitFilter   = kGlLinear;
                st.blitVerified = false;
                st.pboReady     = true;
                gStreamPboActive.store(true, std::memory_order_relaxed);
            } else {
                destroyStreamGlResources(st, true);
                st.pboFailed = true;
                gStreamPboActive.store(false, std::memory_order_relaxed);
            }
        }
    }

    auto advanceCapturePacing = [&]() {
        if (st.nextCaptureUs == 0 || st.nextCaptureUs + 2 * intervalUs < nowUs) {
            st.nextCaptureUs = nowUs + intervalUs;
        } else {
            st.nextCaptureUs += intervalUs;
        }
    };
    bool paced = false;

    if (st.pboReady && !st.pboFailed) {
        // Step A: non-blocking harvest of oldest completed PBO (runs even when !dueForCapture)
        size_t const rIdx = static_cast<size_t>(st.readIdx);
        if (st.pboPending[rIdx]) {
            bool canHarvest   = false;
            bool dropSlotOnly = false;

            if (st.pboSyncs[rIdx] != nullptr && gl.clientWaitSync) {
                unsigned int const waitRes = gl.clientWaitSync(st.pboSyncs[rIdx], 0u, 0ULL);
                if (waitRes == kGlTimeoutExpired) {
                    // GPU has not finished DMA yet; do NOT stall the EGL thread.
                    canHarvest = false;
                } else {
                    if (gl.deleteSync) {
                        gl.deleteSync(st.pboSyncs[rIdx]);
                    }
                    st.pboSyncs[rIdx] = nullptr;
                    if (waitRes == kGlWaitFailed) {
                        dropSlotOnly = true;
                    } else {
                        canHarvest = true;
                    }
                }
            } else {
                // Fallback when glFenceSync is unavailable: require 2-frame lag before mapping.
                canHarvest = (st.pendingCount >= 2);
            }

            if (dropSlotOnly) {
                st.pboPending[rIdx] = false;
                st.readIdx          = (st.readIdx + 1) % kStreamPboCount;
                if (st.pendingCount > 0) --st.pendingCount;
            } else if (canHarvest) {
                if (gStreamStagingReady.load(std::memory_order_acquire)) {
                    // Backpressure: encoder has not consumed previous frame yet; skip mapping/memcpy.
                    st.pboPending[rIdx] = false;
                    st.readIdx          = (st.readIdx + 1) % kStreamPboCount;
                    if (st.pendingCount > 0) --st.pendingCount;
                } else {
                    int const    frameW    = st.pboWidth[rIdx];
                    int const    frameH    = st.pboHeight[rIdx];
                    int const    origW     = st.pboOrigWidth[rIdx];
                    int const    origH     = st.pboOrigHeight[rIdx];
                    size_t const readBytes = static_cast<size_t>(frameW) * static_cast<size_t>(frameH) * 4u;

                    gl.bindBuf(kGlPixelPackBuffer, st.pbos[rIdx]);
                    void* mapped = gl.mapRange(kGlPixelPackBuffer, 0, static_cast<ptrdiff_t>(readBytes), kGlMapReadBit);
                    if (mapped != nullptr) {
                        {
                            std::lock_guard lock(gStreamFrameMutex);
                            gStreamStaging.rgba.resize(readBytes);
                            std::memcpy(gStreamStaging.rgba.data(), mapped, readBytes);
                            gStreamStaging.width          = frameW;
                            gStreamStaging.height         = frameH;
                            gStreamStaging.origWidth      = origW;
                            gStreamStaging.origHeight     = origH;
                            gStreamStaging.targetMaxW     = maxWidth;
                            gStreamStaging.needsDownscale = false;
                            gStreamStaging.ready          = true;
                            gStreamStagingReady.store(true, std::memory_order_release);
                        }
                        gStreamFrameCv.notify_one();
                        (void)gl.unmapBuf(kGlPixelPackBuffer);
                    }
                    st.pboPending[rIdx] = false;
                    st.readIdx          = (st.readIdx + 1) % kStreamPboCount;
                    if (st.pendingCount > 0) --st.pendingCount;
                }
            }
        }

        if (!dueForCapture) {
            return;
        }

        size_t const wIdx = static_cast<size_t>(st.writeIdx);
        if (st.pboPending[wIdx]) {
            // All 3 PBO slots are still in flight on the GPU; skip kicking a new capture this frame.
            return;
        }

        advanceCapturePacing();
        paced = true;

        // Step B: hardware-accelerated downsample from default backbuffer -> FBO
        if (prevScissor && gl.disable) {
            gl.disable(kGlScissorTest);
        }
        gl.bindFbo(kGlReadFramebuffer, 0u);
        gl.bindFbo(kGlDrawFramebuffer, st.fbo);

        if (srcW != st.lastSrcW || srcH != st.lastSrcH) {
            st.lastSrcW     = srcW;
            st.lastSrcH     = srcH;
            st.blitFilter   = kGlLinear;
            st.blitVerified = false;
        }

        if (!st.blitVerified) {
            for (int i = 0; i < 16 && gl.getErr() != 0u; ++i) {
            }
            gl.blitFbo(0, 0, srcW, srcH, 0, 0, dstW, dstH, kGlColorBufferBit, st.blitFilter);
            unsigned int blitErr = gl.getErr();
            if (blitErr != 0u && st.blitFilter == kGlLinear) {
                st.blitFilter = kGlNearest;
                gl.blitFbo(0, 0, srcW, srcH, 0, 0, dstW, dstH, kGlColorBufferBit, kGlNearest);
                blitErr = gl.getErr();
            }
            if (blitErr != 0u) {
                destroyStreamGlResources(st, true);
                st.pboFailed = true;
                gStreamPboActive.store(false, std::memory_order_relaxed);
            } else {
                st.blitVerified = true;
            }
        } else {
            gl.blitFbo(0, 0, srcW, srcH, 0, 0, dstW, dstH, kGlColorBufferBit, st.blitFilter);
        }

        if (!st.pboFailed) {
            // Step C: kick async DMA readback from FBO into current PBO and record fence sync
            gl.bindFbo(kGlReadFramebuffer, st.fbo);
            gl.bindBuf(kGlPixelPackBuffer, st.pbos[wIdx]);
            gl.pixelStore(kGlPackAlignment, 1);
            gl.pixelStore(kGlPackRowLength, 0);
            gl.pixelStore(kGlPackSkipRows, 0);
            gl.pixelStore(kGlPackSkipPixels, 0);
            gl.readPixels(0, 0, dstW, dstH, kGlRgba, kGlUnsignedByte, nullptr);

            if (st.pboSyncs[wIdx] != nullptr && gl.deleteSync) {
                gl.deleteSync(st.pboSyncs[wIdx]);
                st.pboSyncs[wIdx] = nullptr;
            }
            if (gl.fenceSync) {
                st.pboSyncs[wIdx] = gl.fenceSync(kGlSyncGpuCommandsComplete, 0u);
            }

            st.pboWidth[wIdx]      = dstW;
            st.pboHeight[wIdx]     = dstH;
            st.pboOrigWidth[wIdx]  = srcW;
            st.pboOrigHeight[wIdx] = srcH;
            st.pboPending[wIdx]    = true;
            st.writeIdx            = (st.writeIdx + 1) % kStreamPboCount;
            ++st.pendingCount;
            return;
        }
    }

    // Fallback path: sync glReadPixels from default backbuffer; encoder thread downscales off-thread
    gStreamPboActive.store(false, std::memory_order_relaxed);
    if (!dueForCapture || !gl.readPixels) {
        return;
    }
    if (gStreamStagingReady.load(std::memory_order_acquire)) {
        return;
    }
    if (!paced) {
        advanceCapturePacing();
    }
    if (savedGles3) {
        gl.bindBuf(kGlPixelPackBuffer, 0u);
        gl.bindFbo(kGlReadFramebuffer, 0u);
        gl.pixelStore(kGlPackRowLength, 0);
        gl.pixelStore(kGlPackSkipRows, 0);
        gl.pixelStore(kGlPackSkipPixels, 0);
    } else if (savedGles2Fbo && gl.bindFbo) {
        gl.bindFbo(kGlFramebuffer, 0u);
    }
    if (gl.pixelStore) {
        gl.pixelStore(kGlPackAlignment, 1);
    }

    thread_local std::vector<uint8_t> fallbackBuf;
    size_t const                      srcBytes = static_cast<size_t>(srcW) * static_cast<size_t>(srcH) * 4u;
    fallbackBuf.resize(srcBytes);
    gl.readPixels(0, 0, srcW, srcH, kGlRgba, kGlUnsignedByte, fallbackBuf.data());

    {
        std::lock_guard lock(gStreamFrameMutex);
        gStreamStaging.rgba.swap(fallbackBuf);
        gStreamStaging.width          = srcW;
        gStreamStaging.height         = srcH;
        gStreamStaging.origWidth      = srcW;
        gStreamStaging.origHeight     = srcH;
        gStreamStaging.targetMaxW     = maxWidth;
        gStreamStaging.needsDownscale = (srcW > maxWidth);
        gStreamStaging.ready          = true;
        gStreamStagingReady.store(true, std::memory_order_release);
    }
    gStreamFrameCv.notify_one();
}

void flipRowsVerticalInPlace(uint8_t* rgba, int width, int height) {
    size_t const         stride = static_cast<size_t>(width) * 4u;
    std::vector<uint8_t> tmp(stride);
    for (int y = 0; y < height / 2; ++y) {
        uint8_t* top = rgba + static_cast<size_t>(y) * stride;
        uint8_t* bot = rgba + static_cast<size_t>(height - 1 - y) * stride;
        std::memcpy(tmp.data(), top, stride);
        std::memcpy(top, bot, stride);
        std::memcpy(bot, tmp.data(), stride);
    }
}

void recordFrameAndNotify() {
    int64_t const nowUs = steadyNowUs();
    {
        std::lock_guard lock(gFrameMutex);
        gEglFrames.fetch_add(1, std::memory_order_acq_rel);
        if (gFpsCount == kFpsRingCapacity) {
            gFpsHead = (gFpsHead + 1u) % kFpsRingCapacity;
            --gFpsCount;
        }
        size_t const tail = (gFpsHead + gFpsCount) % kFpsRingCapacity;
        gFpsRingUs[tail]  = nowUs;
        ++gFpsCount;

        while (gFpsCount > 1u && (nowUs - gFpsRingUs[gFpsHead]) > kFpsWindowUs) {
            gFpsHead = (gFpsHead + 1u) % kFpsRingCapacity;
            --gFpsCount;
        }
    }
    gFrameCv.notify_all();
}

double computeCurrentFps() {
    int64_t const nowUs = steadyNowUs();
    std::lock_guard lock(gFrameMutex);
    if (gFpsCount == 0u) return 0.0;

    size_t const  lastIdx = (gFpsHead + gFpsCount - 1u) % kFpsRingCapacity;
    int64_t const lastUs  = gFpsRingUs[lastIdx];
    if ((nowUs - lastUs) > kFpsStaleUs) {
        return 0.0;
    }

    while (gFpsCount > 1u && (nowUs - gFpsRingUs[gFpsHead]) > kFpsWindowUs) {
        gFpsHead = (gFpsHead + 1u) % kFpsRingCapacity;
        --gFpsCount;
    }

    if (gFpsCount < 2u) {
        return (nowUs - lastUs) <= kFpsWindowUs ? 1.0 : 0.0;
    }

    int64_t const firstUs = gFpsRingUs[gFpsHead];
    int64_t const spanUs  = std::max<int64_t>(lastUs - firstUs, nowUs - lastUs);
    if (spanUs <= 0) return 0.0;

    double const fps = (static_cast<double>(gFpsCount - 1u) * 1'000'000.0) / static_cast<double>(spanUs);
    return std::round(fps * 10.0) / 10.0;
}

void handlePendingCaptureOnEglThread(int surfaceW, int surfaceH) {
    std::lock_guard lock(gCaptureMutex);
    if (!gCapturePending.load(std::memory_order_relaxed)) {
        return;
    }

    int const w = surfaceW > 0 ? surfaceW : gClientWidth.load(std::memory_order_relaxed);
    int const h = surfaceH > 0 ? surfaceH : gClientHeight.load(std::memory_order_relaxed);
    auto readPixelsFn = reinterpret_cast<GlReadPixelsFn>(gGlReadPixels.load(std::memory_order_acquire));

    if (!readPixelsFn) {
        gCaptureOk  = false;
        gCaptureErr = "glReadPixels symbol unavailable";
    } else if (w <= 0 || h <= 0) {
        gCaptureOk  = false;
        gCaptureErr = "EGL surface dimensions unavailable";
    } else {
        size_t const bytes = static_cast<size_t>(w) * static_cast<size_t>(h) * 4u;
        gCaptureBuf.resize(bytes);

        auto getIntFn     = reinterpret_cast<GlGetIntegervFn>(gGlGetIntegerv.load(std::memory_order_acquire));
        auto pixelStoreFn = reinterpret_cast<GlPixelStoreiFn>(gGlPixelStorei.load(std::memory_order_acquire));
        int  prevAlign    = 4;
        bool changedAlign = false;
        if (getIntFn && pixelStoreFn) {
            getIntFn(kGlPackAlignment, &prevAlign);
            if (prevAlign > 4) {
                pixelStoreFn(kGlPackAlignment, 4);
                changedAlign = true;
            }
        }

        readPixelsFn(0, 0, w, h, kGlRgba, kGlUnsignedByte, gCaptureBuf.data());

        if (changedAlign) {
            pixelStoreFn(kGlPackAlignment, prevAlign);
        }

        flipRowsVerticalInPlace(gCaptureBuf.data(), w, h);
        gCaptureW  = w;
        gCaptureH  = h;
        gCaptureOk = true;
    }

    gCapturePending.store(false, std::memory_order_release);
    gCaptureDone = true;
    gCaptureCv.notify_all();
}

unsigned int eglSwapBuffersDetour(void* dpy, void* surface) {
    if (gEnabled.load(std::memory_order_relaxed)) {
        if (!gLazyGlResolved.load(std::memory_order_acquire)) {
            if (!gLazyGlResolved.exchange(true, std::memory_order_acq_rel)) {
                resolveEglAndGlSymbols();
            }
        }

        int w = 0;
        int h = 0;
        if (auto queryFn = reinterpret_cast<EglQuerySurfaceFn>(gEglQuerySurface.load(std::memory_order_acquire))) {
            if (dpy != nullptr && surface != nullptr) {
                if (queryFn(dpy, surface, kEglWidth, &w) != 0u && w > 0) {
                    gClientWidth.store(w, std::memory_order_relaxed);
                }
                if (queryFn(dpy, surface, kEglHeight, &h) != 0u && h > 0) {
                    gClientHeight.store(h, std::memory_order_relaxed);
                }
            }
        }

        if (gCapturePending.load(std::memory_order_acquire)) {
            handlePendingCaptureOnEglThread(w, h);
        }

        handleStreamCaptureOnEglThread(w, h);
    }

    auto orig = reinterpret_cast<EglSwapBuffersFn>(__atomic_load_n(&gOrigEglSwapBuffers, __ATOMIC_ACQUIRE));
    unsigned int const result = orig ? orig(dpy, surface) : 0u;

    if (gEnabled.load(std::memory_order_relaxed)) {
        recordFrameAndNotify();
    }
    return result;
}

bedd::android::FrameWaitResult waitNextEglFrame(int timeoutMs) {
    bedd::android::FrameWaitResult res;
    if (!gEglHooked.load(std::memory_order_acquire)) {
        res.ok           = true;
        res.waitedFrames = 0;
        res.eglFrames    = gEglFrames.load(std::memory_order_relaxed);
        res.timedOut     = false;
        return res;
    }

    std::unique_lock lock(gFrameMutex);
    uint64_t const   startFrames = gEglFrames.load(std::memory_order_acquire);
    bool const       advanced    = gFrameCv.wait_for(lock, std::chrono::milliseconds(timeoutMs), [&]() {
        return !gEnabled.load(std::memory_order_acquire)
            || gEglFrames.load(std::memory_order_acquire) > startFrames;
    });
    uint64_t const   endFrames   = gEglFrames.load(std::memory_order_acquire);
    res.ok                       = true;
    res.eglFrames                = endFrames;
    res.waitedFrames             = endFrames > startFrames ? (endFrames - startFrames) : 0ULL;
    res.timedOut                 = !advanced || res.waitedFrames == 0ULL;
    return res;
}

bool captureEglFrame(
    int                   timeoutMs,
    std::vector<uint8_t>& outRgba,
    int&                  outW,
    int&                  outH,
    std::string&          outError
) {
    if (!gEglHooked.load(std::memory_order_acquire)) {
        outError = "eglSwapBuffers hook is not installed";
        return false;
    }
    if (!gGlReadPixels.load(std::memory_order_acquire)) {
        resolveEglAndGlSymbols();
    }
    if (!gGlReadPixels.load(std::memory_order_acquire)) {
        outError = "glReadPixels symbol unavailable";
        return false;
    }

    std::lock_guard reqLock(gCaptureRequestMutex);
    std::unique_lock lock(gCaptureMutex);
    gCaptureDone = false;
    gCaptureOk   = false;
    gCaptureW    = 0;
    gCaptureH    = 0;
    gCaptureErr.clear();
    gCaptureBuf.clear();
    gCapturePending.store(true, std::memory_order_release);

    bool const completed = gCaptureCv.wait_for(lock, std::chrono::milliseconds(timeoutMs), [&]() {
        return gCaptureDone || !gEnabled.load(std::memory_order_acquire);
    });

    if (!completed || !gCaptureDone) {
        gCapturePending.store(false, std::memory_order_release);
        outError = "timed out waiting for EGL swap frame";
        return false;
    }
    if (!gCaptureOk) {
        outError = gCaptureErr.empty() ? "EGL glReadPixels capture failed" : gCaptureErr;
        return false;
    }

    outRgba = std::move(gCaptureBuf);
    outW    = gCaptureW;
    outH    = gCaptureH;
    return true;
}

bedd::android::AudioMuteResult setAudioMutedBestEffort(bool muted) {
    gAudioMuted.store(muted, std::memory_order_release);

    bedd::android::AudioMuteResult res;
    res.muted = muted;
    res.mode  = "state-only";

    if (void* fmodHandle = ::dlopen("libfmod.so", RTLD_NOLOAD | RTLD_NOW)) {
        res.fmodLoaded = true;
        void* cSym     = ::dlsym(fmodHandle, "FMOD_ChannelGroup_SetMute");
        void* cppSym   = ::dlsym(fmodHandle, "_ZN4FMOD12ChannelGroup7setMuteEb");
        void* sysSym   = ::dlsym(fmodHandle, "FMOD_System_GetMasterChannelGroup");
        res.fmodSymbolFound = (cSym != nullptr || cppSym != nullptr || sysSym != nullptr);
        ::dlclose(fmodHandle);
    }
    return res;
}

int readConfiguredPort(std::filesystem::path const& configDir) {
    constexpr int   kDefaultPort = 29132;
    auto const      cfgPath      = configDir / "config.json";
    std::error_code ec;
    if (!std::filesystem::exists(cfgPath, ec) || ec) {
        return kDefaultPort;
    }
    try {
        std::ifstream ifs(cfgPath, std::ios::binary);
        if (!ifs) return kDefaultPort;
        nlohmann::json j = nlohmann::json::parse(ifs);
        if (j.is_object() && j.contains("wsPort") && j["wsPort"].is_number_integer()) {
            int p = j["wsPort"].get<int>();
            if (p >= 0 && p <= 65535) return p;
        }
    } catch (...) {
    }
    return kDefaultPort;
}

class BeddAndroidMod {
public:
    bool load(pl::mod::ModContext& ctx) {
        ctx.logger().info("BeDD Android {} loaded (modRoot={})", bedd::android::kModVersion, ctx.modRootPath().string());
        return true;
    }

    ~BeddAndroidMod() { shutdownAll(); }

    bool enable(pl::mod::ModContext& ctx) {
        std::lock_guard lifecycle(mLifecycle);
        if (gEnabled.load(std::memory_order_acquire)) return !mStopRequested.load();
        try {
            if (enableLocked(ctx)) return true;
        } catch (...) {
            shutdownLocked();
            throw;
        }
        shutdownLocked();
        return false;
    }

private:
    bool enableLocked(pl::mod::ModContext& ctx) {
        auto& log = ctx.logger();
        mInit.prepare();
        gEnabled.store(true, std::memory_order_release);
        gLazyGlResolved.store(false, std::memory_order_release);

        if (!gInputHooked.exchange(true, std::memory_order_acq_rel)) {
            pl::input::registerTouchCallback([](pl::input::TouchEvent const&) -> bool {
                if (gEnabled.load(std::memory_order_relaxed)) {
                    gTouchCount.fetch_add(1, std::memory_order_relaxed);
                }
                return false;
            });
            pl::input::registerKeyCallback([](pl::input::KeyEvent const&) -> bool {
                if (gEnabled.load(std::memory_order_relaxed)) {
                    gKeyCount.fetch_add(1, std::memory_order_relaxed);
                }
                return false;
            });
        }

        installEglHook(log);
        installOreUiHooks(log);
        startStreamEncoderThread();

        int const   requestedPort = readConfiguredPort(ctx.configDir());
        std::string token         = bedd::ws::newToken();
        std::string startedAtIso  = bedd::android::formatIso8601UtcNow();
        auto        state         = std::make_shared<bedd::android::RuntimeState>();
        state->runtime            = "preloader-android";
        state->startedAt          = std::chrono::steady_clock::now();
        state->getPort            = [this]() { return mServer.port(); };
        state->eglFrames          = &gEglFrames;
        state->touchCount         = &gTouchCount;
        state->keyCount           = &gKeyCount;
        state->eglHooked          = &gEglHooked;
        state->inputHooked        = &gInputHooked;
        state->onCloseRequested   = [this]() { triggerAsyncStop(); };

        state->callbacks.getClientSize = []() {
            return bedd::android::ClientSize{
                gClientWidth.load(std::memory_order_relaxed),
                gClientHeight.load(std::memory_order_relaxed),
            };
        };
        state->callbacks.getFps        = []() { return computeCurrentFps(); };
        state->callbacks.waitNextFrame = [](int timeoutMs) { return waitNextEglFrame(timeoutMs); };
        state->callbacks.captureFrame  = [](int                   timeoutMs,
                                           std::vector<uint8_t>& outRgba,
                                           int&                  outW,
                                           int&                  outH,
                                           std::string&          outError) {
            return captureEglFrame(timeoutMs, outRgba, outW, outH, outError);
        };
        state->callbacks.setAudioMuted  = [](bool muted) { return setAudioMutedBestEffort(muted); };
        state->callbacks.probeSymbols   = []() { return bedd::android::probeLoadedSymbols(); };
        state->callbacks.getOreUiStatus = []() { return bedd::android::oreUi().getStatus(); };
        state->callbacks.runOreUi       = [](std::string const& urlFilter, int timeoutMs, int maxNodes, int maxText) {
            return bedd::android::oreUi().run(urlFilter, timeoutMs, maxNodes, maxText);
        };
        state->callbacks.getGameOpsStatus = [this]() {
            if (auto reason = mInit.reason()) {
                bedd::android::GameOpsStatus st;
                st.reason = reason;
                return st;
            }
            return bedd::android::gameOps().getStatus();
        };
        state->callbacks.getAnchorsSummary = [this]() {
            if (auto reason = mInit.reason()) {
                return nlohmann::json{{"initialized", false}, {"reason", reason}};
            }
            return bedd::android::gameOps().getAnchorsSummaryJson();
        };
        state->callbacks.getAnchorsDetail = [this]() {
            if (auto reason = mInit.reason()) {
                return nlohmann::json{{"initialized", false}, {"reason", reason}};
            }
            return bedd::android::gameOps().getAnchorsJson();
        };
        state->callbacks.runWorld     = [](nlohmann::json const& req) { return bedd::android::gameOps().opWorld(req); };
        state->callbacks.runSlot      = [](nlohmann::json const& req) { return bedd::android::gameOps().opSlot(req); };
        state->callbacks.runLook      = [](nlohmann::json const& req) { return bedd::android::gameOps().opLook(req); };
        state->callbacks.runTimeScale = [](nlohmann::json const& req) {
            return bedd::android::gameOps().opTimeScale(req);
        };
        state->callbacks.runJoin     = [](nlohmann::json const& req) { return bedd::android::gameOps().opJoin(req); };
        state->callbacks.runUi       = [](nlohmann::json const& req) {
            return bedd::android::gameOps().opUi(
                req,
                gClientWidth.load(std::memory_order_relaxed),
                gClientHeight.load(std::memory_order_relaxed)
            );
        };
        state->callbacks.runSettings = [](nlohmann::json const& req) {
            return bedd::android::gameOps().opSettings(req);
        };
        state->callbacks.runInput    = [](nlohmann::json const& req) { return bedd::android::gameOps().opInput(req); };
        state->callbacks.runAction   = [](nlohmann::json const& req) {
            return bedd::android::gameOps().opAction(req);
        };
        state->callbacks.runButton   = [](nlohmann::json const& req) {
            return bedd::android::gameOps().opButton(req);
        };
        state->callbacks.runSend     = [](nlohmann::json const& req) { return bedd::android::netOps().opSend(req); };
        state->callbacks.runStack    = [](nlohmann::json const& req) { return bedd::android::netOps().opStack(req); };
        state->callbacks.runTap      = [](nlohmann::json const&                       req,
                                     std::shared_ptr<bedd::ws::Connection> const& conn,
                                     std::function<void()>&                       afterReply) {
            return bedd::android::netOps().opTap(req, conn, afterReply);
        };
        state->callbacks.runStream = [](nlohmann::json const& req, std::shared_ptr<bedd::ws::Connection> const& conn) {
            return handleStreamRpc(req, conn);
        };
        state->callbacks.getNetOpsStatus = []() { return bedd::android::netOps().getStatusJson(); };
        state->callbacks.onClientClosed  = [](uint64_t connId) {
            bedd::android::netOps().onClientDisconnected(connId);
            removeStreamSubscriber(connId);
        };
        state->callbacks.onRelease       = []() { bedd::android::gameOps().releaseOverrides(); };

        bedd::ws::Config wsCfg;
        wsCfg.port  = requestedPort;
        wsCfg.token = token;

        // Prevent an early close callback from racing publication of the run files.
        std::lock_guard publishing(mStopMutex);
        int boundPort = mServer.start(wsCfg, bedd::android::makeRpcHandlers(state));
        if (boundPort == 0 && requestedPort != 0) {
            log.warn("BeDD failed to bind 127.0.0.1:{}, retrying ephemeral port", requestedPort);
            wsCfg.port = 0;
            boundPort  = mServer.start(wsCfg, bedd::android::makeRpcHandlers(state));
        }
        if (boundPort == 0) {
            log.error("BeDD failed to start WebSocket server on 127.0.0.1");
            return false;
        }

        mBoundPort.store(boundPort, std::memory_order_release);
        bedd::android::announceEndpointLogcat(boundPort, token, startedAtIso, state->runtime);

        mRunFilePath = ctx.dataDir() / "bedd_run.json";
        mSharedRunFilePath.clear();

        std::string err;
        if (!bedd::android::writeRunFile(mRunFilePath, boundPort, token, startedAtIso, &err)) {
            log.warn("BeDD failed to write {}: {}", mRunFilePath.string(), err);
        }

        char const* const pub         = std::getenv("BEDD_ANDROID_SHARED_RUNFILE");
        bool const        writeShared = (pub != nullptr && std::string_view(pub) == "1");
        if (writeShared) {
            std::filesystem::path sharedPath = "/sdcard/Android/media/org.levimc.launcher/bedd_run.json";
            if (sharedPath != mRunFilePath) {
                mSharedRunFilePath = std::move(sharedPath);
                std::string sharedErr;
                if (!bedd::android::writeRunFile(mSharedRunFilePath, boundPort, token, startedAtIso, &sharedErr)) {
                    log.warn("BeDD failed to write {}: {}", mSharedRunFilePath.string(), sharedErr);
                }
            }
        }

        log.info(
            "BeDD Android {} listening on ws://127.0.0.1:{}/v1 runFile={}",
            bedd::android::kModVersion,
            boundPort,
            mRunFilePath.string()
        );

        if (!mInit.start([this, &log](std::atomic<bool> const& cancelled) {
                try {
                    installGameOpsHooks(log, cancelled);
                } catch (...) {
                    log.error("BeDD GameOps initialization failed");
                    throw;
                }
            })) {
            log.error("BeDD could not start GameOps initialization worker");
            return false;
        }
        return true;
    }

public:
    bool disable(pl::mod::ModContext& ctx) {
        shutdownAll();
        ctx.logger().info("BeDD Android disabled");
        return true;
    }

    bool unload(pl::mod::ModContext& ctx) {
        shutdownAll();
        ctx.logger().info("BeDD Android unloaded");
        return true;
    }

private:
    void installEglHook(pl::log::Logger& log) {
        if (mEglHook.installed()) {
            gEglHooked.store(true, std::memory_order_release);
            resolveEglAndGlSymbols();
            return;
        }

        void* sym = resolveSymbol("eglSwapBuffers", {"libEGL.so"});
        if (!sym) {
            log.warn("BeDD eglSwapBuffers symbol not found; eglFrames will remain 0");
            gEglHooked.store(false, std::memory_order_release);
            return;
        }

        resolveEglAndGlSymbols();

        __atomic_store_n(&gOrigEglSwapBuffers, nullptr, __ATOMIC_RELEASE);
        pl::memory::HookHandle handle(
            sym,
            reinterpret_cast<pl::memory::FuncPtr>(&eglSwapBuffersDetour),
            reinterpret_cast<pl::memory::FuncPtr*>(&gOrigEglSwapBuffers),
            pl::memory::HookPriority::Normal
        );
        if (handle.installed() && __atomic_load_n(&gOrigEglSwapBuffers, __ATOMIC_ACQUIRE) != nullptr) {
            gEglHooked.store(true, std::memory_order_release);
            mEglHook = std::move(handle);
            log.info(
                "BeDD hooked eglSwapBuffers at {} (eglQuerySurface={} glReadPixels={})",
                sym,
                gEglQuerySurface.load(std::memory_order_acquire),
                gGlReadPixels.load(std::memory_order_acquire)
            );
        } else {
            handle.reset();
            __atomic_store_n(&gOrigEglSwapBuffers, nullptr, __ATOMIC_RELEASE);
            gEglHooked.store(false, std::memory_order_release);
            log.warn("BeDD failed to install eglSwapBuffers hook");
        }
    }

    void installOreUiHooks(pl::log::Logger& log) {
        bedd::android::OreUiHookBackend backend{
            [](void* target, void* detour, void** originalOut) -> bool {
                return pl::memory::hook(
                           target,
                           detour,
                           reinterpret_cast<pl::memory::FuncPtr*>(originalOut),
                           pl::memory::HookPriority::Normal
                       )
                    == 0;
            },
            [](void* target, void* detour) {
                (void)pl::memory::unhook(target, detour);
            },
        };
        bool const ok = bedd::android::oreUi().init(backend);
        auto const st = bedd::android::oreUi().getStatus();
        if (ok) {
            log.info(
                "BeDD OreUI hooked (v8={} gameface={})",
                st.v8Version.empty() ? "unknown" : st.v8Version,
                st.gamefaceVersion.empty() ? "unknown" : st.gamefaceVersion
            );
        } else {
            log.warn("BeDD OreUI unavailable: {}", st.reason);
        }
    }

    void installGameOpsHooks(pl::log::Logger& log, std::atomic<bool> const& cancelled) {
        bedd::android::GameOpsHookBackend backend{
            [](void* target, void* detour, void** originalOut) -> bool {
                return pl::memory::hook(
                           target,
                           detour,
                           reinterpret_cast<pl::memory::FuncPtr*>(originalOut),
                           pl::memory::HookPriority::Normal
                       )
                    == 0;
            },
            [](void* target, void* detour) {
                (void)pl::memory::unhook(target, detour);
            },
        };
        if (cancelled.load()) return;
        bool const ok = bedd::android::gameOps().init(backend, &cancelled);
        if (cancelled.load()) return;
        auto const st      = bedd::android::gameOps().getStatus();
        auto const anchors = bedd::android::gameOps().getAnchors();
        if (ok) {
            log.info(
                "BeDD GameOps hooked ClientInstance::update (resolveMs={:.1f} world={} slot={} look={} timescale={} "
                "join={} settings={} input={} action={} button={} ui={} send={} tap={} stack={} ciusHook={} errors={})",
                anchors.resolveMs,
                anchors.canWorld,
                anchors.canSlot,
                anchors.canLook,
                anchors.canTimeScale,
                anchors.canJoin,
                anchors.canSettings,
                anchors.canInput,
                anchors.canAction,
                anchors.canButton,
                anchors.canJsonUi,
                anchors.canSend,
                anchors.canTap,
                anchors.canStack,
                st.inputHooked,
                anchors.errors.size()
            );
            if (cancelled.load(std::memory_order_acquire)) {
                return;
            }
            bool const netOk = bedd::android::netOps().init(backend);
            log.info(
                "BeDD NetOps init={} (status={})",
                netOk,
                bedd::android::netOps().getStatusJson().dump()
            );
        } else {
            log.warn(
                "BeDD GameOps unavailable: {} (resolveMs={:.1f} errors={})",
                st.reason,
                anchors.resolveMs,
                anchors.errors.size()
            );
        }
    }

    void triggerAsyncStop() {
        std::lock_guard lock(mStopMutex);
        if (!gEnabled.load(std::memory_order_acquire) || mStopRequested.exchange(true)) return;
        if (mStopThread.joinable()) mStopThread.join();
        try {
            mStopThread = std::thread([this]() {
                try {
                    std::this_thread::sleep_for(std::chrono::milliseconds(50));
                    mServer.stop();
                    announceClosedIfNeeded();
                    removeRunFiles();
                } catch (...) {
                    // The lifecycle owner still joins us and completes teardown on disable.
                }
            });
        } catch (...) {
            mStopRequested.store(false);
        }
    }

    void announceClosedIfNeeded() {
        int const port = mBoundPort.exchange(0, std::memory_order_acq_rel);
        if (port > 0) {
            bedd::android::announceEndpointClosedLogcat(port);
        }
    }

    void removeRunFiles() {
        std::error_code ec;
        if (!mRunFilePath.empty()) {
            std::filesystem::remove(mRunFilePath, ec);
        }
        if (!mSharedRunFilePath.empty() && mSharedRunFilePath != mRunFilePath) {
            ec.clear();
            std::filesystem::remove(mSharedRunFilePath, ec);
        }
    }

    void shutdownAll() {
        if (mInit.onWorker()) {
            mInit.cancel(); // Only the lifecycle owner may tear down hooks and join us.
            return;
        }
        std::lock_guard lifecycle(mLifecycle);
        shutdownLocked();
    }

    void shutdownLocked() {
        if (!gEnabled.exchange(false, std::memory_order_acq_rel)) return;
        mInit.cancel();
        gCapturePending.store(false, std::memory_order_release);
        gFrameCv.notify_all();
        gCaptureCv.notify_all();
        stopStreamEncoderThread();
        mInit.stop();

        // Server::stop joins RPC callbacks. Never hold their stop mutex across that join.
        std::thread closer;
        {
            std::lock_guard lock(mStopMutex);
            closer = std::move(mStopThread);
        }
        if (closer.joinable()) closer.join();
        mServer.stop();
        mStopRequested.store(false, std::memory_order_release);
        bedd::android::netOps().shutdown();
        bedd::android::gameOps().shutdown();
        bedd::android::oreUi().shutdown();
        announceClosedIfNeeded();
        mEglHook.reset();
        gEglHooked.store(false, std::memory_order_release);
        __atomic_store_n(&gOrigEglSwapBuffers, nullptr, __ATOMIC_RELEASE);
        removeRunFiles();
    }

    bedd::ws::Server       mServer;
    pl::memory::HookHandle mEglHook;
    std::filesystem::path  mRunFilePath;
    std::filesystem::path  mSharedRunFilePath;
    std::atomic<int>       mBoundPort{0};
    std::mutex             mLifecycle;
    bedd::android::InitWorker mInit;
    std::mutex             mStopMutex;
    std::atomic<bool>      mStopRequested{false};
    std::thread            mStopThread;
};

BeddAndroidMod& getModInstance() {
    // Construct service singletons before the module so they outlive its fallback destructor.
    (void)bedd::android::gameOps();
    (void)bedd::android::netOps();
    (void)bedd::android::oreUi();
    static BeddAndroidMod instance;
    return instance;
}

} // namespace

PL_REGISTER_MOD(BeddAndroidMod, getModInstance())
