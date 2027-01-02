// The `world` op (config gameHooks): what the client shows and where its player is, so a pipe client
// (bedboo's router) can tell whether input reaches the world. A ClientLevelTickEvent listener takes
// the player's pose on the client thread every tick, a ClientInstance::update hook the screen state
// every frame; the op only copies the last snapshot and never touches the game from the pipe thread.
#include "BeDD.h"
#include "VersionCompat.h"

#include <atomic>
#include <mutex>

#include <nlohmann/json.hpp>

#include "ll/api/event/EventBus.h"
#include "ll/api/event/ListenerBase.h"
#include "ll/api/event/client/ClientExitLevelEvent.h"
#include "ll/api/event/client/ClientJoinLevelEvent.h"
#include "ll/api/event/world/ClientLevelTickEvent.h"
#include "ll/api/memory/Hook.h"
#include "ll/api/service/TargetedBedrock.h"

#include "mc/client/game/ClientInstance.h"
#include "mc/client/player/LocalPlayer.h"
#include "mc/deps/input/InputMode.h"
#include "mc/legacy/ActorRuntimeID.h"
#include "mc/world/actor/Actor.h"
#include "mc/world/item/ItemStack.h"
#include "mc/world/level/Level.h"
#include "mc/world/phys/HitResult.h"

namespace bedd {

namespace {

using json = nlohmann::json;

struct Snapshot {
    bool        inLevel = false;
    uint64_t    levelEpoch{};
    std::string topScreen;
    bool        mouseGrabbed = false;
    bool        showingMenu  = false;
    InputMode   inputMode    = InputMode::Undefined;
    bool        hasPlayer    = false;
    uint64_t    runtimeId{};
    Vec3        eye{};
    Vec2        rot{}; // x = pitch, y = yaw (degrees, as in player_auth_input)
    int         slot{};
    uint64_t    tick{};
    json        target;   // what the crosshair is on (null: nothing)
    json        heldItem; // the item in the selected slot (null: none)
};

ll::event::ListenerPtr gTick;
ll::event::ListenerPtr gJoin;
ll::event::ListenerPtr gExit;
std::atomic<bool>      gUpdateHooked{false}; // ClientInstance::update is hooked (screen fields every frame)

// Held for a copy only: the client thread never waits on the pipe.
std::mutex gMutex;
Snapshot   gSnap; // guarded by gMutex

char const* inputModeName(InputMode m) {
    switch (m) {
    case InputMode::Mouse: return "mouse";
    case InputMode::Touch: return "touch";
    case InputMode::GamePad: return "gamepad";
    case InputMode::MotionControllerDeprecated: return "motionController";
    default: return "undefined";
    }
}

// On the client thread: what the client shows. Every frame (the tick stops while a singleplayer
// game is paused, and outside worlds), and every tick in case the frame hook is missing.
void takeScreen(ClientInstance& ci) {
    std::string top     = ci.getTopScreenName();
    bool        grabbed = ci.getMouseGrabbed();
    bool        menu    = ci.isShowingMenu();
    InputMode   mode    = ci.getCurrentInputMode();
    std::lock_guard lock(gMutex);
    if (gSnap.topScreen != top) gSnap.topScreen = std::move(top);
    gSnap.mouseGrabbed = grabbed;
    gSnap.showingMenu  = menu;
    gSnap.inputMode    = mode;
}

char const* const kFaces[] = {"down", "up", "north", "south", "west", "east"};

// On the client thread: the block or entity the client's hit result points at.
json targetOf(LocalPlayer& p) {
    HitResult const& hit = p.getLevel().getHitResult();
    if (hit.mType == HitResultType::Tile) {
        return {
            {"type", "block"                                                },
            {"x",    hit.mBlock.x                                           },
            {"y",    hit.mBlock.y                                           },
            {"z",    hit.mBlock.z                                           },
            {"face", hit.mFacing < 6 ? kFaces[hit.mFacing] : "unknown"},
        };
    }
    if (hit.mType == HitResultType::Entity) {
        json e{
            {"type", "entity"}
        };
        if (Actor* a = hit.getEntity()) {
            e["runtimeId"]  = a->getRuntimeID().rawID;
            e["entityType"] = a->getTypeName();
        }
        return e;
    }
    return nullptr;
}

// On the client thread: the stack in the selected hotbar slot.
json heldItemOf(LocalPlayer& p) {
    ItemStack const& it = p.getSelectedItem();
    if (it.isNull()) return nullptr;
    return {
        {"name",  it.getTypeName()        },
        {"count", static_cast<int>(it.mCount)}
    };
}

// On the client thread, every client tick: the local player.
void takePose() {
    auto ci = ll::service::getClientInstance();
    if (!ci) return;
    if (!gUpdateHooked) takeScreen(*ci);
    {
        // Not between ClientExitLevelEvent and the next join: the player may be torn down.
        std::lock_guard lock(gMutex);
        if (!gSnap.inLevel) return;
    }
    Snapshot s;
    if (LocalPlayer* p = ci->getLocalPlayer()) {
        s.hasPlayer = true;
        s.runtimeId = p->getRuntimeID().rawID;
#if BEDD_MC_AT_LEAST(26, 20)
        s.eye       = p->getEyePos();
#else
        s.eye       = p->getHeadPos();
#endif
        s.rot       = p->getRotation();
        s.slot      = p->getSelectedItemSlot();
        s.target    = targetOf(*p);
        s.heldItem  = heldItemOf(*p);
    }
    std::lock_guard lock(gMutex);
    gSnap.hasPlayer = s.hasPlayer;
    gSnap.runtimeId = s.runtimeId;
    gSnap.eye       = s.eye;
    gSnap.rot       = s.rot;
    gSnap.slot      = s.slot;
    gSnap.target    = std::move(s.target);
    gSnap.heldItem  = std::move(s.heldItem);
    ++gSnap.tick;
}

} // namespace

// Outside the anonymous namespace: the macro's static members would be unused there.
#if BEDD_MC_AT_LEAST(26, 60)
LL_TYPE_INSTANCE_HOOK(ClientUpdateHook, ll::memory::HookPriority::Normal, ClientInstance, &ClientInstance::$update, bool, bool isInitFinished, bool allowGameUpdate) {
    bool r = origin(isInitFinished, allowGameUpdate);
    if (isInitFinished) takeScreen(*this);
    return r;
}
#else
LL_TYPE_INSTANCE_HOOK(ClientUpdateHook, ll::memory::HookPriority::Normal, ClientInstance, &ClientInstance::$update, bool, bool isInitFinished) {
    bool r = origin(isInitFinished);
    if (isInitFinished) takeScreen(*this);
    return r;
}
#endif


void startGameState() {
    if (!options().gameHooks || gTick) return;
    auto& bus = ll::event::EventBus::getInstance();
    gTick     = bus.emplaceListener<ll::event::ClientLevelTickEvent>([](ll::event::ClientLevelTickEvent&) {
        takePose();
    });
    gJoin = bus.emplaceListener<ll::event::ClientJoinLevelEvent>([](ll::event::ClientJoinLevelEvent&) {
        std::lock_guard lock(gMutex);
        gSnap.inLevel = true;
        ++gSnap.levelEpoch;
    });
    gExit = bus.emplaceListener<ll::event::ClientExitLevelEvent>([](ll::event::ClientExitLevelEvent&) {
        {
            std::lock_guard lock(gMutex);
            gSnap.inLevel   = false;
            gSnap.hasPlayer = false;
        }
        lookLevelExited();
    });
    {
        HookPause pause;
        gUpdateHooked = ClientUpdateHook::hook(false) == 0;
    }
    if (!gUpdateHooked) log().error("ClientInstance::update could not be hooked: `world` screen fields update only on client ticks");
}

void stopGameState() {
    auto& bus = ll::event::EventBus::getInstance();
    for (auto* l : {&gTick, &gJoin, &gExit}) {
        if (*l) bus.removeListener(*l);
        *l = nullptr;
    }
    if (gUpdateHooked) {
        HookPause pause;
        ClientUpdateHook::unhook(false);
        gUpdateHooked = false;
    }
}
WorldPose worldPose() {
    std::lock_guard lock(gMutex);
    return {gSnap.inLevel && gSnap.hasPlayer, gSnap.rot.y, gSnap.rot.x, gSnap.tick, gSnap.eye.x, gSnap.eye.y, gSnap.eye.z};
}

json disabledReply(char const* op) {
    return {
        {"ok",    false                                                         },
        {"code",  "disabled"                                                    },
        {"key",   "gameHooks"                                                   },
        {"error", std::string(op) + " is off (config.json \"gameHooks\": true)"}
    };
}

namespace {

json badFields(std::string const& error) {
    return {
        {"ok",    false     },
        {"code",  "bad_args"},
        {"error", error     }
    };
}

// With "fields" (["topScreen", "player.eye", ...]): only those of the reply, nested as in it; a
// field under a null player stays null.
json project(json full, json const& req) {
    if (!req.contains("fields")) return full;
    if (!req["fields"].is_array()) return badFields("fields must be an array of names (\"topScreen\", \"player.eye\", ...)");
    json r{
        {"ok", true}
    };
    for (auto const& f : req["fields"]) {
        if (!f.is_string()) return badFields("fields must be an array of names");
        std::string path = f.get<std::string>();
        json const* from = &full;
        json*       to   = &r;
        size_t      at   = 0;
        for (;;) {
            size_t      dot = path.find('.', at);
            std::string key = path.substr(at, dot == std::string::npos ? std::string::npos : dot - at);
            if (!from->is_object() || !from->contains(key)) {
                if (from->is_null()) break; // below a null player: it stays null
                return badFields("world has no field '" + path + "'");
            }
            from = &(*from)[key];
            if (dot == std::string::npos || from->is_null()) {
                (*to)[key] = *from;
                break;
            }
            if (!to->contains(key) || !(*to)[key].is_object()) (*to)[key] = json::object();
            to = &(*to)[key];
            at = dot + 1;
        }
    }
    return r;
}

} // namespace

json worldOp(json const& req) {
    if (!options().gameHooks) return disabledReply("world");
    Snapshot s;
    {
        std::lock_guard lock(gMutex);
        s = gSnap;
    }
    json r{
        {"ok",           true                       },
        {"inLevel",      s.inLevel                  },
        {"levelEpoch",   s.levelEpoch               },
        {"topScreen",    s.topScreen                },
        {"mouseGrabbed", s.mouseGrabbed             },
        {"showingMenu",  s.showingMenu              },
        {"inputMode",    inputModeName(s.inputMode) },
        {"tick",         s.tick                     },
        {"player",       nullptr                    },
    };
    if (s.inLevel && s.hasPlayer) {
        r["player"] = {
            {"runtimeId", s.runtimeId                                     },
            {"eye",       {{"x", s.eye.x}, {"y", s.eye.y}, {"z", s.eye.z}}},
            {"rot",       {{"yaw", s.rot.y}, {"pitch", s.rot.x}}          },
            {"slot",      s.slot                                          },
            {"heldItem",  s.heldItem                                      },
            {"target",    s.target                                        },
        };
    }
    return project(std::move(r), req);
}

} // namespace bedd
