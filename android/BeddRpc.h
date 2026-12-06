#pragma once

#include "BeddGameOps.h"
#include "OreUiAndroid.h"
#include "PosixWsServer.h"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include <nlohmann/json.hpp>

namespace bedd::android {

#ifndef BEDD_ANDROID_MOD_VERSION
#define BEDD_ANDROID_MOD_VERSION "0.1.0"
#endif

inline constexpr int              kProtocolVersion = 2;
inline constexpr std::string_view kModVersion      = BEDD_ANDROID_MOD_VERSION;

struct ClientSize {
    int width  = 0;
    int height = 0;
};

struct FrameWaitResult {
    bool     ok           = true;
    uint64_t waitedFrames = 0;
    uint64_t eglFrames    = 0;
    bool     timedOut     = false;
};

struct AudioMuteResult {
    bool        muted           = false;
    std::string mode            = "state-only";
    bool        fmodLoaded      = false;
    bool        fmodSymbolFound = false;
};

struct RpcCallbacks {
    std::function<ClientSize()>                                                                           getClientSize;
    std::function<double()>                                                                               getFps;
    std::function<FrameWaitResult(int timeoutMs)>                                                         waitNextFrame;
    std::function<bool(int timeoutMs, std::vector<uint8_t>& outRgba, int& outW, int& outH, std::string&)> captureFrame;
    std::function<AudioMuteResult(bool muted)>                                                            setAudioMuted;
    std::function<nlohmann::json()>                                                                       probeSymbols;
    std::function<OreUiStatus()>                                                                          getOreUiStatus;
    std::function<nlohmann::json(std::string const& urlFilter, int timeoutMs, int maxNodes, int maxText)> runOreUi;
    std::function<GameOpsStatus()>                                                                        getGameOpsStatus;
    std::function<nlohmann::json()>                                                                       getAnchorsSummary;
    std::function<nlohmann::json()>                                                                       getAnchorsDetail;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runWorld;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runSlot;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runLook;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runTimeScale;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runJoin;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runUi;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runSettings;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runInput;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runAction;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runButton;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runSend;
    std::function<nlohmann::json(nlohmann::json const&)>                                                  runStack;
    std::function<nlohmann::json(
        nlohmann::json const&,
        std::shared_ptr<ws::Connection> const&,
        std::function<void()>&
    )>                                                                                                    runTap;
    std::function<nlohmann::json(nlohmann::json const&, std::shared_ptr<ws::Connection> const&)>          runStream;
    std::function<nlohmann::json()>                                                                       getNetOpsStatus;
    std::function<void(uint64_t connId)>                                                                  onClientClosed;
    std::function<void()>                                                                                 onRelease;
};

struct RuntimeState {
    std::string                           runtime = "android";
    std::chrono::steady_clock::time_point startedAt{std::chrono::steady_clock::now()};
    std::function<int()>                  getPort;
    std::atomic<uint64_t>*                eglFrames   = nullptr;
    std::atomic<uint64_t>*                touchCount  = nullptr;
    std::atomic<uint64_t>*                keyCount    = nullptr;
    std::atomic<bool>*                    eglHooked   = nullptr;
    std::atomic<bool>*                    inputHooked = nullptr;
    std::atomic<bool>                     managerAttached{false};
    std::atomic<bool>                     audioMuted{false};
    std::mutex                            audioModeMutex;
    std::string                           lastAudioMode = "state-only";
    RpcCallbacks                          callbacks;
    std::function<void()>                 onCloseRequested;
};

[[nodiscard]] std::string formatIso8601UtcNow();

void announceEndpointLogcat(
    int              port,
    std::string_view token,
    std::string_view startedAtIso,
    std::string_view runtime
);

void announceEndpointClosedLogcat(int port);

[[nodiscard]] bool writeRunFile(
    std::filesystem::path const& path,
    int                          port,
    std::string_view             token,
    std::string_view             startedAtIso,
    std::string*                 errorOut = nullptr
);

[[nodiscard]] ws::Handlers makeRpcHandlers(std::shared_ptr<RuntimeState> state);

} // namespace bedd::android
