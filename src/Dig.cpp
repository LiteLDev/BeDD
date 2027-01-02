// The `dig` op (config gameHooks): break one block and reply once it is broken. With "block" the
// player first turns to the block's centre (the `look` op), and the client's hit result must then
// be on that block (else refused: something is in between, or it is out of reach). Then attack is
// held with releaseOn:"blockChange" (GameActions.cpp) and the reply waits for that hold to end:
// broken when the block changed, refused when the crosshair left it first, timeout when it takes
// longer than timeoutMs (the hold is let go of then). What `button attack down releaseOn` starts,
// this finishes, so a caller (an agent) asks once instead of polling the block.
//
// It never touches the game from this thread: `look` and `button` hand their work to the client
// thread and this only waits on what they report (it is a concurrentOp, like them).
#include "BeDD.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <numbers>
#include <thread>

#include <nlohmann/json.hpp>

namespace bedd {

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

json letGo() { return gameActionOp("button", {{"button", "attack"}, {"action", "up"}}); }

// Waits until the client ticked `n` more times (or `limit`): the hit result follows a turn a tick later.
void ticksPass(uint64_t n, std::chrono::milliseconds limit) {
    uint64_t   until    = clientTicks() + n;
    auto const deadline = Clock::now() + limit;
    while (clientTicks() < until && Clock::now() < deadline) std::this_thread::sleep_for(std::chrono::milliseconds(5));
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
    auto const start = Clock::now();

    if (hasBlock) {
        // Degrees as in player_auth_input: yaw 0 = +Z, 90 = -X; pitch -90 = straight up.
        double dx = bx + 0.5 - pose.x, dy = by + 0.5 - pose.y, dz = bz + 0.5 - pose.z;
        double yaw   = std::atan2(-dx, dz) * 180.0 / std::numbers::pi;
        double pitch = -std::atan2(dy, std::hypot(dx, dz)) * 180.0 / std::numbers::pi;
        json   look  = lookOp({{"yaw", yaw}, {"pitch", pitch}, {"timeoutMs", std::min(timeoutMs, 5000)}});
        if (!look.value("ok", false)) return look;
        ticksPass(2, std::chrono::milliseconds(1000));
    }

    ButtonState const before = buttonState("attack");
    json              down   = gameActionOp("button", {{"button", "attack"}, {"action", "down"}, {"releaseOn", "blockChange"}});
    if (!down.value("ok", false)) return down;
    json block = down.value("block", json());
    if (hasBlock && (!block.is_object() || block.value("x", 0) != bx || block.value("y", 0) != by || block.value("z", 0) != bz)) {
        (void)letGo();
        json e   = failWith("refused", "dig: the crosshair is on another block (something in between, or out of reach)");
        e["target"] = block;
        return e;
    }

    uint64_t const startTick = clientTicks();
    auto const     deadline  = start + std::chrono::milliseconds(timeoutMs);
    std::string    why;
    for (;;) {
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
        ButtonState now = buttonState("attack");
        if (now.releases != before.releases) {
            why = now.lastRelease;
            break;
        }
        if (Clock::now() >= deadline) {
            (void)letGo();
            json e      = failWith("timeout", "dig: the block did not break within timeoutMs");
            e["block"]  = block;
            e["ticks"]  = clientTicks() - startTick;
            return e;
        }
    }
    json r{
        {"block", block                      },
        {"ticks", clientTicks() - startTick},
    };
    if (why == "blockChanged") {
        r["ok"]     = true;
        r["broken"] = true;
        return r;
    }
    r["ok"]     = false;
    r["broken"] = false;
    if (why == "targetMoved") {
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
