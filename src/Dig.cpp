// The `dig` op (config gameHooks): break one block and reply once it is broken. With "block" the
// player first turns to the block's centre (the `look` op), and the client's hit result must then
// be on that block (else refused: something is in between, or it is out of reach). Then attack is
// held with releaseOn:"blockChange" (GameActions.cpp) and the reply waits for that hold to end:
// broken when the block changed, refused when the crosshair left it first, timeout when it takes
// longer than timeoutMs (the hold is let go of then).
//
// The client thread checks the hit result and presses attack in the same tick.
#include "BeDD.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <numbers>
#include <thread>

#include <nlohmann/json.hpp>

namespace bedd {

std::chrono::steady_clock::time_point stepDeadline();

namespace {

using json  = nlohmann::json;
using Clock = std::chrono::steady_clock;

constexpr int kDefaultTimeoutMs = 10000;
constexpr int kMaxTimeoutMs     = 60000;

json failWith(char const* code, std::string const& error) {
    return {
        {"ok",    false},
        {"code",  code },
        {"error", error}
    };
}

} // namespace

json digOp(json const& req) {
    if (!options().gameHooks) return disabledReply("dig");
    int timeoutMs = kDefaultTimeoutMs;
    if (req.contains("timeoutMs")) {
        if (!req["timeoutMs"].is_number_integer()) return failWith("bad_args", "timeoutMs must be an integer");
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, kMaxTimeoutMs);
    }
    bool hasBlock = req.contains("block");
    int  bx = 0, by = 0, bz = 0;
    if (hasBlock) {
        json const& b = req["block"];
        if (!b.is_object() || !b.contains("x") || !b.contains("y") || !b.contains("z") || !b["x"].is_number_integer()
            || !b["y"].is_number_integer() || !b["z"].is_number_integer())
            return failWith("bad_args", "block must be {x, y, z} (integers)");
        bx = b["x"].get<int>();
        by = b["y"].get<int>();
        bz = b["z"].get<int>();
    }
    WorldPose pose = worldPose();
    if (!pose.inLevel) return failWith("not_in_level", "dig: not in a world");
    auto const deadline = std::min(stepDeadline(), Clock::now() + std::chrono::milliseconds(timeoutMs));

    if (hasBlock) {
        // Degrees as in player_auth_input: yaw 0 = +Z, 90 = -X; pitch -90 = straight up.
        double dx = bx + 0.5 - pose.x, dy = by + 0.5 - pose.y, dz = bz + 0.5 - pose.z;
        double yaw   = std::atan2(-dx, dz) * 180.0 / std::numbers::pi;
        double pitch = -std::atan2(dy, std::hypot(dx, dz)) * 180.0 / std::numbers::pi;
        auto left = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - Clock::now());
        if (left.count() <= 0) return failWith("timeout", "dig: timed out before aiming");
        json look = lookOp({{"yaw", yaw}, {"pitch", pitch}, {"timeoutMs", std::min<int64_t>(left.count(), 5000)}});
        if (!look.value("ok", false)) return look;
        // The hit result follows a turn a tick later.
        auto const until = clientTicks() + 2;
        auto const limit = std::min(deadline, Clock::now() + std::chrono::seconds(1));
        while (clientTicks() < until && Clock::now() < limit)
            std::this_thread::sleep_until(std::min(limit, Clock::now() + std::chrono::milliseconds(5)));
    }

    json down = digAttack(hasBlock ? req["block"] : json(nullptr), deadline);
    if (!down.value("ok", false)) return down;
    std::string const why = down.at("reason").get<std::string>();
    json r{{"block", down.at("block")}, {"ticks", down.at("ticks")}};
    if (why == "blockChanged") {
        r["ok"]     = true;
        r["broken"] = true;
        return r;
    }
    r["ok"]     = false;
    r["broken"] = false;
    if (why == "timeout") {
        r["code"]  = "timeout";
        r["error"] = "dig: the block did not break within timeoutMs";
    } else if (why == "targetMoved") {
        r["code"]  = "refused";
        r["error"] = "dig: the crosshair left the block before it broke";
    } else if (why == "noPlayer") {
        r["code"]  = "not_in_level";
        r["error"] = "dig: the player left the world";
    } else {
        r["code"]  = "busy";
        r["error"] = "dig: the attack button was let go of before the block broke (" + why + ")";
    }
    return r;
}

} // namespace bedd
