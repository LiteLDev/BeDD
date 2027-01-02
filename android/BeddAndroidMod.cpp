#include "InitWorker.h"
#include "BeddGameOps.h"
#include "BeddNetOps.h"
#include "BeddRpc.h"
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
#include <vector>

#include <nlohmann/json.hpp>
#include <pl/Input.hpp>
#include <pl/Logger.hpp>
#include <pl/Mod.hpp>
#include <pl/memory/Hook.hpp>

namespace {

using EglSwapBuffersFn           = unsigned int (*)(void*, void*);
using EglQuerySurfaceFn          = unsigned int (*)(void*, void*, int, int*);
using GlReadPixelsFn             = void (*)(int, int, int, int, unsigned int, unsigned int, void*);
using GlGetIntegervFn            = void (*)(unsigned int, int*);
using GlPixelStoreiFn            = void (*)(unsigned int, int);

constexpr int          kEglWidth                  = 0x3057;
constexpr int          kEglHeight                 = 0x3056;
constexpr unsigned int kGlRgba                    = 0x1908u;
constexpr unsigned int kGlUnsignedByte            = 0x1401u;
constexpr unsigned int kGlPackAlignment           = 0x0D05u;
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
std::atomic<void*> gGlReadPixels{nullptr};
std::atomic<void*> gGlGetIntegerv{nullptr};
std::atomic<void*> gGlPixelStorei{nullptr};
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

    auto const glLibs = {"libGLESv3.so", "libGLESv2.so", "libEGL.so"};
    resolveOneSymbol(gGlReadPixels, "glReadPixels", glLibs);
    resolveOneSymbol(gGlGetIntegerv, "glGetIntegerv", glLibs);
    resolveOneSymbol(gGlPixelStorei, "glPixelStorei", glLibs);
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
        state->callbacks.runInput = [](auto const& req, auto const& client) { return bedd::android::gameOps().opInput(req, client); };
        state->callbacks.runDig   = [](auto const& req, auto const& client) { return bedd::android::gameOps().opDig(req, client); };
        state->callbacks.runAction   = [](nlohmann::json const& req) {
            return bedd::android::gameOps().opAction(req);
        };
        // Each WebSocket runs open, synchronous RPC dispatch and close on its own thread.
        static thread_local uint64_t buttonClientId = 0;
        state->callbacks.runButton   = [](nlohmann::json const& req) {
            return bedd::android::gameOps().opButton(req, buttonClientId);
        };
        state->callbacks.runSend     = [](nlohmann::json const& req) { return bedd::android::netOps().opSend(req); };
        state->callbacks.runStack    = [](nlohmann::json const& req) { return bedd::android::netOps().opStack(req); };
        state->callbacks.runTap      = [](nlohmann::json const&                       req,
                                     std::shared_ptr<bedd::ws::Connection> const& conn,
                                     std::function<void()>&                       afterReply) {
            return bedd::android::netOps().opTap(req, conn, afterReply);
        };
        state->callbacks.getNetOpsStatus = []() { return bedd::android::netOps().getStatusJson(); };
        state->callbacks.onClientClosed  = [](uint64_t connId) {
            bedd::android::gameOps().onClientDisconnected(connId);
            bedd::android::netOps().onClientDisconnected(connId);
        };
        state->callbacks.onRelease       = []() { bedd::android::gameOps().releaseOverrides(); };

        bedd::ws::Config wsCfg;
        wsCfg.port  = requestedPort;
        wsCfg.token = token;

        // Prevent an early close callback from racing publication of the run files.
        std::lock_guard publishing(mStopMutex);
        auto handlers = bedd::android::makeRpcHandlers(state);
        handlers.open = [](auto const& conn) { buttonClientId = conn->id(); };
        int boundPort = mServer.start(wsCfg, handlers);
        if (boundPort == 0 && requestedPort != 0) {
            log.warn("BeDD failed to bind 127.0.0.1:{}, retrying ephemeral port", requestedPort);
            wsCfg.port = 0;
            boundPort  = mServer.start(wsCfg, handlers);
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
