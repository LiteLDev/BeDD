#include "InitWorkerTest.h"
#include "BeddGameOps.h"
#include "BeddRpc.h"
#include "OreUiAndroid.h"
#include "PosixWsServer.h"
#include "SymbolProbe.h"

#include <csignal>
#include <unistd.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <filesystem>
#include <iostream>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include <nlohmann/json.hpp>

namespace {

volatile std::sig_atomic_t gSignalStop = 0;

void handleSignal(int) {
    gSignalStop = 1;
}

} // namespace

int main(int argc, char** argv) {
    if (argc == 2 && std::string_view(argv[1]) == "--test-init")
        return bedd::android::testInitWorker() ? 0 : 1;

    ::signal(SIGPIPE, SIG_IGN);
    ::signal(SIGINT, handleSignal);
    ::signal(SIGTERM, handleSignal);

    int                   port = 0;
    std::string           token;
    std::filesystem::path runFile;

    for (int i = 1; i < argc; ++i) {
        std::string_view arg(argv[i]);
        if (arg == "--port" && i + 1 < argc) {
            port = std::atoi(argv[++i]);
        } else if (arg == "--token" && i + 1 < argc) {
            token = argv[++i];
        } else if (arg == "--run-file" && i + 1 < argc) {
            runFile = argv[++i];
        } else if (arg == "--help" || arg == "-h") {
            std::cerr << "Usage: bedd_android_selftest [--port <port>] [--token <tok>] [--run-file <path>]\n";
            return 0;
        } else {
            std::cerr << "Unknown argument: " << arg << "\n";
            return 2;
        }
    }

    if (token.empty()) {
        token = bedd::ws::newToken();
    }

    std::atomic<uint64_t> eglFrames{0};
    std::atomic<uint64_t> touchCount{0};
    std::atomic<uint64_t> keyCount{0};
    std::atomic<bool>     eglHooked{false};
    std::atomic<bool>     inputHooked{false};
    std::atomic<bool>     rpcStop{false};

    bedd::ws::Server server;
    auto             state  = std::make_shared<bedd::android::RuntimeState>();
    state->runtime          = "selftest";
    state->startedAt        = std::chrono::steady_clock::now();
    state->getPort          = [&server]() { return server.port(); };
    state->eglFrames        = &eglFrames;
    state->touchCount       = &touchCount;
    state->keyCount         = &keyCount;
    state->eglHooked        = &eglHooked;
    state->inputHooked      = &inputHooked;
    state->onCloseRequested = [&rpcStop]() { rpcStop.store(true, std::memory_order_release); };

    state->callbacks.getClientSize = []() { return bedd::android::ClientSize{0, 0}; };
    state->callbacks.getFps        = []() { return 0.0; };
    state->callbacks.waitNextFrame = [&eglFrames](int /*timeoutMs*/) {
        return bedd::android::FrameWaitResult{true, 0, eglFrames.load(std::memory_order_relaxed), false};
    };
    state->callbacks.captureFrame = [](int /*timeoutMs*/,
                                       std::vector<uint8_t>& /*outRgba*/,
                                       int& /*outW*/,
                                       int& /*outH*/,
                                       std::string& outError) {
        outError = "no EGL context in standalone selftest";
        return false;
    };
    state->callbacks.setAudioMuted = [](bool muted) {
        return bedd::android::AudioMuteResult{muted, "state-only", false, false};
    };
    (void)bedd::android::oreUi().init(bedd::android::OreUiHookBackend{});
    (void)bedd::android::gameOps().init(bedd::android::GameOpsHookBackend{});

    state->callbacks.probeSymbols      = []() { return bedd::android::probeLoadedSymbols(); };
    state->callbacks.getOreUiStatus    = []() { return bedd::android::oreUi().getStatus(); };
    state->callbacks.runOreUi          = [](std::string const& urlFilter, int timeoutMs, int maxNodes, int maxText) {
        return bedd::android::oreUi().run(urlFilter, timeoutMs, maxNodes, maxText);
    };
    state->callbacks.getGameOpsStatus  = []() { return bedd::android::gameOps().getStatus(); };
    state->callbacks.getAnchorsSummary = []() { return bedd::android::gameOps().getAnchorsSummaryJson(); };
    state->callbacks.getAnchorsDetail  = []() { return bedd::android::gameOps().getAnchorsJson(); };
    state->callbacks.runWorld          = [](nlohmann::json const& req) { return bedd::android::gameOps().opWorld(req); };
    state->callbacks.runSlot           = [](nlohmann::json const& req) { return bedd::android::gameOps().opSlot(req); };
    state->callbacks.runLook           = [](nlohmann::json const& req) { return bedd::android::gameOps().opLook(req); };
    state->callbacks.runTimeScale      = [](nlohmann::json const& req) {
        return bedd::android::gameOps().opTimeScale(req);
    };
    state->callbacks.runJoin     = [](nlohmann::json const& req) { return bedd::android::gameOps().opJoin(req); };
    state->callbacks.runUi       = [](nlohmann::json const& req) { return bedd::android::gameOps().opUi(req, 0, 0); };
    state->callbacks.runSettings = [](nlohmann::json const& req) { return bedd::android::gameOps().opSettings(req); };
    state->callbacks.runInput = [](auto const& req, auto const& client) { return bedd::android::gameOps().opInput(req, client); };
    state->callbacks.runDig   = [](auto const& req, auto const& client) { return bedd::android::gameOps().opDig(req, client); };
    state->callbacks.runAction   = [](nlohmann::json const& req) { return bedd::android::gameOps().opAction(req); };
    state->callbacks.runButton   = [](nlohmann::json const& req) { return bedd::android::gameOps().opButton(req); };
    state->callbacks.onRelease   = []() { bedd::android::gameOps().releaseOverrides(); };

    bedd::ws::Config cfg;
    cfg.port  = port;
    cfg.token = token;

    int boundPort = server.start(cfg, bedd::android::makeRpcHandlers(state));
    if (boundPort == 0) {
        std::cerr << "Failed to bind 127.0.0.1:" << port << "\n";
        return 1;
    }

    std::string const url          = "ws://127.0.0.1:" + std::to_string(boundPort) + "/v1";
    std::string const startedAtIso = bedd::android::formatIso8601UtcNow();

    if (!runFile.empty()) {
        std::string err;
        if (!bedd::android::writeRunFile(runFile, boundPort, token, startedAtIso, &err)) {
            std::cerr << "Failed to write run-file " << runFile.string() << ": " << err << "\n";
            server.stop();
            return 1;
        }
    }

    bedd::android::announceEndpointLogcat(boundPort, token, startedAtIso, state->runtime);

    nlohmann::json ready = {
        {"ready", true                            },
        {"pid",   static_cast<int64_t>(::getpid())},
        {"port",  boundPort                       },
        {"url",   url                             },
        {"token", token                           },
    };
    std::cout << ready.dump() << std::endl;

    while (!gSignalStop && !rpcStop.load(std::memory_order_acquire)) {
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }

    if (rpcStop.load(std::memory_order_acquire)) {
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
    }

    bedd::android::gameOps().shutdown();
    bedd::android::oreUi().shutdown();
    server.stop();
    bedd::android::announceEndpointClosedLogcat(boundPort);

    if (!runFile.empty()) {
        std::error_code ec;
        std::filesystem::remove(runFile, ec);
    }

    return 0;
}
