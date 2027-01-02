// `slot`, `action`, `button` and `settings` ops (config `gameHooks`): hotbar slot, the game's own
// button actions (drop, inventory, perspective, pause, an arm swing), held mouse buttons counted in
// game ticks, and the client's render distance.
//
// The pipe thread never touches the game: it queues a command and waits (timeoutMs, default 1000,
// stretched at a slower game speed) until the next ClientLevelTickEvent, on the client thread, has applied it. Slot and actions
// press the keys of the default key map as window messages, released on the next tick, so the
// client sends mob_equipment, drops and opens screens itself: `slot` the hotbar key '1'..'9'
// (replied once the player holds the slot), drop Q, dropAll Ctrl+Q, inventory E, pause Escape.
// perspective calls ClientInputCallbacks::handleTogglePerspectiveButtonPress (since 1.26.60 the
// game exports none of the other handle* statics). Buttons drive the virtual GameInput mouse
// (GameInputHooks.cpp) like the `raw` op, but the tick listener releases them: after `holdTicks`
// ticks, or (`releaseOn:'blockChange'`) once the block the client's hit result pointed at when the
// button went down is gone or no longer targeted. So a hold never blocks the pipe.
//
// `action swing` calls LocalPlayer::swing, which plays the arm swing and sends the animate packet the
// client owns, with no attack. `settings renderDistance` sets the video option "Render Distance" in
// chunks, for each renderer (OptionID ViewDistance, DeferredViewDistance for Vibrant Visuals,
// RayTracingViewDistance), not saved to options.txt, and calls ClientInstance::updateChunkRadius, so
// the client sends request_chunk_radius itself.
#include "BeDD.h"
#include "VersionCompat.h"
#include "WsServer.h"

#include <algorithm>
#include <array>
#include <condition_variable>
#include <deque>
#include <memory>
#include <mutex>
#include <vector>

#include <nlohmann/json.hpp>

#include "ll/api/event/EventBus.h"
#include "ll/api/event/ListenerBase.h"
#include "ll/api/event/world/ClientLevelTickEvent.h"
#include "ll/api/service/TargetedBedrock.h"

#include "mc/client/game/ClientInputCallbacks.h"
#include "mc/client/game/ClientInstance.h"
#if BEDD_MC_AT_LEAST(26, 32)
#include "mc/client/options/IOptionRegistry.h"
#elif BEDD_MC_BEFORE(26, 20)
#include "mc/client/options/IOptions.h"
#endif
#include "mc/client/player/LocalPlayer.h"
#if BEDD_MC_AT_LEAST(26, 51)
#include "mc/options/option_types/IntOption.h"
#include "mc/options/option_types/OptionID.h"
#include "mc/options/option_types/OptionType.h"
#include "mc/world/item/HandSlot.h"
#endif
#include "mc/world/actor/ActorSwingSource.h"
#include "mc/world/level/BlockSource.h"
#include "mc/world/level/Level.h"
#include "mc/world/level/block/Block.h"
#include "mc/world/phys/HitResult.h"

namespace bedd {

namespace {

using json = nlohmann::json;
using namespace std::chrono_literals;

// attack, use, pick: the game's default mouse bindings.
struct ButtonDef {
    char const* name;
    int         vk;
    int         gi;
};
constexpr std::array<ButtonDef, 3> kButtons{
    {{"attack", VK_LBUTTON, kGiLeft}, {"use", VK_RBUTTON, kGiRight}, {"pick", VK_MBUTTON, kGiMiddle}}
};

constexpr std::array<char const*, 6> kActions{"drop", "dropAll", "inventory", "perspective", "pause", "swing"};

#if BEDD_MC_AT_LEAST(26, 51)
// The "Render Distance" options, one per renderer; the client uses the one of its graphics mode.
constexpr std::array<OptionID, 3> kViewDistanceOptions{OptionID::ViewDistance, OptionID::DeferredViewDistance, OptionID::RayTracingViewDistance};

// An IntOption (render distances are in chunks); nullptr if `id` is not one.
IntOption* intOption(ClientInstance& client, OptionID id) {
    auto opt = client.getOptions().getIfValid(id);
    if (!opt || !*opt || !(*opt)->mImpl.get() || (*opt)->mImpl->mOptionType != OptionType::Int) return nullptr;
    return static_cast<IntOption*>(*opt);
}
#endif

// {renderDistance}: the chunks the client uses now.
json renderDistance(ClientInstance& client) {
#if BEDD_MC_AT_LEAST(26, 32) || BEDD_MC_BEFORE(26, 20)
    return {{"renderDistance", client.getOptions().getViewDistanceChunks()}};
#else
    (void)client;
    return json::object();
#endif
}

// A completion belongs to one dig, even if several holds end before its waiter wakes.
struct DigHold {
    uint64_t                              generation{};
    std::chrono::steady_clock::time_point deadline;
    std::shared_ptr<ws::Connection>       connection;
    char const*                           reason = nullptr;
    uint64_t                              startTick{};

    bool disconnected() const { return connection && connection->closed(); }
};

struct Held {
    bool        down        = false;
    int64_t     releaseTick = -1; // -1 = no tick limit
    bool        onBlockChange = false;
    BlockPos    pos{};
    Block const* block = nullptr;
    uint64_t    owner = 0; // the client that pressed it (currentClient(); 0 = none)
    std::shared_ptr<DigHold> dig;
};

// One queued op, applied by the tick listener.
struct Command {
    std::string op;
    json        req;
    bool        done      = false;
    bool        cancelled = false; // the pipe gave up waiting
    json        reply;
    int         waitSlot  = -1; // slot: replied once the player holds it (hotbar key fallback)
    int64_t     waitUntil = 0;
    uint64_t    owner     = 0; // currentClient() of the request
    std::shared_ptr<DigHold> dig;
};

std::mutex                            gMutex; // everything below
std::condition_variable               gApplied;
std::deque<std::shared_ptr<Command>>  gQueue;
std::vector<std::shared_ptr<Command>> gWaiting; // slot commands waiting for the hotbar key
std::vector<int>                      gKeysUp;  // keys to release on the next tick, in this order
int64_t                               gKeyDownTick = 0;
std::array<Held, kButtons.size()>     gHeld{};
uint64_t                              gDigGeneration = 0;
int64_t                               gTick = 0;
int                                   gSlot = -1;
json                                  gRenderDistance; // renderDistance(), refreshed every 20 ticks (the probe)

ll::event::ListenerPtr gTickListener;

json fail(std::string_view code, std::string error) {
    return {
        {"ok",    false         },
        {"code",  code          },
        {"error", std::move(error)}
    };
}

void setButton(size_t b, bool down) {
    vstate::setKey(kButtons[b].vk, down);
    gameInputMouse(0, 0, 0, kButtons[b].gi, down);
}

void finishHeld(Held& h, char const* why) {
    if (h.dig) {
        h.dig->reason = why;
        gApplied.notify_all();
    }
    h = {};
}

void releaseHeld(size_t b, char const* why = "released") {
    if (gHeld[b].down) setButton(b, false);
    finishHeld(gHeld[b], why);
}

json heldNames() {
    json held = json::array();
    for (size_t b = 0; b < kButtons.size(); ++b)
        if (gHeld[b].down) held.push_back(kButtons[b].name);
    return held;
}

size_t buttonIndex(std::string const& name) {
    for (size_t b = 0; b < kButtons.size(); ++b)
        if (name == kButtons[b].name) return b;
    return kButtons.size();
}

// A key of the default key map, as a window message like the `key` op's.
void postKey(int vk, bool down) {
    UINT   sc = MapVirtualKeyW(static_cast<UINT>(vk), MAPVK_VK_TO_VSC);
    LPARAM lp = 1 | (static_cast<LPARAM>(sc & 0xFF) << 16);
    if (!down) lp |= (1LL << 30) | (1LL << 31);
    post(Event{.msg = static_cast<UINT>(down ? WM_KEYDOWN : WM_KEYUP), .wp = static_cast<WPARAM>(vk), .lp = lp, .vk = vk, .vkDown = down});
}

void releaseKeys() {
    for (int vk : gKeysUp) postKey(vk, false);
    gKeysUp.clear();
}

// Presses `keys` in order now; the tick listener releases them in reverse on the next tick.
void pressKeys(std::initializer_list<int> keys) {
    releaseKeys();
    for (int vk : keys) postKey(vk, true);
    gKeysUp.assign(std::rbegin(keys), std::rend(keys));
    gKeyDownTick = gTick;
}

bool inLevel() { return gTick > 0 && !clientTickStale(); }

// Why a releaseOn:blockChange hold ends now: "targetMoved" (the client's hit result no longer points
// at the block `h` was pressed on), "blockChanged" (that block changed or is gone), else nullptr.
char const* holdEnd(Held const& h, LocalPlayer& player) {
#if BEDD_MC_AT_LEAST(26, 40)
    Block const& now = player.getDimensionBlockSourceConst().getBlock(h.pos);
#else
    Block const& now = player.getDimensionBlockSource().getBlock(h.pos);
#endif
    // A successful break can advance the hit result to the block behind it on the same tick.
    if (&now != h.block || now.isAir()) return "blockChanged";
    HitResult const& hit = player.getLevel().getHitResult();
    if (hit.mType != HitResultType::Tile || hit.mBlock.x != h.pos.x || hit.mBlock.y != h.pos.y || hit.mBlock.z != h.pos.z)
        return "targetMoved";
    return nullptr;
}

// Client thread, under gMutex. A null reply = the command waits (gWaiting).
json apply(Command& c, ClientInstance& client, LocalPlayer& player) {
    // Input goes to the world only, like a hand on the keyboard: not while a screen is open.
    bool inWorld = client.getMouseGrabbed() && !client.isShowingMenu();
    json r{
        {"ok",   true },
        {"tick", gTick}
    };
    if (c.op == "slot") {
        if (!inWorld) return fail("busy", "a screen is open (" + client.getTopScreenName() + ")");
        int slot = c.req["slot"].get<int>();
        gSlot    = player.getSelectedItemSlot();
        if (gSlot != slot) {
            pressKeys({'1' + slot});
            c.waitSlot  = slot;
            c.waitUntil = gTick + 10;
            return nullptr;
        }
        r["slot"] = gSlot;
        r["via"]  = "none"; // already held
    } else if (c.op == "action") {
        std::string name = c.req["name"].get<std::string>();
        if (name == "swing") { // no key: it works with a screen open too
#if BEDD_MC_AT_LEAST(26, 51)
            bool off = c.req.value("hand", "main") == "off";
            player.swing(ActorSwingSource::None, off ? HandSlot::Offhand : HandSlot::Mainhand);
            r["hand"] = off ? "off" : "main";
#else
            player.swing(ActorSwingSource::None);
            r["hand"] = "main";
#endif
            r["name"] = name;
            return r;
        }
        // (Escape would close a screen instead of pausing, so pause waits for the world too)
        if (!inWorld) return fail("busy", "a screen is open (" + client.getTopScreenName() + ")");
        if (name == "drop") pressKeys({'Q'});
        else if (name == "dropAll") pressKeys({VK_CONTROL, 'Q'});
        else if (name == "inventory") pressKeys({'E'});
        else if (name == "perspective") ClientInputCallbacks::handleTogglePerspectiveButtonPress(client);
        else if (name == "pause") pressKeys({VK_ESCAPE});
        r["name"] = name;
    } else if (c.op == "settings") {
#if BEDD_MC_AT_LEAST(26, 51)
        int  want = c.req["renderDistance"].get<int>();
        bool any  = false;
        for (OptionID id : kViewDistanceOptions) {
            IntOption* o = intOption(client, id);
            if (!o) continue;
            o->set(want, false); // the option keeps it to its own values (VALUE_MIN/MAX do not tell them all)
            any = true;
        }
        if (!any) return fail("unavailable", "the game has no integer Render Distance option");
        client.updateChunkRadius();
        gRenderDistance = renderDistance(client);
        r.update(gRenderDistance);
        r["requested"] = want;
#else
        return fail("unavailable", "setting renderDistance requires Minecraft 1.26.51 or newer");
#endif
    } else { // button
        size_t      b      = buttonIndex(c.req["button"].get<std::string>());
        std::string action = c.req["action"].get<std::string>(); // down or click (up never queues)
        Held&       h      = gHeld[b];
        if (!inWorld) return fail("busy", "a screen is open (" + client.getTopScreenName() + ")");
        Held next;
        next.down  = true;
        next.owner = c.owner;
        bool onBlock = c.req.value("releaseOn", "") == "blockChange";
        int  ticks   = c.req.value("holdTicks", action == "click" && !onBlock ? 2 : 0);
        if (ticks > 0) next.releaseTick = gTick + ticks;
        if (onBlock) {
            HitResult const& hit = player.getLevel().getHitResult();
            if (hit.mType != HitResultType::Tile) return fail("refused", "releaseOn blockChange: no block is targeted");
            next.onBlockChange = true;
            next.pos           = hit.mBlock;
#if BEDD_MC_AT_LEAST(26, 40)
            next.block         = &player.getDimensionBlockSourceConst().getBlock(hit.mBlock);
#else
            next.block         = &player.getDimensionBlockSource().getBlock(hit.mBlock);
#endif
            r["block"]         = {
                {"x", hit.mBlock.x},
                {"y", hit.mBlock.y},
                {"z", hit.mBlock.z}
            };
            if (c.dig) {
                auto const& target = c.req.at("block");
                bool const matches = target.is_null() || (target.at("x") == hit.mBlock.x && target.at("y") == hit.mBlock.y
                                                          && target.at("z") == hit.mBlock.z);
                if (!matches || next.block->isAir()) {
                    json e = fail("refused", "dig: the requested block is obstructed or out of reach");
                    e["target"] = r["block"];
                    return e;
                }
                if (c.dig->disconnected()) return fail("busy", "dig: client disconnected");
                if (std::chrono::steady_clock::now() >= c.dig->deadline) return fail("timeout", "dig: timed out before attack");
                next.dig = c.dig;
                next.dig->startTick = clientTicks();
            }
        }
        // (the `release` op may have let go of it since the last tick)
        if (!h.down || !vstate::keyDown(kButtons[b].vk)) setButton(b, true);
        finishHeld(h, "replaced");
        h = std::move(next);
        r["button"] = kButtons[b].name;
        r["held"]   = heldNames();
    }
    return r;
}

void onTick() {
    std::lock_guard lock(gMutex);
    ++gTick;
    auto         client = ll::service::getClientInstance();
    LocalPlayer* player = client ? client->getLocalPlayer() : nullptr;
    if (player) gSlot = player->getSelectedItemSlot();
    if (client && (gTick % 20 == 1 || gRenderDistance.is_null())) gRenderDistance = renderDistance(*client);
    if (!gKeysUp.empty() && gTick > gKeyDownTick) releaseKeys();

    bool notify = false;
    std::erase_if(gWaiting, [&](std::shared_ptr<Command> const& c) {
        if (gSlot != c->waitSlot && gTick < c->waitUntil && !c->cancelled) return false;
        c->reply = gSlot == c->waitSlot ? json{{"ok", true}, {"tick", gTick}, {"slot", gSlot}, {"via", "keys"}}
                                        : fail("timeout", "the hotbar key did not select the slot");
        c->done  = true;
        notify   = true;
        return true;
    });
    for (auto& c : gQueue) {
        if (c->cancelled) continue;
        try {
            c->reply = player ? apply(*c, *client, *player) : fail("not_in_level", "no local player");
        } catch (std::exception const& e) {
            c->reply = fail("bad_args", e.what());
        }
        if (c->reply.is_null()) {
            gWaiting.push_back(c);
            continue;
        }
        c->done = true;
        notify  = true;
    }
    gQueue.clear();
    if (notify) gApplied.notify_all();

    for (size_t b = 0; b < kButtons.size(); ++b) {
        Held& h = gHeld[b];
        if (!h.down) continue;
        if (!vstate::keyDown(kButtons[b].vk)) { // released by the `release` op
            finishHeld(h, "released");
            continue;
        }
        bool        expired = h.releaseTick >= 0 && gTick >= h.releaseTick;
        char const* why     = expired ? "ticks" : nullptr;
        if (h.dig && h.dig->disconnected()) why = "disconnected";
        else if (h.dig && std::chrono::steady_clock::now() >= h.dig->deadline) why = "timeout";
        if (!why && h.onBlockChange) why = player ? holdEnd(h, *player) : "noPlayer";
        if (why) {
            if (options().trace) log().info("button {} released at tick {} ({})", kButtons[b].name, gTick, why);
            releaseHeld(b, why);
        }
    }
}

json disabled(std::string const& op) {
    return fail("disabled", "op '" + op + "' is off: set \"gameHooks\": true in config.json");
}

// Queue for the tick listener and wait for its reply.
json run(std::string const& op, json const& req) {
    auto timeout = req.contains("timeoutMs") ? std::chrono::milliseconds(std::clamp(req["timeoutMs"].get<int>(), 50, 60000))
                                             : tickScaled(1000ms, 60000ms);
    auto c       = std::make_shared<Command>(Command{op, req});
    c->owner     = currentClient();
    std::unique_lock lock(gMutex);
    if (!inLevel()) return fail("not_in_level", "not in a world");
    gQueue.push_back(c);
    if (!gApplied.wait_for(lock, timeout, [&] { return c->done; })) {
        c->cancelled = true;
        return fail("timeout", "the game did not tick within the timeout");
    }
    return c->reply;
}

} // namespace

void installGameActions() {
    if (!options().gameHooks || gTickListener) return;
    gTickListener = ll::event::EventBus::getInstance().emplaceListener<ll::event::ClientLevelTickEvent>(
        [](ll::event::ClientLevelTickEvent&) { onTick(); }
    );
    log().info("game actions (slot, action, button): {}", gTickListener ? "on" : "listener failed");
}

void uninstallGameActions() {
    if (gTickListener) ll::event::EventBus::getInstance().removeListener(gTickListener);
    gTickListener = nullptr;
    releaseGameButtons();
}

// A client that disconnects lets go of its open-ended holds (`down` without holdTicks or releaseOn).
// A hold with an end runs to it: a one-shot caller sends `click` and hangs up at once, and the click
// must still last its ticks. A releaseOn hold whose block never changes ends kOrphanTicks later.
constexpr int64_t kOrphanTicks = 1200;

void releaseGameButtonsOf(uint64_t client) {
    std::lock_guard lock(gMutex);
    for (auto& c : gQueue) {
        if (!c->dig || c->owner != client) continue;
        c->cancelled = true;
        gApplied.notify_all();
    }
    for (size_t b = 0; b < kButtons.size(); ++b) {
        Held& h = gHeld[b];
        if (!h.down || h.owner != client) continue;
        if (h.dig) {
            releaseHeld(b, "disconnected");
            continue;
        }
        h.owner = 0;
        if (h.releaseTick >= 0) continue;
        if (h.onBlockChange) {
            h.releaseTick = gTick + kOrphanTicks;
            continue;
        }
        log().info("client {} left holding button {}: released", client, kButtons[b].name);
        releaseHeld(b);
    }
}

void releaseGameButtons() {
    std::lock_guard lock(gMutex);
    for (auto& c : gQueue)
        if (c->dig) c->cancelled = true;
    gApplied.notify_all();
    for (size_t b = 0; b < kButtons.size(); ++b) releaseHeld(b);
    releaseKeys();
}

json digAttack(json const& block, std::chrono::steady_clock::time_point deadline) {
    using Clock = std::chrono::steady_clock;
    if (!options().gameHooks || !gTickListener) return disabled("dig");
    auto c             = std::make_shared<Command>();
    c->op              = "button";
    c->req             = {{"button", "attack"}, {"action", "down"}, {"releaseOn", "blockChange"}, {"block", block}};
    c->owner           = currentClient();
    c->dig             = std::make_shared<DigHold>();
    c->dig->connection = currentConnection();
    c->dig->deadline   = deadline;

    std::unique_lock lock(gMutex);
    if (!inLevel()) return fail("not_in_level", "dig: not in a world");
    if (Clock::now() >= deadline) return fail("timeout", "dig: timed out before attack");
    c->dig->generation = ++gDigGeneration;
    // The lock covers both the ownership check and release, including on exceptions.
    struct Cleanup {
        std::shared_ptr<Command> const& command;
        ~Cleanup() {
            if (!command->done) std::erase(gQueue, command);
            size_t const b = buttonIndex("attack");
            auto const&  h = gHeld[b];
            if (h.owner == command->owner && h.dig && h.dig->generation == command->dig->generation) releaseHeld(b);
        }
    } cleanup{c};
    gQueue.push_back(c);
    bool inWorld = worldPose().inLevel;
    while (inWorld && !c->cancelled && !c->dig->disconnected() && Clock::now() < deadline) {
        if (c->done && (!c->reply.value("ok", false) || c->dig->reason)) break;
        gApplied.wait_until(lock, std::min(deadline, Clock::now() + 10ms));
        inWorld = worldPose().inLevel;
    }
    if (!c->done) {
        if (!inWorld) return fail("not_in_level", "dig: the player left the world");
        if (c->cancelled || c->dig->disconnected()) return fail("busy", "dig: cancelled before attack");
        return fail("timeout", "dig: timed out before attack");
    }
    if (!c->reply.value("ok", false)) return std::move(c->reply);
    auto const& d = *c->dig;
    if (d.reason) c->reply["reason"] = d.reason;
    else if (!inWorld) c->reply["reason"] = "noPlayer";
    else c->reply["reason"] = d.disconnected() ? "disconnected" : "timeout";
    c->reply["ticks"] = clientTicks() - d.startTick;
    return std::move(c->reply);
}

nlohmann::json gameActionOp(std::string const& op, nlohmann::json const& req) {
    if (!options().gameHooks || !gTickListener) return disabled(op);
    if (req.contains("timeoutMs") && !req["timeoutMs"].is_number_integer()) return fail("bad_args", "timeoutMs must be an integer");
    bool query = !req.contains(op == "slot" ? "slot" : op == "action" ? "name" : op == "settings" ? "renderDistance" : "button");
    if (op == "slot") {
        if (query) {
            std::lock_guard lock(gMutex);
            return {
                {"ok",   true                                     },
                {"slot", inLevel() && gSlot >= 0 ? json(gSlot) : json()}
            };
        }
        if (!req["slot"].is_number_integer() || req["slot"].get<int>() < 0 || req["slot"].get<int>() > 8)
            return fail("bad_args", "slot must be 0..8");
    } else if (op == "action") {
        if (query) return {{"ok", true}, {"names", kActions}};
        auto const& n = req["name"];
        if (!n.is_string() || std::ranges::find(kActions, n.get<std::string>()) == kActions.end())
            return fail("bad_args", "name must be one of drop, dropAll, inventory, perspective, pause, swing");
        if (req.contains("hand") && req["hand"] != "main" && req["hand"] != "off") return fail("bad_args", "hand must be 'main' or 'off'");
    } else if (op == "settings") {
        if (query) {
            std::lock_guard lock(gMutex);
            json r       = gRenderDistance.is_null() ? json{{"renderDistance", nullptr}} : gRenderDistance;
            r["ok"]      = true;
            r["inLevel"] = inLevel();
            return r;
        }
        if (!req["renderDistance"].is_number_integer() || req["renderDistance"].get<int64_t>() < 1 || req["renderDistance"].get<int64_t>() > 255)
            return fail("bad_args", "renderDistance: chunks, 1..255");
    } else { // button
        if (query) {
            std::lock_guard lock(gMutex);
            return {{"ok", true}, {"held", heldNames()}};
        }
        auto const& b      = req["button"];
        std::string action = req.value("action", "click");
        if (!b.is_string() || buttonIndex(b.get<std::string>()) == kButtons.size())
            return fail("bad_args", "button must be attack, use or pick");
        if (action != "down" && action != "up" && action != "click")
            return fail("bad_args", "action must be down, up or click");
        if (req.contains("holdTicks") && (!req["holdTicks"].is_number_integer() || req["holdTicks"].get<int>() < 1))
            return fail("bad_args", "holdTicks must be a positive integer");
        if (req.contains("releaseOn") && req["releaseOn"] != "blockChange")
            return fail("bad_args", "releaseOn must be 'blockChange'");
        if (action == "up") { // also while the game does not tick (e.g. a paused singleplayer world)
            std::lock_guard lock(gMutex);
            releaseHeld(buttonIndex(b.get<std::string>()));
            return {{"ok", true}, {"button", b}, {"held", heldNames()}};
        }
        json full      = req;
        full["action"] = action;
        return run(op, full);
    }
    return run(op, req);
}

} // namespace bedd
