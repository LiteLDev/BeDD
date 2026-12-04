#pragma once

#include "GameAnchors.h"

#include <nlohmann/json.hpp>

namespace bedd::android {

// Read-only Legacy JSON UI walker (runs on Minecraft's game thread inside ClientInstance::update).
// Returns sceneType: "oreui" when the top scene is an OreUI::Scene, "json_ui" with walked UIControl nodes
// when the top scene is a UIScene, or "none"/"unknown" otherwise.
[[nodiscard]] nlohmann::json walkLegacyUiOnGameThread(
    void*                 clientInstance,
    GameAnchors const&    anchors,
    nlohmann::json const& req,
    int                   clientWidth,
    int                   clientHeight
);

} // namespace bedd::android
