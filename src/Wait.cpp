// The `wait` op: hold the reply until the game is in a state, instead of a caller polling `world`
// or `ui` (and paying a request and a reply for every look). `until` holds the conditions, all of
// which must hold at once:
//   screen   the screen in front: the world snapshot's topScreen (every frame) or the UI's front
//            screen name (an Ore UI route), as `ui` calls it
//   inLevel  in a world with a local player, or not
//   ui       {find, present}: a visible control or text on the screen in front contains `find`
//            (present, the default) or none does
//   tick     the client tick count reached this; ticks: this many client ticks from now
//   ms       at least this long from now
// The world conditions are read from the snapshot the client thread takes (GameState.cpp), about
// every frame; the UI ones are read on the client thread about every 50 ms. Nothing here touches
// the game from this thread, so the op runs beside the input ops (concurrentOp).
#include "BeDD.h"
#include "UiTree.h"

#include <algorithm>
#include <chrono>
#include <string>
#include <thread>

#include <nlohmann/json.hpp>

namespace bedd {

namespace {

using json  = nlohmann::json;
using clock = std::chrono::steady_clock;
using namespace std::chrono_literals;

constexpr int  kDefaultTimeoutMs = 5000;
constexpr int  kMaxTimeoutMs     = 60000;
constexpr auto kWorldEvery       = 16ms;
constexpr auto kUiEvery          = 50ms;

json failWith(char const* code, std::string const& error) {
    return {
        {"ok",    false},
        {"code",  code },
        {"error", error}
    };
}

struct Until {
    bool        hasScreen = false;
    std::string screen;
    bool        hasInLevel = false, inLevel = false;
    bool        hasUi = false, uiPresent = true;
    std::string uiFind;
    bool        hasTick = false;
    uint64_t    tick    = 0;
    clock::time_point notBefore{};
};

// What was last seen, for the reply.
struct Seen {
    bool        world = false; // the world snapshot could be read (gameHooks)
    bool        inLevel = false;
    std::string topScreen;
    uint64_t    tick = 0;
    bool        ui = false; // the UI was read
    std::string uiScreen, uiLine;
};

json parse(json const& req, Until& u) {
    if (!req.contains("until") || !req["until"].is_object() || req["until"].empty())
        return failWith("bad_args", "wait needs \"until\": {screen, inLevel, ui:{find, present}, tick, ticks, ms}");
    json const& j = req["until"];
    for (auto const& item : j.items()) {
        std::string const& k = item.key();
        if (k != "screen" && k != "inLevel" && k != "ui" && k != "tick" && k != "ticks" && k != "ms")
            return failWith("bad_args", "unknown wait condition '" + k + "' (screen, inLevel, ui, tick, ticks, ms)");
    }
    if (j.contains("screen")) {
        if (!j["screen"].is_string() || j["screen"].get<std::string>().empty()) return failWith("bad_args", "until.screen must be a screen name");
        u.hasScreen = true;
        u.screen    = j["screen"].get<std::string>();
    }
    if (j.contains("inLevel")) {
        if (!j["inLevel"].is_boolean()) return failWith("bad_args", "until.inLevel must be true or false");
        u.hasInLevel = true;
        u.inLevel    = j["inLevel"].get<bool>();
    }
    if (j.contains("ui")) {
        json const& ui = j["ui"];
        if (!ui.is_object() || !ui.contains("find") || !ui["find"].is_string() || ui["find"].get<std::string>().empty())
            return failWith("bad_args", "until.ui must be {find: \"<text>\", present: true|false}");
        if (ui.contains("present") && !ui["present"].is_boolean()) return failWith("bad_args", "until.ui.present must be true or false");
        u.hasUi     = true;
        u.uiFind    = ui["find"].get<std::string>();
        u.uiPresent = ui.value("present", true);
    }
    if (j.contains("tick") && j.contains("ticks")) return failWith("bad_args", "until.tick and until.ticks are exclusive");
    if (j.contains("tick")) {
        if (!j["tick"].is_number_unsigned()) return failWith("bad_args", "until.tick must be a client tick count");
        u.hasTick = true;
        u.tick    = j["tick"].get<uint64_t>();
    }
    if (j.contains("ticks")) {
        if (!j["ticks"].is_number_integer() || j["ticks"].get<int64_t>() < 0) return failWith("bad_args", "until.ticks must be >= 0");
        u.hasTick = true;
        u.tick    = clientTicks() + j["ticks"].get<uint64_t>();
    }
    if (j.contains("ms")) {
        if (!j["ms"].is_number_integer() || j["ms"].get<int64_t>() < 0) return failWith("bad_args", "until.ms must be >= 0");
        u.notBefore = clock::now() + std::chrono::milliseconds(std::min<int64_t>(j["ms"].get<int64_t>(), kMaxTimeoutMs));
    }
    if ((u.hasUi || u.hasScreen) && !options().ui && !options().gameHooks)
        return failWith("disabled", "until.screen and until.ui need config \"ui\" or \"gameHooks\"");
    if (u.hasUi && !options().ui) return {{"ok", false}, {"code", "disabled"}, {"key", "ui"}, {"error", "until.ui is off (config.json \"ui\": true)"}};
    if (u.hasInLevel && !options().gameHooks) return disabledReply("until.inLevel");
    return nullptr;
}

void readWorld(Seen& s) {
    if (!options().gameHooks) return;
    json w = worldOp(json::object());
    if (!w.value("ok", false)) return;
    s.world     = true;
    s.inLevel   = w.value("inLevel", false) && !w["player"].is_null();
    s.topScreen = w.value("topScreen", std::string());
    s.tick      = w.value("tick", uint64_t{0});
}

json seenJson(Seen const& s) {
    json r = json::object();
    if (s.world) {
        r["inLevel"]   = s.inLevel;
        r["topScreen"] = s.topScreen;
    }
    r["tick"] = clientTicks();
    if (s.ui) {
        r["screen"] = s.uiScreen;
        if (!s.uiLine.empty()) r["line"] = s.uiLine;
    }
    return r;
}

} // namespace

json waitOp(json const& req) {
    Until u;
    if (json e = parse(req, u); !e.is_null()) return e;
    int timeoutMs = kDefaultTimeoutMs;
    if (req.contains("timeoutMs")) {
        if (!req["timeoutMs"].is_number_integer()) return failWith("bad_args", "timeoutMs must be an integer");
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 0, kMaxTimeoutMs);
    }
    auto const start    = clock::now();
    auto const deadline = start + std::chrono::milliseconds(timeoutMs);
    bool const needUi   = u.hasUi || (u.hasScreen && options().ui);
    Seen       seen;
    auto       nextUi = start;
    std::string uiError;
    // As of the last UI read (which is not taken every pass).
    bool uiScreenOk = false, uiOk = !u.hasUi;
    for (;;) {
        auto now = clock::now();
        readWorld(seen);
        // The UI is read only while the world conditions hold (or there are none), at its own pace.
        bool worldOk = (!u.hasInLevel || (seen.world && seen.inLevel == u.inLevel)) && (!u.hasTick || clientTicks() >= u.tick)
                    && now >= u.notBefore;
        bool worldScreenOk = !u.hasScreen || (seen.world && seen.topScreen == u.screen);
        if (needUi && worldOk && (!worldScreenOk || u.hasUi) && now >= nextUi) {
            nextUi = now + kUiEvery;
            json err;
            seen.ui = ui::frontMatch(u.hasUi ? u.uiFind : std::string(), 1000, seen.uiScreen, seen.uiLine, err);
            if (seen.ui) {
                uiScreenOk = u.hasScreen && seen.uiScreen == u.screen;
                if (u.hasUi) uiOk = u.uiPresent == !seen.uiLine.empty();
            } else {
                uiError = err.value("error", std::string());
            }
        }
        bool screenOk = worldScreenOk || uiScreenOk;
        if (worldOk && screenOk && uiOk) {
            json r       = seenJson(seen);
            r["ok"]      = true;
            r["waitedMs"] = std::chrono::duration_cast<std::chrono::milliseconds>(clock::now() - start).count();
            return r;
        }
        if (now >= deadline) {
            json r        = failWith("timeout", "the game did not reach the state within timeoutMs" + (uiError.empty() ? std::string() : " (ui: " + uiError + ")"));
            r["last"]     = seenJson(seen);
            r["waitedMs"] = std::chrono::duration_cast<std::chrono::milliseconds>(now - start).count();
            return r;
        }
        std::this_thread::sleep_for(std::min<clock::duration>(kWorldEvery, deadline - now));
    }
}

} // namespace bedd
