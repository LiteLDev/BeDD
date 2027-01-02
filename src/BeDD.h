#pragma once

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdint>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <vector>

#include <nlohmann/json_fwd.hpp>

#include "ll/api/io/Logger.h"

// BeDD: drive a LeviLamina Minecraft Bedrock client without touching the real
// mouse, keyboard or foreground window.
//
// There is one way a game runs: headless, inside the manager window. Whenever the mod is loaded:
//   * Window.cpp subclasses the game window. It swallows the focus-loss messages (so the game never
//     pauses or releases its "focus") and every *real* client-area input message (so the user's
//     mouse and keys never reach the game), and it dispatches synthetic input posted by the control
//     WebSocket clients straight into the game's own window procedure. The window is a tool window
//     off screen.
//   * ApiHooks.cpp hooks the user32 calls through which the game would otherwise grab or read the
//     real devices (ClipCursor, SetCursorPos, GetCursorPos, GetAsyncKeyState, ...): they see the
//     virtual state below instead.
//   * Pipe.cpp serves the JSON control protocol over the WebSocket server of WsServer.cpp
//     (127.0.0.1, token in run\<pid>.json: Discovery.cpp).
//   * Manager.cpp: the manager (BeDD.exe's window) attaches over WebSocket and shows the game; with
//     config manager on, a game it does not attach in time, or whose manager goes away, closes.
namespace bedd {

[[nodiscard]] ll::io::Logger& log();

struct Options {
    /// Client-area size to apply once the window exists (0 = leave it alone).
    int clientWidth  = 0;
    int clientHeight = 0;
    /// Log message and API-hook statistics every few seconds.
    bool trace = false;
    /// WebSocket port on 127.0.0.1; 0 = an ephemeral one (run\<pid>.json tells which).
    int wsPort = 0;
    /// WebSocket clients served at once.
    int wsMaxClients = 8;
    /// Origin headers a WebSocket request may carry (a web page); any other one gets HTTP 403.
    std::vector<std::string> allowOrigins;
    /// The game closes when no manager attached within 30 s of its window existing, or when the
    /// attached manager's connection drops (3 s to attach again). Off: it stays (hidden) whatever happens.
    bool manager = true;
    /// Keep the game on the PC: wildcard bind()s become loopback ones (no firewall prompts) and
    /// servers off the PC are not queried (no bogus "LAN worlds").
    bool loopbackOnly = true;
    /// Host names / IPs loopbackOnly still lets the game reach (Remote mode's server): servers off
    /// the PC are queried, and UDP goes out on the PC's address towards them, to them only.
    std::vector<std::string> allowHosts;
    /// allowHosts has "*": `join` adds its host to allowHosts when it is off the PC (NetHooks.cpp
    /// allowHostNow), so the game can join any server without a restart; nothing else gets through.
    bool allowAnyHost = false;
    /// Where the world runs: "ClientOnly" (a local world), "ClientServer" (a BDS with BeDD on this
    /// PC), "Remote" (a server without BeDD). `BeDD.exe mod config --world-mode` writes it; `state` reports it.
    std::string mode = "ClientOnly";
    /// Mute the game (FMOD master channel group): headless games stay silent.
    /// Hook the client's own game systems for the world, look, input, slot, action and button ops.
    /// Off: those ops answer code:"disabled" and nothing is hooked.
    bool gameHooks = true;
    /// The tap (Tap.cpp, `{op:"tap", action:"subscribe"}`): the game packets the client receives and
    /// sends, with a join journal (TapJournal.cpp) so a reader can attach in the middle of a session.
    bool tap = true;
    /// With "tap": also tap singleplayer worlds and LAN worlds this client hosts (TapLoopback.cpp).
    /// Read as tap && tapLoopback, so it is off unless the tap is on.
    bool tapLoopback = true;
    /// Size cap of the tap's join journal (late attach); past it the replay reports complete:false.
    int tapJournalMiB = 128;
    /// Allow the `send` op: the local client sends serverbound packets a caller serialized (Send.cpp).
    bool allowSend = true;
    /// Packet ids `send` may send (text, command_request, command_block_update, book_edit). 1, 30, 144 and 147 are always refused.
    std::vector<int> sendAllow{9, 77, 78, 97};
    /// sendAllow "*": every packet id but the ones the client owns (login, handshakes, player_auth_input, ...; Send.cpp).
    bool sendAllowAll = false;
    /// Allow the `stack` op: the local client sends item stack requests a caller serialized (Stack.cpp).
    bool allowStack = true;
    /// Game speed, 0.05..20; 1 = normal. A client applies it on entering a world it hosts
    /// (TimeScale.cpp); a server once it has started, and broadcasts it to its players (LevelEvent 3007).
    float timeScale = 1.0f;
    /// The `ui` op and `mouse` with a ref (UiTree.cpp); uiMaxNodes caps the nodes of a snapshot.
    bool ui         = true;
    int  uiMaxNodes = 1000;
};

/// Read once in load() from <mod>/config/config.json.
[[nodiscard]] Options& options();

// ---------------------------------------------------------------------------------------------
// Virtual input state (what the hooked user32 calls report).
// ---------------------------------------------------------------------------------------------
namespace vstate {
void  setKey(int vk, bool down);
bool  keyDown(int vk);
SHORT keyState(int vk); // GetKeyState() format: 0x8000 = down, 0x0001 = toggled
void  setCursor(POINT client);
POINT cursor(); // client coordinates
void  releaseAll();
} // namespace vstate

// ---------------------------------------------------------------------------------------------
// Real (unhooked) user32 calls, for our own code.
// ---------------------------------------------------------------------------------------------
namespace real {
HWND GetForegroundWindow();
BOOL SetForegroundWindow(HWND h);
BOOL GetCursorPos(LPPOINT p);
SHORT GetAsyncKeyState(int vk);
BOOL  SetWindowPos(HWND h, HWND after, int x, int y, int cx, int cy, UINT flags);
} // namespace real

/// Pauses every other thread while a batch of hooks is (un)installed, as LeviLamina's HookRegistrar
/// does (one pause per batch; nothing may be logged while it lasts), but never while one of them is
/// inside the process heap (HookPause.cpp): the hooking code allocates, and a thread stopped in the
/// heap hung enable() for good.
class HookPause {
public:
    HookPause();
    ~HookPause();
    HookPause(HookPause const&)            = delete;
    HookPause& operator=(HookPause const&) = delete;
    /// Resume the threads now (before logging what the batch did).
    void end();

private:
    void resume();

    std::unique_lock<std::recursive_mutex> mLock;
    std::vector<HANDLE>                    mThreads;
    int                                    mRetries = 0;
    bool                                   mUnsafe  = false;
};

/// Already in load(): the game creates and shows its window before enable(), and that window must
/// be created hidden (CreateWindowExW) since the game does not pump messages until then. Idempotent.
void installApiHooks();
void uninstallApiHooks();
/// "Name=calls ..." of the hooked user32 functions the game has called (trace / "state" op).
[[nodiscard]] std::string apiHookStats();
/// The game holds the mouse (in a world: it confines and re-centres the cursor and turns the camera
/// with relative movement), as its hooked ClipCursor / SetCursorPos calls tell (`grabbed`).
[[nodiscard]] bool cursorGrabbed();

// ---------------------------------------------------------------------------------------------
// Window (Window.cpp)
// ---------------------------------------------------------------------------------------------
/// The subclassed game window, or nullptr while it does not exist yet.
[[nodiscard]] HWND gameWindow();
[[nodiscard]] bool gameThreadIsCurrent();
/// True while the window procedure handles a synthetic event (on the game thread).
[[nodiscard]] bool inSyntheticDispatch();

void startWindowWatcher();
void stopWindowWatcher();

/// One message for the game's window procedure, dispatched on the game thread in posting order.
struct Event {
    UINT   msg = 0;
    WPARAM wp  = 0;
    LPARAM lp  = 0;
    // Virtual state applied right before dispatch (so GetKeyState etc. agree with the message).
    int  vk     = -1;
    bool vkDown = false;
    bool moveCursor = false;
    POINT cursor{};
    // Synthetic raw mouse input (msg = WM_INPUT): lp is replaced by a handle that the hooked
    // GetRawInputData resolves to this data.
    bool        raw = false;
    RAWMOUSE    rawMouse{};
};

/// Queue events for the game thread. Returns false if there is no window yet.
bool post(Event const& e);
/// Wait until everything posted so far has been dispatched (false on timeout).
bool flush(std::chrono::milliseconds timeout);

/// Raw-input data of a synthetic WM_INPUT handle (nullptr if the handle is a real one).
[[nodiscard]] RAWMOUSE const* syntheticRawMouse(HRAWINPUT h);

/// Size the client area and keep the window off screen at the back, never activating it.
std::string applyWindowLayout(int clientW, int clientH);
/// Pretend the game just got the focus (WM_ACTIVATEAPP/WM_ACTIVATE/WM_SETFOCUS).
void fakeFocusGained();

/// Linked to the manager window, which shows the game (the "managed" field of ping and state).
void setManaged(bool on);
[[nodiscard]] bool managed();
/// Hooked ShowWindow, before the game first shows a top-level window: hide it right away.
void prepareFirstShow(HWND h);
/// True for the hidden game window: moves by the game are dropped, it stays off screen.
[[nodiscard]] bool keepOffScreen(HWND h);
/// Hooked CreateWindowExW: the game creates its window as a hidden tool window off screen.
[[nodiscard]] bool hideNewWindows();
void               markHidden(HWND h);
[[nodiscard]] int  offScreenLeft(int windowWidth);

struct Stats {
    std::atomic<uint64_t> synthetic{};
    std::atomic<uint64_t> swallowedInput{};
    std::atomic<uint64_t> swallowedFocus{};
    std::atomic<uint64_t> passed{};
    std::atomic<uint64_t> realForegroundSeen{};
};
[[nodiscard]] Stats& stats();

// ---------------------------------------------------------------------------------------------
// GameInput (GameInputHooks.cpp): Bedrock reads the mouse through GDK GameInput, not window messages.
// ---------------------------------------------------------------------------------------------
void installGameInputHooks();
void uninstallGameInputHooks();
/// GameInput mouse button bits (GameInputMouseButtons).
enum : int { kGiLeft = 0x1, kGiRight = 0x2, kGiMiddle = 0x4, kGiX1 = 0x8, kGiX2 = 0x10 };
/// Move / scroll / press the virtual GameInput mouse (what the game reads).
void gameInputMouse(int64_t dx, int64_t dy, int wheelNotches, int buttonMask, bool buttonDown);
[[nodiscard]] uint32_t    gameInputButtons();
[[nodiscard]] std::string gameInputStats();

// Audio.cpp: the game is silent (FMOD) unless the manager turned its sound on.
void installAudioHooks();
void uninstallAudioHooks();
/// Plays the game's sound on this PC (true) or keeps it silent (false, the default). False when
/// FMOD is not hooked.
bool                      setAudible(bool on);
[[nodiscard]] bool        audible();
[[nodiscard]] std::string audioStats();

// NetHooks.cpp: loopback-only network (no Windows Firewall prompts).
void                   installNetHooks();
void                   uninstallNetHooks();
[[nodiscard]] uint64_t loopbackRebinds();
[[nodiscard]] uint64_t serverQueriesRefused();
/// Datagrams to hosts off the PC that are not in allowHosts, refused (only while allowHosts names one).
[[nodiscard]] uint64_t sendsRefused();
/// allowHosts "*": let the game reach `host` from now on (resolved now; a host on the PC needs
/// nothing). False with `error` when allowHosts has no "*" or the host does not resolve.
[[nodiscard]] bool allowHostNow(std::string const& host, std::string& error);
/// What loopbackOnly lets the game reach off the PC: allowHosts as written, their addresses and the
/// hosts `join` added.
[[nodiscard]] std::vector<std::string> allowedHosts();

/// Trace.cpp: log the game's input events (trace mode only).
void startInputTrace();
void stopInputTrace();

// ---------------------------------------------------------------------------------------------
// Control protocol (Pipe.cpp) over the WebSocket server (WsServer.cpp), found through run\<pid>.json
// (Discovery.cpp)
// ---------------------------------------------------------------------------------------------
namespace ws {
class Connection;
}
/// Listens, then writes the discovery file.
void startControlServer();
/// Deletes the discovery file, closes the listener and every connection, and joins their threads.
void stopControlServer();
/// One request (a JSON object) of the control protocol -> one reply line (with the newline).
[[nodiscard]] std::string handleControlLine(std::string const& line);
/// The client (WebSocket connection) whose request the current thread handles (ids start at 1 and
/// are never reused); 0 off a client thread (the game thread). Tag per-client state with it.
[[nodiscard]] uint64_t currentClient();
/// The connection of currentClient() (nullptr off a client thread), e.g. for the tap to send on.
[[nodiscard]] std::shared_ptr<ws::Connection> currentConnection();
/// Runs `fn` on the current client's thread once the reply of the request it handles is sent
/// (the tap's first frame must follow its subscribe reply).
void afterReply(std::function<void()> fn);
/// Clients connected now.
[[nodiscard]] int connectedClients();
/// Called with the client's id once a client has disconnected, after its keys and buttons are
/// released: release what it owns. Runs on the departing client's thread with input ops
/// serialized; not called at shutdown. Register once, e.g. in enable().
void onClientGone(std::function<void(uint64_t)> fn);

// ---------------------------------------------------------------------------------------------
// Tap join journal (TapJournal.cpp): compacted clientbound frames since start_game, replayed to
// each new tap client (bedd::tap::gReplay).
// ---------------------------------------------------------------------------------------------
void installTapJournal();
void uninstallTapJournal();
struct TapJournalStats {
    bool     enabled = false;
    uint64_t frames = 0, bytes = 0;
    bool     complete = true;
    // Clientbound frames seen; replaced by a later frame with the same key; add_* frames pruned by
    // remove_entity; transient frames not kept; frames not kept past the cap; resets; replays.
    uint64_t seen = 0, compacted = 0, pruned = 0, transient = 0, overCap = 0, resets = 0, replays = 0;
};
[[nodiscard]] TapJournalStats tapJournalStats();

// ---------------------------------------------------------------------------------------------
// Manager (Manager.cpp): `{op:"manager", action:"attach"}` from BeDD.exe's window; config manager
// ---------------------------------------------------------------------------------------------
void startManagerLink();
void stopManagerLink();
/// The `manager` op (attach, or the status without an action) and the `close` op: whole replies.
[[nodiscard]] nlohmann::json managerOp(nlohmann::json const& req);
[[nodiscard]] nlohmann::json closeOp(nlohmann::json const& req);
/// The client is the attached manager connection (the only one that may turn the sound on or
/// forward the user's input: `manager` actions `audio` and `input`).
[[nodiscard]] bool isManagerClient(uint64_t client);

// ---------------------------------------------------------------------------------------------
// Tick cadence (TickCadence.cpp): the measured client tick interval, so waits follow the game speed.
// ---------------------------------------------------------------------------------------------
/// One client level tick listener (gameHooks, allowSend or allowStack).
void startTickCadence();
void stopTickCadence();
/// Client level ticks seen (any thread).
[[nodiscard]] uint64_t clientTicks();
/// The smoothed client tick interval: 50 ms at 20 TPS and faster, longer at a slower game speed.
[[nodiscard]] std::chrono::microseconds clientTickInterval();
/// No client tick within max(minimum, 20 tick intervals): not in a world, or paused.
[[nodiscard]] bool clientTickStale(std::chrono::milliseconds minimum = std::chrono::seconds(1));
/// A default timeout for `base` at 20 TPS, stretched by the game's slowdown up to `cap`.
[[nodiscard]] std::chrono::milliseconds tickScaled(std::chrono::milliseconds base, std::chrono::milliseconds cap);

// ---------------------------------------------------------------------------------------------
// World snapshot and absolute look (GameState.cpp, Look.cpp; config gameHooks)
// ---------------------------------------------------------------------------------------------
void startGameState();
void stopGameState();
struct WorldPose {
    bool     inLevel = false; // and the local player exists
    float    yaw{}, pitch{};  // degrees, as in player_auth_input
    uint64_t tick{};
    float    x{}, y{}, z{}; // the eye position
};
/// The last client-tick snapshot (any thread).
[[nodiscard]] WorldPose worldPose();
/// Replies of the `world` and `look` ops (client thread).
[[nodiscard]] nlohmann::json worldOp(nlohmann::json const& req);
[[nodiscard]] nlohmann::json lookOp(nlohmann::json const& req);
/// {ok:false, code:"disabled"} naming the gameHooks key.
[[nodiscard]] nlohmann::json disabledReply(char const* op);
void startLook();
void stopLook();
/// The client left its world: a pending look fails with not_in_level.
void lookLevelExited();

// ---------------------------------------------------------------------------------------------
// Tap (Tap.cpp, NetTap.cpp): binary WebSocket messages to one subscriber, only with config "tap"
// ---------------------------------------------------------------------------------------------
void startTap();
void stopTap();
/// The `tap` op: the status, or `action:"subscribe"` (the whole reply).
[[nodiscard]] nlohmann::json tapOp(nlohmann::json const& req);
/// The "tap" op status fields (JSON object).
[[nodiscard]] std::string tapInfo();
/// {hook name: installed} of the tap's hooks (JSON object, for "state").
[[nodiscard]] std::string tapHooks();

// ---------------------------------------------------------------------------------------------
// Loopback tap (TapLoopback.cpp): singleplayer and LAN-host worlds, re-serialized.
// ---------------------------------------------------------------------------------------------
void installTapLoopback();
void uninstallTapLoopback();
struct TapLoopbackStats {
    bool     enabled = false;
    int      hooks   = 0;
    int      link    = 0; // tap::Link
    uint64_t clientbound{}, echo{}, bytes{};
    uint64_t unpublished{}; // frames counted while no tap subscriber took them
    uint64_t guest{};       // clientbound packets to LAN guests (never published)
};
[[nodiscard]] TapLoopbackStats tapLoopbackStats();

// ---------------------------------------------------------------------------------------------
// Game actions (GameActions.cpp): the `slot`, `action` and `button` ops (config gameHooks).
// ---------------------------------------------------------------------------------------------
void installGameActions();
void uninstallGameActions();
/// Releases every button a `button` op holds (BeDD is unloading).
void releaseGameButtons();
/// Releases the buttons client `client` pressed through `button` (it disconnected).
void releaseGameButtonsOf(uint64_t client);
/// Reply of a `slot`, `action` or `button` request.
[[nodiscard]] nlohmann::json gameActionOp(std::string const& op, nlohmann::json const& req);
/// A `button`: whether it is held, how many of its holds have ended, and why the last one did
/// ("blockChanged", "targetMoved", "ticks", "noPlayer", "released").
struct ButtonState {
    bool        down     = false;
    uint64_t    releases = 0;
    std::string lastRelease;
};
[[nodiscard]] ButtonState buttonState(std::string const& button);

// ---------------------------------------------------------------------------------------------
// Dig (Dig.cpp): the `dig` op (config gameHooks): aim at a block, hold attack until it breaks.
// ---------------------------------------------------------------------------------------------
[[nodiscard]] nlohmann::json digOp(nlohmann::json const& req);

// ---------------------------------------------------------------------------------------------
// Move input (MoveInput.cpp): the "input" op, ClientInputUpdateSystem hooks with a dead-man TTL.
// ---------------------------------------------------------------------------------------------
/// When gameHooks is on; falls back to the default keymap's keys if the hooks do not install.
void installMoveInputHooks();
void uninstallMoveInputHooks();
/// Drop the move override now ("release", a control client disconnecting).
void clearMoveInput();
/// Drop the move override if client `client` set it (it disconnected).
/// The "input" op: the reply object (ok:false with a code on refusal).
[[nodiscard]] nlohmann::json moveInputOp(nlohmann::json const& request);

// ---------------------------------------------------------------------------------------------
// Batches and waits (Steps.cpp, Wait.cpp): the `steps` and `wait` ops.
// ---------------------------------------------------------------------------------------------
/// The `steps` op: the requests in order through handleControlLine, then `observe` (whole reply).
[[nodiscard]] nlohmann::json stepsOp(nlohmann::json const& req);
/// The `wait` op: the reply once every `until` condition holds, or timeout (whole reply).
[[nodiscard]] nlohmann::json waitOp(nlohmann::json const& req);

} // namespace bedd

// ---------------------------------------------------------------------------------------------
// Send (Send.cpp): allowlisted serverbound packets from a client (allowSend).
// ---------------------------------------------------------------------------------------------
#include <nlohmann/json_fwd.hpp>

namespace bedd {
/// Client level tick listener that sends queued packets on the client thread.
void installSend();
void uninstallSend();
/// The `send` op: the whole reply (`ok`, `code` on errors).
[[nodiscard]] nlohmann::json sendOp(nlohmann::json const& req);
/// `sent`, `refused`, `failed`, `lastError` for the "state" op.
[[nodiscard]] nlohmann::json sendStats();
} // namespace bedd

// ---------------------------------------------------------------------------------------------
// Stack (Stack.cpp): item stack requests from a client (allowStack).
// ---------------------------------------------------------------------------------------------
#include <nlohmann/json_fwd.hpp>

namespace bedd {
/// Client level tick listener and item stack response hook of the `stack` op.
void installStack();
void uninstallStack();
/// The `stack` op: the whole reply (`ok`, `code` on errors).
[[nodiscard]] nlohmann::json stackOp(nlohmann::json const& req);
} // namespace bedd

// ---------------------------------------------------------------------------------------------
// Time scale (TimeScale.cpp): the `timescale` op and config timeScale, client and local server.
// ---------------------------------------------------------------------------------------------
namespace bedd {
/// Tick listeners (rates, config timeScale on entry, reset on exit) and the SimTimeScale level event hook.
void installTimeScale();
void uninstallTimeScale();
/// The `timescale` op: the whole reply (`ok`, `code` on errors).
[[nodiscard]] nlohmann::json timeScaleOp(nlohmann::json const& req);
} // namespace bedd

// ---------------------------------------------------------------------------------------------
// Join (Join.cpp): the `join` op, the client joins a server by address.
// ---------------------------------------------------------------------------------------------
namespace bedd {
/// Level join/leave listeners (always: they also tell `state` where the client plays).
void installJoin();
void uninstallJoin();
/// The `join` op: the whole reply (`ok`, `code` on errors). Without `host`: the current connection.
[[nodiscard]] nlohmann::json joinOp(nlohmann::json const& req);
/// {inLevel, connection none|local|remote, host, port} for `state`.
[[nodiscard]] nlohmann::json connectionInfo();
} // namespace bedd

// ---------------------------------------------------------------------------------------------
// Server target (ServerTimeScale.cpp, target_type=server): BeDD inside a Bedrock Dedicated Server.
// ---------------------------------------------------------------------------------------------
#include <nlohmann/json_fwd.hpp>

namespace bedd {
/// Tick counter, config timeScale at ServerStartedEvent, the scale re-sent to each joining player.
void startServerTimeScale();
void stopServerTimeScale();
/// The server's `server`, `timescale` and `command` ops: the whole reply (`ok`, `code` on errors).
[[nodiscard]] nlohmann::json serverInfoOp(nlohmann::json const& req);
[[nodiscard]] nlohmann::json serverTimeScaleOp(nlohmann::json const& req);
[[nodiscard]] nlohmann::json serverCommandOp(nlohmann::json const& req);
} // namespace bedd
