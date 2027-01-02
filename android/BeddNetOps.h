#pragma once

#include "BeddGameOps.h"
#include "PosixWsServer.h"

#include <cstdint>
#include <functional>
#include <memory>

#include <nlohmann/json.hpp>

namespace bedd::android {

class BeddNetOps {
public:
    bool init(GameOpsHookBackend backend);
    void shutdown();
    void onClientDisconnected(uint64_t connId);
    void onGameTick(void* ci); // fast-path atomic check for pending inventory resync
    // Game thread only. Returns JSON null for an empty hand or unavailable inventory.
    [[nodiscard]] nlohmann::json readHeldItemJson(void const* player) const;

    [[nodiscard]] nlohmann::json opSend(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opStack(nlohmann::json const& req);
    [[nodiscard]] nlohmann::json opTap(
        nlohmann::json const&                  req,
        std::shared_ptr<ws::Connection> const& conn,
        std::function<void()>&                 outAfterReply
    );
    [[nodiscard]] nlohmann::json getStatusJson() const;
};

BeddNetOps& netOps();

} // namespace bedd::android
