// The "input" op: move, jump, sneak and sprint the local player inside the game's own input
// pipeline, so the client builds every player_auth_input itself (no forged packets, no keymap).
//
// An override {move x/z, jump, sneak, sprint} lives until its dead-man deadline (ttlMs, default
// 300 ms): a controller that stops refreshing it (crashed, hung, disconnected) never leaves the
// player running. "release" and ttlMs:0 clear it at once. The client that set it disconnecting does
// not: the override is bounded anyway (ttlMs at most 60000), and a one-shot caller that sends the op
// and hangs up expects it to run for the time it asked. ttlTicks
// instead counts client ticks, so the override covers the same game time at any game speed; it
// also ends once the client stops ticking for a while (kTtlStale: out of the world, paused).
//
// Two post-hooks on the client's ECS input systems apply it, once per client tick:
//   * ClientInputUpdateSystem::extractRawHIDInput fills RawMoveInputComponent from the device
//     state: mRawInput (MoveInputState flags) and mRawMove are replaced by the override's.
//   * ClientInputUpdateSystem::inputHandlerUpdatePlayerState turns MoveInputComponent's input
//     state into the player's move vector and sneak/sprint/jump flags: its mInputState and
//     mRawInputState are replaced before the original runs (so it derives everything from the
//     override) and again after it (so the systems after it see the same state). The keyboard
//     handler changes those flags only on key events, so on the first tick without the override
//     they are let go of once; otherwise the player would keep running.
// Both apply only while the mouse is grabbed and no screen is showing, so a menu or chat opened on
// the client is never walked through.
//
// With "until" ({distance}, {position:{x, z, within}} or {ticks}) the request itself waits: the
// override lives until the player has moved that far, is that close to the point, or that many
// client ticks passed (or timeoutMs), then it ends and the reply says where the player got. A
// caller (an agent) says where to stop instead of refreshing the override every 100 ms.
//
// If either hook does not install, "input" falls back to the virtual keys of the default keymap
// (W/A/S/D, SPACE, LSHIFT, LCTRL) and reports via:'keys'; a timer thread lets them go at the deadline.
// Everything here is off unless config.json has "gameHooks": true.
#include "BeDD.h"
#include "VersionCompat.h"
#include "WsServer.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <mutex>
#include <optional>
#include <thread>

#include <nlohmann/json.hpp>

#include "ll/api/memory/Hook.h"
#include "ll/api/service/TargetedBedrock.h"

#if BEDD_MC_AT_LEAST(26, 32)
#include "mc/client/entity/systems/ClientInputUpdateSystem.h"
#include "mc/entity/components/MoveInputComponent.h"
#include "mc/entity/components/RawMoveInputComponent.h"
#include "mc/input/MoveInputState.h"
#endif
#include "mc/client/game/ClientInstance.h"

namespace bedd {

std::chrono::steady_clock::time_point stepDeadline();

namespace {

using json  = nlohmann::json;
using Clock = std::chrono::steady_clock;
#if BEDD_MC_AT_LEAST(26, 32)
using Flag  = MoveInputState::Flag;
#endif

struct Override {
    float             x = 0, z = 0; // player_auth_input move_vector: x = left - right, z = forward - back
    bool              jump = false, sneak = false, sprint = false;
    Clock::time_point deadline{};
    bool              byTicks = false; // ttlTicks: live while the tick count is <= untilTick
    uint64_t          untilTick = 0;
    bool              active = false;
    uint64_t          owner  = 0; // the client that set it (currentClient(); 0 = none)
    uint64_t          gen    = 0; // which request set it (an "until" request waits on its own)
};

std::mutex gMutex;
Override   gOverride; // guarded by gMutex
uint64_t   gGen = 0;  // guarded by gMutex

bool                  gInstalled = false;
std::atomic<bool>     gRawHooked{false}, gStateHooked{false};
std::atomic<uint64_t> gTicks{}, gApplied{};
std::atomic<uint64_t> gRawTicks{}; // extractRawHIDInput calls: the first input system of a tick

constexpr float   kDead     = 0.3f;  // a stick past this counts as the matching direction key
constexpr int64_t kMaxTtlMs = 60000; // longer requests are cut to this: the switch stays a dead-man one
constexpr int64_t kMaxTtlTicks = 1200; // likewise (60 s at 20 TPS)
// A ttlTicks override ends when the client has not ticked for this long (or 20 of its intervals):
// longer than the 1 s of the ops, so a sudden slowdown (0.05x: 1 s a tick) never cuts it.
constexpr auto kTtlStale = std::chrono::seconds(5);

bool viaHooks() { return gRawHooked.load() && gStateHooked.load(); }

// The ticks ttlTicks counts: the player input updates the hooks see (one per client tick, counted
// where the first hook runs so both apply the same ticks), or the client level ticks for the key
// fallback.
uint64_t ttlTickNow() { return viaHooks() ? gRawTicks.load() : clientTicks(); }

bool expired(Override const& o) {
    if (!o.byTicks) return Clock::now() >= o.deadline;
    return ttlTickNow() > o.untilTick || clientTickStale(kTtlStale);
}

// The live override, or nothing once it expired (the dead-man switch).
std::optional<Override> live() {
    std::lock_guard lock(gMutex);
    if (!gOverride.active) return std::nullopt;
    if (expired(gOverride)) {
        gOverride.active = false;
        return std::nullopt;
    }
    return gOverride;
}

// Like a keyboard: a diagonal is no faster than a straight line.
Override normalized(Override o) {
    float len = std::sqrt(o.x * o.x + o.z * o.z);
    if (len > 1.0f) {
        o.x /= len;
        o.z /= len;
    }
    return o;
}

#if BEDD_MC_AT_LEAST(26, 32)
// ---------------------------------------------------------------------------------------------
// Hooks (client thread)
// ---------------------------------------------------------------------------------------------

// In-world input only: never while a screen (pause menu, chat, inventory, ...) has the input.
bool inWorldInput() {
    auto ci = ll::service::getClientInstance();
    return ci && ci->getMouseGrabbed() && !ci->isShowingMenu();
}

bool gPrevJump = false, gPrevSneak = false; // last state written, for the pressed/released edges

void writeState(MoveInputState& s, Override const& o) {
    auto& f = s.mFlagValues.get();
    for (Flag c :
         {Flag::SneakDown,
          Flag::SneakToggleDown,
          Flag::JumpDown,
          Flag::SprintDown,
          Flag::UpLeft,
          Flag::UpRight,
          Flag::DownLeft,
          Flag::DownRight,
          Flag::Up,
          Flag::Down,
          Flag::Left,
          Flag::Right,
          Flag::SneakInputCurrentlyDown,
          Flag::SneakInputWasReleased,
          Flag::SneakInputWasPressed,
          Flag::JumpInputWasReleased,
          Flag::JumpInputWasPressed,
          Flag::JumpInputCurrentlyDown})
        f.set(static_cast<size_t>(c), false);
    auto set = [&](Flag c, bool v) { f.set(static_cast<size_t>(c), v); };
    set(Flag::Up, o.z > kDead);
    set(Flag::Down, o.z < -kDead);
    set(Flag::Left, o.x > kDead);
    set(Flag::Right, o.x < -kDead);
    set(Flag::JumpDown, o.jump);
    set(Flag::JumpInputCurrentlyDown, o.jump);
    set(Flag::JumpInputWasPressed, o.jump && !gPrevJump);
    set(Flag::JumpInputWasReleased, !o.jump && gPrevJump);
    set(Flag::SneakDown, o.sneak);
    set(Flag::SneakInputCurrentlyDown, o.sneak);
    set(Flag::SneakInputWasPressed, o.sneak && !gPrevSneak);
    set(Flag::SneakInputWasReleased, !o.sneak && gPrevSneak);
    set(Flag::SprintDown, o.sprint);
    s.mAnalogMoveVector = Vec2{o.x, o.z};
}

// The override to apply on this tick, if any.
std::optional<Override> toApply() {
    auto o = live();
    if (!o || !inWorldInput()) return std::nullopt;
    return normalized(*o);
}

bool gWritten = false; // the last tick wrote the override (client thread)

LL_TYPE_STATIC_HOOK(
    ExtractRawHidHook,
    ll::memory::HookPriority::Normal,
    ClientInputUpdateSystem,
    &ClientInputUpdateSystem::extractRawHIDInput,
    void,
    ::MovementAbilitiesComponent const&         abilities,
    ::MoveInputComponent const&                 moveInput,
    ::ActorDataFlagComponent const&             synchedActorData,
    ::RawMoveInputComponent&                    rawMoveInput,
    ::Optional<::SneakingComponent const>       sneaking,
    ::Optional<::WasInWaterFlagComponent const> isInWater
) {
    origin(abilities, moveInput, synchedActorData, rawMoveInput, sneaking, isInWater);
    ++gRawTicks;
    auto o = toApply();
    if (!o) return;
    writeState(rawMoveInput.mRawInput.get(), *o);
    rawMoveInput.mRawMove = Vec2{o->x, o->z};
}

LL_TYPE_STATIC_HOOK(
    UpdatePlayerStateHook,
    ll::memory::HookPriority::Normal,
    ClientInputUpdateSystem,
    &ClientInputUpdateSystem::inputHandlerUpdatePlayerState,
    void,
    ::MovementAbilitiesComponent const&         abilities,
    ::MobEffectsComponent const&                mobEffects,
    ::ActorDataFlagComponent const&             synchedActorData,
    ::ActorOwnerComponent&                      actorOwner,
    ::MoveInputComponent&                       moveInput,
    ::Optional<::PassengerComponent const>      isRiding,
    ::Optional<::WasInWaterFlagComponent const> isInWater
) {
    ++gTicks;
    auto o = toApply();
    if (!o && gWritten) {
        // The keyboard handler only changes these flags on key events, so what the override set
        // would stay (the player kept running after the deadline): let go of everything once.
        writeState(moveInput.mInputState.get(), Override{});
        writeState(moveInput.mRawInputState.get(), Override{});
        gPrevJump = gPrevSneak = false;
        gWritten  = false;
    }
    if (o) {
        writeState(moveInput.mInputState.get(), *o);
        writeState(moveInput.mRawInputState.get(), *o);
    }
    origin(abilities, mobEffects, synchedActorData, actorOwner, moveInput, isRiding, isInWater);
    if (!o) return;
    gWritten = true;
    writeState(moveInput.mInputState.get(), *o);
    writeState(moveInput.mRawInputState.get(), *o);
    gPrevJump  = o->jump;
    gPrevSneak = o->sneak;
    ++gApplied;
}
#endif // BEDD_MC_AT_LEAST(26, 32)

// ---------------------------------------------------------------------------------------------
// Key fallback (default keymap; any thread)
// ---------------------------------------------------------------------------------------------
struct MoveKey {
    int vk;
    int messageVk; // what WM_KEYDOWN carries
};
constexpr std::array<MoveKey, 7> kKeys{
    {{'W', 'W'}, {'S', 'S'}, {'A', 'A'}, {'D', 'D'}, {VK_SPACE, VK_SPACE}, {VK_LSHIFT, VK_SHIFT}, {VK_LCONTROL, VK_CONTROL}}
};

// Held so that the deadline check and the key changes are one step (a refresh never loses its keys).
std::mutex          gKeyMutex;
std::array<bool, 7> gKeysHeld{}; // guarded by gKeyMutex: keys this file pressed
std::jthread        gKeyTimer;

void postMoveKey(MoveKey k, bool down) {
    UINT   sc = MapVirtualKeyW(static_cast<UINT>(k.vk), MAPVK_VK_TO_VSC);
    LPARAM lp = 1 | (static_cast<LPARAM>(sc & 0xFF) << 16);
    if (!down) lp |= (1LL << 30) | (1LL << 31);
    UINT msg = down ? WM_KEYDOWN : WM_KEYUP;
    post(Event{.msg = msg, .wp = static_cast<WPARAM>(k.messageVk), .lp = lp, .vk = k.vk, .vkDown = down});
}

// Hold exactly the keys of `o` (none when nullptr); gKeyMutex held. A key someone else holds
// down (the "key" op) is left alone: neither pressed twice nor released by us.
void applyKeysLocked(Override const* o) {
    std::array<bool, 7> want{};
    if (o) want = {o->z > kDead, o->z < -kDead, o->x > kDead, o->x < -kDead, o->jump, o->sneak, o->sprint};
    for (size_t i = 0; i < kKeys.size(); ++i) {
        if (want[i] == gKeysHeld[i]) continue;
        if (want[i] && vstate::keyDown(kKeys[i].vk)) continue;
        postMoveKey(kKeys[i], want[i]);
        gKeysHeld[i] = want[i];
    }
}

void keyTimer(std::stop_token st) {
    while (!st.stop_requested()) {
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
        std::lock_guard lock(gKeyMutex);
        if (std::ranges::any_of(gKeysHeld, [](bool b) { return b; }) && !live()) applyKeysLocked(nullptr);
    }
}

json disabled() {
    return {
        {"ok",    false                                         },
        {"code",  "disabled"                                    },
        {"error", "input is off (set \"gameHooks\": true in config.json)"}
    };
}

json badArgs(std::string const& what) {
    return {
        {"ok",    false     },
        {"code",  "bad_args"},
        {"error", what      }
    };
}

struct Until {
    bool     any = false;
    double   distance = -1;                  // horizontal blocks from where it started
    bool     hasPoint = false;
    double   px = 0, pz = 0, within = 0.5;   // that close (horizontally) to the point
    int64_t  ticks = -1;                     // client ticks
    int64_t  timeoutMs = 10000;
};

json parseUntil(json const& j, Until& u) {
    json const& v = j["until"];
    if (!v.is_object() || v.empty()) return badArgs("until must be {distance}, {position:{x, z, within}} or {ticks}");
    for (auto const& item : v.items())
        if (item.key() != "distance" && item.key() != "position" && item.key() != "ticks")
            return badArgs("unknown until condition '" + item.key() + "' (distance, position, ticks)");
    if (v.contains("distance")) {
        if (!v["distance"].is_number() || v["distance"].get<double>() <= 0) return badArgs("until.distance must be > 0 (blocks)");
        u.distance = v["distance"].get<double>();
    }
    if (v.contains("position")) {
        json const& p = v["position"];
        if (!p.is_object() || !p.contains("x") || !p.contains("z") || !p["x"].is_number() || !p["z"].is_number())
            return badArgs("until.position must be {x, z, within?}");
        u.hasPoint = true;
        u.px       = p["x"].get<double>();
        u.pz       = p["z"].get<double>();
        if (p.contains("within")) {
            if (!p["within"].is_number() || p["within"].get<double>() <= 0) return badArgs("until.position.within must be > 0");
            u.within = p["within"].get<double>();
        }
    }
    if (v.contains("ticks")) {
        if (!v["ticks"].is_number_integer() || v["ticks"].get<int64_t>() < 1) return badArgs("until.ticks must be >= 1");
        u.ticks = v["ticks"].get<int64_t>();
    }
    if (j.contains("ttlMs") || j.contains("ttlTicks")) return badArgs("until replaces ttlMs and ttlTicks: give timeoutMs for the longest wait");
    if (j.contains("timeoutMs")) {
        if (!j["timeoutMs"].is_number_integer() || j["timeoutMs"].get<int64_t>() < 1) return badArgs("timeoutMs must be >= 1");
        u.timeoutMs = std::min<int64_t>(j["timeoutMs"].get<int64_t>(), kMaxTtlMs);
    }
    u.any = true;
    return nullptr;
}

bool ownsOverride(Override const& o) {
    return gOverride.owner == o.owner && gOverride.gen == o.gen;
}

void releaseOverride(Override const* expected) {
    // Take these in the same order as a key refresh. No replacement can install its keys
    // between the ownership check and the key-up messages.
    std::lock_guard keys(gKeyMutex);
    {
        std::lock_guard lock(gMutex);
        if (expected && !ownsOverride(*expected)) return;
        gOverride = {};
    }
    applyKeysLocked(nullptr);
}

json waitUntil(Until const& u, Override const& o, WorldPose const& start, uint64_t startTick, json r) {
    auto const      connection = currentConnection();
    std::string     outcome;
    WorldPose       at = start;
    for (;;) {
        std::this_thread::sleep_until(std::min(o.deadline, Clock::now() + std::chrono::milliseconds(10)));
        at = worldPose();
        {
            std::lock_guard lock(gMutex);
            if (!ownsOverride(o)) {
                outcome = gOverride.gen ? "replaced" : "released";
                break;
            }
        }
        if (!at.inLevel) {
            outcome = "left";
            break;
        }
        // live() may have retired this same generation at its deadline already.
        if (Clock::now() >= o.deadline) {
            outcome = "timeout";
            break;
        }
        if (connection && connection->closed()) {
            outcome = "cancelled";
            break;
        }
        double moved   = std::hypot(at.x - start.x, at.z - start.z);
        bool   reached = (u.distance > 0 && moved >= u.distance) || (u.hasPoint && std::hypot(at.x - u.px, at.z - u.pz) <= u.within)
                    || (u.ticks > 0 && clientTicks() - startTick >= static_cast<uint64_t>(u.ticks));
        if (reached) {
            outcome = "reached";
            break;
        }
    }
    r["reached"]  = outcome == "reached";
    r["moved"]    = std::round(std::hypot(at.x - start.x, at.z - start.z) * 100) / 100;
    r["ticks"]    = clientTicks() - startTick;
    r["position"] = {{"x", at.x}, {"y", at.y}, {"z", at.z}};
    if (outcome == "reached") return r;
    r["ok"] = false;
    if (outcome == "timeout") {
        r["code"]  = "timeout";
        r["error"] = "input until: not there within timeoutMs";
    } else if (outcome == "left") {
        r["code"]  = "not_in_level";
        r["error"] = "input until: the client left the world";
    } else {
        r["code"]  = "busy";
        r["error"] = "input until: the move was " + outcome + " before it got there";
    }
    return r;
}

} // namespace

void installMoveInputHooks() {
    if (!options().gameHooks || gInstalled) return;
    gInstalled = true;
#if BEDD_MC_AT_LEAST(26, 32)
    int rawRc = 0, stateRc = 0;
    {
        HookPause pause;
        rawRc   = ExtractRawHidHook::hook(false);
        stateRc = UpdatePlayerStateHook::hook(false);
        // Both or neither: one alone would fight the keys of the fallback.
        if (rawRc != 0 || stateRc != 0) {
            if (rawRc == 0) ExtractRawHidHook::unhook(false);
            if (stateRc == 0) UpdatePlayerStateHook::unhook(false);
        } else {
            gRawHooked   = true;
            gStateHooked = true;
        }
    }
    if (viaHooks()) {
        log().info("input: ClientInputUpdateSystem hooks installed");
    } else {
        log().error("input: hooking ClientInputUpdateSystem failed (raw={} state={}); falling back to keys", rawRc, stateRc);
        gKeyTimer = std::jthread(keyTimer);
    }
#else
    log().info("input: ClientInputUpdateSystem hooks unavailable on this game version; using key fallback");
    gKeyTimer = std::jthread(keyTimer);
#endif
}

void uninstallMoveInputHooks() {
    if (!gInstalled) return;
    gInstalled = false;
    clearMoveInput();
    if (gKeyTimer.joinable()) {
        gKeyTimer.request_stop();
        gKeyTimer.join();
    }
#if BEDD_MC_AT_LEAST(26, 32)
    HookPause pause;
    if (gRawHooked.exchange(false)) ExtractRawHidHook::unhook(false);
    if (gStateHooked.exchange(false)) UpdatePlayerStateHook::unhook(false);
#endif
}

void clearMoveInput() { releaseOverride(nullptr); }

json moveInputOp(json const& j) {
    if (!options().gameHooks || !gInstalled) return disabled();
    json r{
        {"ok",  true                       },
        {"via", viaHooks() ? "hooks" : "keys"},
    };
    bool action = j.contains("move") || j.contains("jump") || j.contains("sneak") || j.contains("sprint") || j.contains("ttlMs")
        || j.contains("ttlTicks") || j.contains("until");
    Until until;
    WorldPose start;
    uint64_t startTick = 0;
    if (j.contains("until")) {
        if (json e = parseUntil(j, until); !e.is_null()) return e;
        start = worldPose();
        startTick = clientTicks();
        if (!start.inLevel)
            return {
                {"ok",    false                                },
                {"code",  "not_in_level"                       },
                {"error", "input until: not in a world"}
            };
    }
    if (!action) {
        auto o      = live();
        r["active"] = o.has_value();
        if (o && o->byTicks) r["ticksLeft"] = o->untilTick - std::min(o->untilTick, ttlTickNow());
        r["hooks"]  = {
            {"raw",   gRawHooked.load()  },
            {"state", gStateHooked.load()}
        };
        r["tick"]    = gTicks.load();
        r["applied"] = gApplied.load();
        return r;
    }
    Override o;
    try {
        if (j.contains("move")) {
            auto const& m = j.at("move");
            if (!m.is_object()) return badArgs("move must be {x, z}");
            o.x = std::clamp(m.value("x", 0.0f), -1.0f, 1.0f);
            o.z = std::clamp(m.value("z", 0.0f), -1.0f, 1.0f);
        }
        o.jump   = j.value("jump", false);
        o.sneak  = j.value("sneak", false);
        o.sprint = j.value("sprint", false);
        if (until.any) {
            o.active   = true;
            o.deadline = std::min(stepDeadline(), Clock::now() + std::chrono::milliseconds(until.timeoutMs));
        } else if (j.contains("ttlTicks")) {
            if (j.contains("ttlMs")) return badArgs("ttlMs and ttlTicks are exclusive");
            auto ticks = j.at("ttlTicks").get<int64_t>();
            if (ticks < 0) return badArgs("ttlTicks must be >= 0");
            if (ticks > 0 && clientTickStale(kTtlStale))
                return {
                    {"ok",    false                                         },
                    {"code",  "not_in_level"                                },
                    {"error", "ttlTicks: the client is not ticking (not in a world, or paused)"}
                };
            ticks       = std::min(ticks, kMaxTtlTicks);
            o.active    = ticks > 0;
            o.byTicks   = true;
            o.untilTick = ttlTickNow() + static_cast<uint64_t>(ticks);
        } else {
            auto ttl = j.value("ttlMs", int64_t{300});
            if (ttl < 0) return badArgs("ttlMs must be >= 0");
            ttl = std::min(ttl, kMaxTtlMs);
            o.active   = ttl > 0;
            o.deadline = Clock::now() + std::chrono::milliseconds(ttl);
        }
        o.owner    = currentClient();
    } catch (json::exception const& e) {
        return badArgs(e.what());
    }
    struct Cleanup {
        Override const& request;
        bool wait;
        ~Cleanup() {
            if (wait && request.gen) releaseOverride(&request);
        }
    } cleanup{o, until.any};
    {
        std::lock_guard keys(gKeyMutex);
        {
            std::lock_guard lock(gMutex);
            if (until.any && Clock::now() >= o.deadline)
                return {{"ok", false}, {"code", "timeout"}, {"error", "input until: timed out before moving"}};
            o.gen = ++gGen;
            gOverride = o;
        }
        if (!viaHooks()) {
            auto n = normalized(o);
            applyKeysLocked(o.active ? &n : nullptr);
        }
    }
    r["tick"] = gTicks.load();
    if (!until.any) return r;
    return waitUntil(until, o, start, startTick, std::move(r));
}

} // namespace bedd
