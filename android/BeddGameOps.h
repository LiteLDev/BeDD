#pragma once

#include "GameAnchors.h"

#include <cstdint>
#include <functional>
#include <string>

#include <nlohmann/json.hpp>

namespace bedd::android {

struct GameOpsHookBackend {
    bool (*hook)(void* target, void* detour, void** originalOut) = nullptr;
    void (*unhook)(void* target, void* detour)                   = nullptr;
};

struct GameOpClient {
    uint64_t              id = 0;
    std::function<bool()> disconnected;

    bool closed() const { return disconnected && disconnected(); }
};

struct GameOpsStatus {
    bool        initialized  = false;
    bool        updateHooked = false;
    bool        inputHooked  = false;
    bool        canJsonUi    = false;
    bool        canInput     = false;
    bool        worldTarget  = false;
    bool        inputUntil   = false;
    bool        dig          = false;
    bool        hasClient    = false;
    uint64_t    updateTicks  = 0;
    uint64_t    inputTicks   = 0;
    std::string reason;
};

class BeddGameOps {
public:
    bool init(GameOpsHookBackend backend, std::atomic<bool> const* cancelled = nullptr);
    void shutdown();
    void releaseOverrides();
    void onClientDisconnected(uint64_t connId);

    [[nodiscard]] bool           isReady() const;
    [[nodiscard]] GameOpsStatus  getStatus() const;
    [[nodiscard]] GameAnchors    getAnchors() const;
    [[nodiscard]] nlohmann::json getAnchorsJson() const;
    [[nodiscard]] nlohmann::json getAnchorsSummaryJson() const;

    [[nodiscard]] bool runOnGameThread(
        std::function<void(void* ci)> fn, int timeoutMs, std::string& outError, GameOpClient const* client = nullptr
    );

    [[nodiscard]] nlohmann::json opWorld(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opSlot(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opLook(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opTimeScale(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opJoin(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opUi(nlohmann::json const& req, int clientWidth, int clientHeight);
    [[nodiscard]] nlohmann::json opSettings(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opInput(nlohmann::json const& req, GameOpClient const& client = {});
    [[nodiscard]] nlohmann::json opDig(nlohmann::json const& req, GameOpClient const& client = {});
    [[nodiscard]] nlohmann::json opAction(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opButton(nlohmann::json const& req, uint64_t connId = 0);
};

BeddGameOps& gameOps();

} // namespace bedd::android
