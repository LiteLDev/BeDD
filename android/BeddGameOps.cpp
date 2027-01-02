#include "BeddGameOps.h"
#include "BeddNetOps.h"
#include "UiJsonAndroid.h"

#include <dlfcn.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <mutex>
#include <queue>
#include <string>
#include <string_view>
#include <thread>
#include <utility>

namespace bedd::android {

namespace {

using json  = nlohmann::json;
using Clock = std::chrono::steady_clock;

using CiUpdateFn                  = bool (*)(void* ci, bool a, bool b);
using CiGetLocalPlayerFn          = void* (*)(void* ci);
using CiBoolFn                    = bool (*)(void* ci);
using CiVoidFn                    = void (*)(void* ci);
using CiGetOptionsFn              = void* (*)(void* ci);
using CiGetInputModeFn            = int (*)(void* ci);
using CiRequestLeaveGameFn        = void (*)(void* ci, bool switchScreen, bool b2);
using McSetSimTimePauseFn         = void (*)(void* mc, bool pause);
using McGetSimPausedFn            = bool (*)(void* mc);
using DeleteVoidFn                = void (*)(void* p);
using PlayerInventorySelectSlotFn = bool (*)(void* supplies, int32_t slot, uint8_t containerId);
using OptionsGetFn                = void* (*)(void* options, uint32_t optionId);
using OptionsGetViewDistanceFn    = int32_t (*)(void* options);
using OptionNotifyFn              = void (*)(void* observer, void* option);
using CiusTickFn                  = void (*)(void* self, void* execCtx);
using LpSwingFn                   = void (*)(void* lp, int32_t swingSource, bool offhand);
using MihButtonOpFn               = void (*)(void* fnObj, void* focusImpact, void* ci);
using GmVoidFn                    = void (*)(void* gm);

struct Vec2 {
    float x = 0.0f;
    float y = 0.0f;
};

struct Vec3 {
    float x = 0.0f;
    float y = 0.0f;
    float z = 0.0f;
};

struct ActorRotationData {
    float pitch     = 0.0f;
    float yaw       = 0.0f;
    float prevPitch = 0.0f;
    float prevYaw   = 0.0f;
};

using LpTurnFn = void (*)(void* localPlayer, Vec2 const* delta);

// Verified against libminecraftpe.so (arm64-v8a Android NDK libc++ std::__ndk1::basic_string<char>):
// sizeof == 24, alignof == 8.
// Short (SSO): (bytes[0] & 1) == 0, len = bytes[0] >> 1 (<= 22), chars at bytes[1..1+len].
// Long:        (bytes[0] & 1) == 1, words[0] = cap | 1, words[1] = size, words[2] = char* data.
// Non-trivial destructor guarantees AAPCS64/Itanium ABI indirect return via x8 (sret).
struct alignas(8) McLibcxxString {
    uint64_t words[3]{0, 0, 0};

    McLibcxxString() noexcept = default;
    McLibcxxString(McLibcxxString const&) = delete;
    McLibcxxString& operator=(McLibcxxString const&) = delete;
    ~McLibcxxString() noexcept {}
};
static_assert(sizeof(McLibcxxString) == 24, "McLibcxxString must match libc++ std::string size");

using CiGetTopScreenNameFn          = McLibcxxString (*)(void* ci);
using CiConnectToThirdPartyServerFn = void (*)(void* ci, McLibcxxString const* host, int port);

struct GameTask {
    std::function<void(void* ci)> fn;
    std::mutex                    mtx;
    std::condition_variable       cv;
    bool                          done      = false;
    bool                          cancelled = false;
};

constexpr float kMinTimeScale = 0.05f;
constexpr float kMaxTimeScale = 20.0f;
constexpr float kMinPitch     = -89.9f;
constexpr float kMaxPitch     = 89.9f;

// TBI-safe pointer sanity check (Android arm64 may tag top byte of heap pointers).
inline uintptr_t stripTag(uintptr_t p) noexcept {
    return p & 0x00FFFFFFFFFFFFFFULL;
}

inline bool isSanePtr(void const* p) noexcept {
    return stripTag(reinterpret_cast<uintptr_t>(p)) >= 0x10000ULL;
}

inline bool isSaneAddr(uintptr_t p) noexcept {
    return stripTag(p) >= 0x10000ULL;
}

template <typename T>
inline T readField(void const* base, int32_t offset) noexcept {
    T val{};
    std::memcpy(&val, reinterpret_cast<uint8_t const*>(base) + offset, sizeof(T));
    return val;
}

template <typename T>
inline void writeField(void* base, int32_t offset, T const& val) noexcept {
    std::memcpy(reinterpret_cast<uint8_t*>(base) + offset, &val, sizeof(T));
}

void appendWorldState(json& out, void* player, GameAnchors const& a) {
    if (!a.levelTick && !a.dimension) return;
    using GetPtr = void* (*)(void*);
    auto* source = reinterpret_cast<GetPtr>(a.actorGetDimensionBlockSourceVa)(player);
    if (!isSanePtr(source) || stripTag(readField<uintptr_t>(source, 0)) != a.vtableBlockSource) return;

    if (a.dimension && isSanePtr(readField<void*>(source, a.blockSourceDimensionOff))) {
        using GetId = int32_t (*)(void*);
        out["dimension"] = reinterpret_cast<GetId>(a.blockSourceGetDimensionIdVa)(source);
    }
    if (!a.levelTick) return;
    auto* level = reinterpret_cast<GetPtr>(a.blockSourceGetLevelVa)(source);
    if (!isSanePtr(level)) return;

    // A client level must inherit the resolved getter and provide a live getLevelData override.
    uintptr_t const vt = stripTag(readField<uintptr_t>(level, 0));
    int32_t const tickVoff = a.levelGetCurrentTickSlot * 8;
    if (vt < a.relroStart || vt >= a.relroEnd || a.relroEnd - vt < 8u + std::max(tickVoff, a.levelGetLevelDataVoff))
        return;
    auto const* table = reinterpret_cast<void const*>(vt);
    if (readField<uintptr_t>(table, tickVoff) != a.levelGetCurrentTickVa
        || !a.isValidCodePtr(readField<uintptr_t>(table, a.levelGetLevelDataVoff))) return;

    // Tick const& is returned in x0; tickID is the full unsigned first word.
    auto const* tick = reinterpret_cast<GetPtr>(a.levelGetCurrentTickVa)(level);
    if (isSanePtr(tick)) out["levelTick"] = readField<uint64_t>(tick, 0);
}

float wrapDegrees(float d) noexcept {
    d = std::fmod(d, 360.0f);
    if (d <= -180.0f) d += 360.0f;
    if (d > 180.0f) d -= 360.0f;
    return d;
}

char const* inputModeName(int mode) noexcept {
    switch (mode) {
    case 1: return "mouse";
    case 2: return "touch";
    case 3: return "gamepad";
    case 4: return "motionController";
    default: return "undefined";
    }
}

json makeError(char const* code, std::string msg) {
    return json{
        {"ok",    false         },
        {"code",  code          },
        {"error", std::move(msg)},
    };
}

// Global runtime state (singleton backing BeddGameOps)
std::mutex            gStateMutex;
GameAnchors           gAnchors;
GameAnchors           gDetourAnchors; // Immutable snapshot captured before installing hooks for lock-free detour access
GameOpsHookBackend    gBackend{};
std::string           gStatusReason = "not initialized";
bool                  gInitialized  = false;
std::atomic<bool>     gUpdateHooked{false};
std::atomic<bool>     gInputHooked{false};
std::atomic<bool>     gStopping{false};
void*                 gOrigUpdate{nullptr};
void*                 gOrigCiusTick{nullptr};
std::atomic<void*>    gClientInstance{nullptr};
std::atomic<uint64_t> gUpdateTicks{0};
std::atomic<uint64_t> gInputTicks{0};
std::atomic<uint64_t> gInputApplied{0};
std::atomic<float>    gTargetTimeScale{0.0f}; // <= 0 means no persistent override
std::atomic<void*>    gMcDeleteFn{nullptr};

// Cached raw pointers/offsets for lock-free use inside ClientInstance::update detour
std::atomic<int32_t>   gCiMinecraftOff{-1};
std::atomic<int32_t>   gMcSimTimerOff{-1};
std::atomic<int32_t>   gTimerTimeScaleOff{-1};
std::atomic<uintptr_t> gMcGetSimPausedVa{0};

// Continuous locomotion override state (applied in ClientInputUpdateSystemInternal::tick detour)
struct MoveOverride {
    float             x      = 0.0f; // left - right
    float             z      = 0.0f; // forward - back
    bool              jump   = false;
    bool              sneak  = false;
    bool              sprint = false;
    bool              active = false;
    Clock::time_point deadline{};
};

constexpr float kMoveDeadzone     = 0.3f;
constexpr int   kMinInputTtlMs    = 50;
constexpr int   kMaxInputTtlMs    = 30000;
constexpr int   kDefaultInputTtl  = 3000;

std::mutex   gInputMutex;
MoveOverride gMoveOverride{};
bool         gMoveWritten = false; // Client-thread flag: last tick wrote RawMoveInputComponent

// Held button state (attack=0, use=1, pick=2), ticked down in ClientInstance::update detour
constexpr std::array<char const*, 3> kButtonNames = {"attack", "use", "pick"};

struct HeldButton {
    bool     down           = false;
    bool     hasAutoRelease = false;
    uint64_t releaseAtTick  = 0;
};

std::mutex                gButtonMutex;
std::array<HeldButton, 3> gHeldButtons{};
std::atomic<bool>         gReleaseButtonsRequested{false};

std::mutex                            gTaskMutex;
std::queue<std::shared_ptr<GameTask>> gTaskQueue;

void resolveMcDeleteFn() {
    if (gMcDeleteFn.load(std::memory_order_acquire) != nullptr) return;
    void* sym = nullptr;
    if (void* h = ::dlopen("libminecraftpe.so", RTLD_NOLOAD | RTLD_NOW)) {
        sym = ::dlsym(h, "_ZdlPv");
        ::dlclose(h);
    }
    if (!sym) {
        sym = ::dlsym(RTLD_DEFAULT, "_ZdlPv");
    }
    if (!sym) {
        sym = reinterpret_cast<void*>(&std::free);
    }
    gMcDeleteFn.store(sym, std::memory_order_release);
}

std::string callGetTopScreenName(void* ci, uintptr_t fnVa) {
    if (!isSanePtr(ci) || fnVa == 0) return {};
    auto           fn = reinterpret_cast<CiGetTopScreenNameFn>(fnVa);
    McLibcxxString raw = fn(ci);

    if ((raw.words[0] & 1ULL) == 0ULL) {
        // Short (SSO) string
        size_t const len = std::min<size_t>(static_cast<size_t>((raw.words[0] & 0xFFULL) >> 1u), 22u);
        auto const*  buf = reinterpret_cast<char const*>(raw.words) + 1;
        return std::string(buf, len);
    }

    // Long heap-allocated string: copy and free using libminecraftpe.so's operator delete
    size_t const len = static_cast<size_t>(raw.words[1]);
    auto*        ptr = reinterpret_cast<char*>(raw.words[2]);
    std::string  out;
    if (isSanePtr(ptr)) {
        size_t const safeLen = std::min<size_t>(len, 4096u);
        out.assign(ptr, safeLen);
        auto delFn = reinterpret_cast<DeleteVoidFn>(gMcDeleteFn.load(std::memory_order_acquire));
        if (delFn) {
            delFn(ptr);
        }
    }
    return out;
}

bool isLoadingScreenName(std::string const& screen) {
    if (screen.empty()) return true;
    std::string lower;
    lower.reserve(screen.size());
    for (unsigned char const ch : screen) {
        lower.push_back(static_cast<char>(std::tolower(ch)));
    }
    static constexpr std::array<std::string_view, 6> kLoadingTokens = {
        "loading",
        "splash",
        "cubemap",
        "progress_screen",
        "screen_loading",
        "world_loading",
    };
    for (std::string_view const token : kLoadingTokens) {
        if (lower.find(token) != std::string::npos) {
            return true;
        }
    }
    return false;
}

void buildConstMcString(std::string const& src, McLibcxxString& dst) noexcept {
    dst.words[0] = 0;
    dst.words[1] = 0;
    dst.words[2] = 0;
    if (src.size() <= 22u) {
        auto* bytes = reinterpret_cast<uint8_t*>(dst.words);
        bytes[0]    = static_cast<uint8_t>(src.size() << 1u);
        if (!src.empty()) {
            std::memcpy(bytes + 1, src.data(), src.size());
        }
        bytes[1u + src.size()] = 0;
    } else {
        dst.words[0] = ((static_cast<uint64_t>(src.size()) + 16ULL) & ~1ULL) | 1ULL;
        dst.words[1] = static_cast<uint64_t>(src.size());
        dst.words[2] = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(src.c_str()));
    }
}

void enforceTimeScaleIfNeeded(void* ci) noexcept {
    float const target = gTargetTimeScale.load(std::memory_order_relaxed);
    if (target <= 0.0f) return;

    int32_t const   mcOff = gCiMinecraftOff.load(std::memory_order_relaxed);
    int32_t const   tmOff = gMcSimTimerOff.load(std::memory_order_relaxed);
    int32_t const   tsOff = gTimerTimeScaleOff.load(std::memory_order_relaxed);
    uintptr_t const gpVa  = gMcGetSimPausedVa.load(std::memory_order_relaxed);
    if (mcOff < 0 || tmOff < 0 || tsOff < 0 || gpVa == 0) return;

    void* mc = readField<void*>(ci, mcOff);
    if (!isSanePtr(mc)) return;
    void* timer = readField<void*>(mc, tmOff);
    if (!isSanePtr(timer)) return;

    // Never fight simulation pause
    bool const paused = reinterpret_cast<McGetSimPausedFn>(gpVa)(mc);
    if (paused) return;

    float const cur = readField<float>(timer, tsOff);
    if (std::fabs(cur - target) > 1e-4f) {
        writeField<float>(timer, tsOff, target);
    }
}

void drainGameTasks(void* ci) {
    std::queue<std::shared_ptr<GameTask>> local;
    {
        std::lock_guard lock(gTaskMutex);
        if (gTaskQueue.empty()) return;
        local.swap(gTaskQueue);
    }
    while (!local.empty()) {
        auto task = std::move(local.front());
        local.pop();
        if (!task) continue;
        if (!gStopping.load(std::memory_order_acquire) && task->fn) {
            task->fn(ci);
        }
        {
            std::lock_guard tlock(task->mtx);
            task->done = true;
        }
        task->cv.notify_all();
    }
}

void* lookupRawMoveInputComponent(void* lp, GameAnchors const& a) noexcept {
    if (!isSanePtr(lp) || !a.canInput) return nullptr;
    void* reg = readField<void*>(lp, a.actorEnttRegistryOff);
    if (!isSanePtr(reg)) return nullptr;
    uint32_t const entity = readField<uint32_t>(lp, a.actorEnttEntityOff);

    uintptr_t const bucketsBegin = readField<uintptr_t>(reg, a.enttBucketsBeginOff);
    uintptr_t const bucketsEnd   = readField<uintptr_t>(reg, a.enttBucketsEndOff);
    if (!isSaneAddr(bucketsBegin) || bucketsEnd <= bucketsBegin) return nullptr;
    uint64_t const bucketCount = (bucketsEnd - bucketsBegin) >> 3u;
    if (bucketCount == 0 || (bucketCount & (bucketCount - 1u)) != 0u) return nullptr;

    uintptr_t const nodesBegin = readField<uintptr_t>(reg, a.enttNodesBeginOff);
    uintptr_t const nodesEnd   = readField<uintptr_t>(reg, a.enttNodesEndOff);
    if (!isSaneAddr(nodesBegin) || nodesEnd <= nodesBegin) return nullptr;
    uint64_t const nodeCount = (nodesEnd - nodesBegin) >> 5u;

    uint64_t const bucketIdx = static_cast<uint64_t>(a.rawMoveInputEnttHash) & (bucketCount - 1u);
    auto const*    buckets   = reinterpret_cast<uint64_t const*>(bucketsBegin);
    uint64_t       nodeIdx   = buckets[bucketIdx];

    void* storage = nullptr;
    for (int hop = 0; hop < 64 && nodeIdx != UINT64_MAX; ++hop) {
        if (nodeIdx >= nodeCount) return nullptr;
        uintptr_t const nodeAddr = nodesBegin + (nodeIdx << 5u);
        uint32_t const  h        = readField<uint32_t>(reinterpret_cast<void const*>(nodeAddr), 0x8);
        if (h == a.rawMoveInputEnttHash) {
            storage = readField<void*>(reinterpret_cast<void const*>(nodeAddr), 0x10);
            break;
        }
        nodeIdx = readField<uint64_t>(reinterpret_cast<void const*>(nodeAddr), 0x0);
    }
    if (!isSanePtr(storage)) return nullptr;

    uintptr_t const sparseBegin = readField<uintptr_t>(storage, a.enttSparsePagesOff);
    uintptr_t const sparseEnd   = readField<uintptr_t>(storage, a.enttSparsePagesOff + 8);
    if (!isSaneAddr(sparseBegin) || sparseEnd <= sparseBegin) return nullptr;
    uint64_t const sparsePageCount = (sparseEnd - sparseBegin) >> 3u;
    uint64_t const pageIdx         = (static_cast<uint64_t>(entity) >> 11u) & 0x7Fu;
    if (pageIdx >= sparsePageCount) return nullptr;

    auto const* sparsePages = reinterpret_cast<void* const*>(sparseBegin);
    void*       sparsePage  = sparsePages[pageIdx];
    if (!isSanePtr(sparsePage)) return nullptr;

    uint32_t const slot   = entity & 0x7FFu;
    uint32_t const packed = reinterpret_cast<uint32_t const*>(sparsePage)[slot];
    if ((packed ^ (entity & 0xFFFC0000u)) > 0x3FFFEu) return nullptr;

    uintptr_t const densePagesAddr = readField<uintptr_t>(storage, a.enttDensePagesOff);
    if (!isSaneAddr(densePagesAddr)) return nullptr;
    uint64_t const densePageIdx = (static_cast<uint64_t>(packed) >> 7u) & 0x7FFu;
    void*          densePage    = reinterpret_cast<void* const*>(densePagesAddr)[densePageIdx];
    if (!isSanePtr(densePage)) return nullptr;

    uint64_t const elemIdx = static_cast<uint64_t>(packed & 0x7Fu);
    return reinterpret_cast<uint8_t*>(densePage) + elemIdx * static_cast<uint64_t>(a.rawMoveInputSizeof);
}

inline void setBitFlag(uint8_t* flagBase, int32_t flagIdx, bool on) noexcept {
    if (flagIdx < 0 || flagIdx >= 64) return;
    auto*          words = reinterpret_cast<uint32_t*>(flagBase);
    uint32_t const mask  = 1u << static_cast<uint32_t>(flagIdx & 31);
    if (on) {
        words[flagIdx >> 5] |= mask;
    } else {
        words[flagIdx >> 5] &= ~mask;
    }
}

void writeMoveToRawComponent(void* rawComp, GameAnchors const& a, MoveOverride const* ov) noexcept {
    auto* flagBase = reinterpret_cast<uint8_t*>(rawComp) + a.rawMoveInputFlagValuesOff;
    if (ov != nullptr) {
        setBitFlag(flagBase, a.moveFlagUp, ov->z > kMoveDeadzone);
        setBitFlag(flagBase, a.moveFlagDown, ov->z < -kMoveDeadzone);
        setBitFlag(flagBase, a.moveFlagLeft, ov->x > kMoveDeadzone);
        setBitFlag(flagBase, a.moveFlagRight, ov->x < -kMoveDeadzone);
        setBitFlag(flagBase, a.moveFlagJump, ov->jump);
        setBitFlag(flagBase, a.moveFlagSneak, ov->sneak);
        setBitFlag(flagBase, a.moveFlagSprint, ov->sprint);
        Vec2 const analog{ov->x, ov->z};
        writeField<Vec2>(rawComp, a.rawMoveInputAnalogMoveVectorOff, analog);
    } else {
        setBitFlag(flagBase, a.moveFlagUp, false);
        setBitFlag(flagBase, a.moveFlagDown, false);
        setBitFlag(flagBase, a.moveFlagLeft, false);
        setBitFlag(flagBase, a.moveFlagRight, false);
        setBitFlag(flagBase, a.moveFlagJump, false);
        setBitFlag(flagBase, a.moveFlagSneak, false);
        setBitFlag(flagBase, a.moveFlagSprint, false);
        Vec2 const zero{0.0f, 0.0f};
        writeField<Vec2>(rawComp, a.rawMoveInputAnalogMoveVectorOff, zero);
    }
}

void ciusTickDetour(void* self, void* execCtx) {
    gInputTicks.fetch_add(1u, std::memory_order_relaxed);

    if (!gStopping.load(std::memory_order_acquire)) {
        MoveOverride snap{};
        bool         shouldApply = false;
        bool         shouldClear = false;
        {
            std::lock_guard lock(gInputMutex);
            if (gMoveOverride.active) {
                if (Clock::now() >= gMoveOverride.deadline) {
                    gMoveOverride.active = false;
                } else {
                    snap        = gMoveOverride;
                    shouldApply = true;
                }
            }
            if (!shouldApply && gMoveWritten) {
                shouldClear = true;
            }
        }

        if (shouldApply || shouldClear) {
            void*              ci = gClientInstance.load(std::memory_order_acquire);
            GameAnchors const& a  = gDetourAnchors;
            if (isSanePtr(ci) && a.canInput) {
                bool const inGame      = reinterpret_cast<CiBoolFn>(a.ciIsInGameVa)(ci);
                bool const showingMenu = reinterpret_cast<CiBoolFn>(a.ciIsShowingMenuVa)(ci);
                if (inGame) {
                    void* lp = reinterpret_cast<CiGetLocalPlayerFn>(a.ciGetLocalPlayerVa)(ci);
                    void* rc = isSanePtr(lp) ? lookupRawMoveInputComponent(lp, a) : nullptr;
                    if (isSanePtr(rc)) {
                        if (shouldApply && !showingMenu) {
                            writeMoveToRawComponent(rc, a, &snap);
                            gMoveWritten = true;
                            gInputApplied.fetch_add(1u, std::memory_order_relaxed);
                        } else if (gMoveWritten) {
                            writeMoveToRawComponent(rc, a, nullptr);
                            gMoveWritten = false;
                        }
                    }
                } else {
                    gMoveWritten = false;
                }
            }
        }
    }

    auto orig = reinterpret_cast<CiusTickFn>(__atomic_load_n(&gOrigCiusTick, __ATOMIC_ACQUIRE));
    if (orig) {
        orig(self, execCtx);
    }
}

void dispatchButtonEdgeOnGameThread(void* ci, GameAnchors const& a, size_t idx, bool down) noexcept {
    if (!isSanePtr(ci) || idx >= 3u) return;
    uintptr_t fnVa = 0;
    switch (idx) {
    case 0: fnVa = down ? a.mihBtnAttackDownVa : a.mihBtnAttackUpVa; break;
    case 1: fnVa = down ? a.mihBtnUseDownVa : a.mihBtnUseUpVa; break;
    case 2: fnVa = down ? a.mihBtnPickDownVa : a.mihBtnPickUpVa; break;
    default: break;
    }

    if (a.isValidCodePtr(fnVa)) {
        uint64_t dummyFocus = 0;
        reinterpret_cast<MihButtonOpFn>(fnVa)(nullptr, &dummyFocus, ci);
        return;
    }

    // Fallback for versions (e.g. 1.26.10.4) where up-callback was not emitted as a separate rodata xref
    if (!down && idx == 1u && a.gmReleaseUsingItemSlot >= 0 && a.playerGameModeOff >= 0
        && a.isValidCodePtr(a.ciIsInGameVa) && a.isValidCodePtr(a.ciGetLocalPlayerVa)) {
        if (reinterpret_cast<CiBoolFn>(a.ciIsInGameVa)(ci)) {
            void* lp = reinterpret_cast<CiGetLocalPlayerFn>(a.ciGetLocalPlayerVa)(ci);
            if (isSanePtr(lp)) {
                void* gm = readField<void*>(lp, a.playerGameModeOff);
                if (isSanePtr(gm)) {
                    uintptr_t const gmVt = readField<uintptr_t>(gm, 0);
                    if (isSaneAddr(gmVt)) {
                        uintptr_t const relFn =
                            readField<uintptr_t>(reinterpret_cast<void const*>(gmVt), a.gmReleaseUsingItemSlot * 8);
                        if (a.isValidCodePtr(relFn)) {
                            reinterpret_cast<GmVoidFn>(relFn)(gm);
                        }
                    }
                }
            }
        }
    }
}

json heldButtonNamesLocked() {
    json arr = json::array();
    for (size_t i = 0; i < kButtonNames.size(); ++i) {
        if (gHeldButtons[i].down) arr.push_back(kButtonNames[i]);
    }
    return arr;
}

void tickHeldButtonsOnGameThread(void* ci, uint64_t curTick) noexcept {
    bool const           releaseAll = gReleaseButtonsRequested.exchange(false, std::memory_order_acq_rel);
    std::array<bool, 3>  toRelease{};
    bool                 any = false;
    {
        std::lock_guard lock(gButtonMutex);
        for (size_t i = 0; i < gHeldButtons.size(); ++i) {
            auto& h = gHeldButtons[i];
            if (!h.down) continue;
            if (releaseAll || (h.hasAutoRelease && curTick >= h.releaseAtTick)) {
                h.down           = false;
                h.hasAutoRelease = false;
                h.releaseAtTick  = 0;
                toRelease[i]     = true;
                any              = true;
            }
        }
    }
    if (!any) return;
    GameAnchors const& a = gDetourAnchors;
    for (size_t i = 0; i < toRelease.size(); ++i) {
        if (toRelease[i]) {
            dispatchButtonEdgeOnGameThread(ci, a, i, false);
        }
    }
}

bool clientInstanceUpdateDetour(void* ci, bool a, bool b) {
    auto orig = reinterpret_cast<CiUpdateFn>(__atomic_load_n(&gOrigUpdate, __ATOMIC_ACQUIRE));
    bool ret  = orig ? orig(ci, a, b) : false;

    if (!gStopping.load(std::memory_order_relaxed) && isSanePtr(ci)) {
        gClientInstance.store(ci, std::memory_order_release);
        uint64_t const tick = gUpdateTicks.fetch_add(1u, std::memory_order_relaxed) + 1u;
        enforceTimeScaleIfNeeded(ci);
        tickHeldButtonsOnGameThread(ci, tick);
        netOps().onGameTick(ci);
        drainGameTasks(ci);
    }
    return ret;
}

} // namespace

bool BeddGameOps::init(GameOpsHookBackend backend, std::atomic<bool> const* cancelled) {
    std::lock_guard lock(gStateMutex);
    gStopping.store(false, std::memory_order_release);
    gBackend     = backend;
    gInitialized = true;
    gAnchors = resolveGameAnchors(cancelled);
    if (cancelled && cancelled->load()) return false;
    gDetourAnchors = gAnchors;
    resolveMcDeleteFn();

    gCiMinecraftOff.store(gAnchors.ciMinecraftOff, std::memory_order_release);
    gMcSimTimerOff.store(gAnchors.mcSimTimerOff, std::memory_order_release);
    gTimerTimeScaleOff.store(gAnchors.timerTimeScaleOff, std::memory_order_release);
    gMcGetSimPausedVa.store(gAnchors.mcGetSimPausedVa, std::memory_order_release);

    if (!gAnchors.mcpeFound) {
        gStatusReason = "libminecraftpe.so not loaded";
        gUpdateHooked.store(false, std::memory_order_release);
        return false;
    }

    if (!gAnchors.canHookUpdate) {
        gStatusReason = "ClientInstance::update anchor unresolved";
        gUpdateHooked.store(false, std::memory_order_release);
        return false;
    }

    if (!gBackend.hook) {
        gStatusReason = "hook backend unavailable";
        gUpdateHooked.store(false, std::memory_order_release);
        return false;
    }

    if (!gUpdateHooked.load(std::memory_order_acquire)) {
        void* target = reinterpret_cast<void*>(gAnchors.ciUpdateVa);
        __atomic_store_n(&gOrigUpdate, nullptr, __ATOMIC_RELEASE);
        bool const hooked = gBackend.hook(target, reinterpret_cast<void*>(&clientInstanceUpdateDetour), &gOrigUpdate);
        if (hooked && __atomic_load_n(&gOrigUpdate, __ATOMIC_ACQUIRE) != nullptr) {
            gUpdateHooked.store(true, std::memory_order_release);
            gStatusReason.clear();
        } else {
            if (hooked && gBackend.unhook) {
                gBackend.unhook(target, reinterpret_cast<void*>(&clientInstanceUpdateDetour));
            }
            __atomic_store_n(&gOrigUpdate, nullptr, __ATOMIC_RELEASE);
            gStatusReason = "failed to install ClientInstance::update hook";
            gUpdateHooked.store(false, std::memory_order_release);
            return false;
        }
    }

    // Install optional Wave 2A hook on ClientInputUpdateSystemInternal::tick for `input` op
    if (gAnchors.canInput && gAnchors.isValidCodePtr(gAnchors.ciusTickVa)
        && !gInputHooked.load(std::memory_order_acquire)) {
        void* ciusTarget = reinterpret_cast<void*>(gAnchors.ciusTickVa);
        __atomic_store_n(&gOrigCiusTick, nullptr, __ATOMIC_RELEASE);
        bool const hooked = gBackend.hook(ciusTarget, reinterpret_cast<void*>(&ciusTickDetour), &gOrigCiusTick);
        if (hooked && __atomic_load_n(&gOrigCiusTick, __ATOMIC_ACQUIRE) != nullptr) {
            gInputHooked.store(true, std::memory_order_release);
        } else {
            if (hooked && gBackend.unhook) {
                gBackend.unhook(ciusTarget, reinterpret_cast<void*>(&ciusTickDetour));
            }
            __atomic_store_n(&gOrigCiusTick, nullptr, __ATOMIC_RELEASE);
            gAnchors.notes.emplace_back("failed to install ClientInputUpdateSystemInternal::tick hook");
            gInputHooked.store(false, std::memory_order_release);
        }
    }

    return true;
}

void BeddGameOps::releaseOverrides() {
    {
        std::lock_guard lock(gInputMutex);
        gMoveOverride.active = false;
    }
    gReleaseButtonsRequested.store(true, std::memory_order_release);
}

void BeddGameOps::shutdown() {
    gStopping.store(true, std::memory_order_release);
    gTargetTimeScale.store(0.0f, std::memory_order_release);
    releaseOverrides();
    {
        std::lock_guard lock(gButtonMutex);
        gHeldButtons = {};
    }
    gReleaseButtonsRequested.store(false, std::memory_order_release);

    // Wake all pending game-thread waiters immediately so close/disable never deadlocks
    {
        std::queue<std::shared_ptr<GameTask>> pending;
        {
            std::lock_guard lock(gTaskMutex);
            pending.swap(gTaskQueue);
        }
        while (!pending.empty()) {
            auto task = std::move(pending.front());
            pending.pop();
            if (!task) continue;
            {
                std::lock_guard tlock(task->mtx);
                task->cancelled = true;
                task->done      = true;
            }
            task->cv.notify_all();
        }
    }

    std::lock_guard lock(gStateMutex);
    if (gInputHooked.exchange(false, std::memory_order_acq_rel)) {
        if (gBackend.unhook && gAnchors.ciusTickVa != 0) {
            gBackend.unhook(
                reinterpret_cast<void*>(gAnchors.ciusTickVa),
                reinterpret_cast<void*>(&ciusTickDetour)
            );
        }
    }
    __atomic_store_n(&gOrigCiusTick, nullptr, __ATOMIC_RELEASE);
    if (gUpdateHooked.exchange(false, std::memory_order_acq_rel)) {
        if (gBackend.unhook && gAnchors.ciUpdateVa != 0) {
            gBackend.unhook(
                reinterpret_cast<void*>(gAnchors.ciUpdateVa),
                reinterpret_cast<void*>(&clientInstanceUpdateDetour)
            );
        }
    }
    __atomic_store_n(&gOrigUpdate, nullptr, __ATOMIC_RELEASE);
    gClientInstance.store(nullptr, std::memory_order_release);
}

bool BeddGameOps::isReady() const {
    return gUpdateHooked.load(std::memory_order_acquire) && !gStopping.load(std::memory_order_acquire);
}

GameOpsStatus BeddGameOps::getStatus() const {
    std::lock_guard lock(gStateMutex);
    GameOpsStatus   st;
    st.initialized  = gInitialized;
    st.updateHooked = gUpdateHooked.load(std::memory_order_acquire);
    st.inputHooked  = gInputHooked.load(std::memory_order_acquire);
    st.canJsonUi    = gAnchors.canJsonUi;
    st.canInput     = gAnchors.canInput;
    st.hasClient    = gClientInstance.load(std::memory_order_acquire) != nullptr;
    st.updateTicks  = gUpdateTicks.load(std::memory_order_relaxed);
    st.inputTicks   = gInputTicks.load(std::memory_order_relaxed);
    st.reason       = gStatusReason;
    return st;
}

GameAnchors BeddGameOps::getAnchors() const {
    std::lock_guard lock(gStateMutex);
    return gAnchors;
}

nlohmann::json BeddGameOps::getAnchorsJson() const {
    std::lock_guard lock(gStateMutex);
    return gAnchors.toJson();
}

nlohmann::json BeddGameOps::getAnchorsSummaryJson() const {
    std::lock_guard lock(gStateMutex);
    return gAnchors.toSummaryJson();
}

bool BeddGameOps::runOnGameThread(std::function<void(void* ci)> fn, int timeoutMs, std::string& outError) {
    if (gStopping.load(std::memory_order_acquire)) {
        outError = "BeDD is shutting down";
        return false;
    }
    if (!gUpdateHooked.load(std::memory_order_acquire)) {
        outError = "ClientInstance::update hook is not active";
        return false;
    }

    auto task = std::make_shared<GameTask>();
    task->fn  = std::move(fn);
    {
        std::lock_guard lock(gTaskMutex);
        if (gStopping.load(std::memory_order_acquire)) {
            outError = "BeDD is shutting down";
            return false;
        }
        gTaskQueue.push(task);
    }

    int const        clampedMs = std::clamp(timeoutMs, 50, 30000);
    std::unique_lock tlock(task->mtx);
    bool const       finished = task->cv.wait_for(tlock, std::chrono::milliseconds(clampedMs), [&] {
        return task->done || gStopping.load(std::memory_order_acquire);
    });
    if (!finished) {
        outError = "timed out waiting for Minecraft game thread";
        return false;
    }
    if (task->cancelled || gStopping.load(std::memory_order_acquire)) {
        outError = "game-thread task cancelled during shutdown";
        return false;
    }
    return true;
}

// =============================================================================
// Op 1: world
// =============================================================================
nlohmann::json BeddGameOps::opWorld(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canWorld || !isReady()) {
        return makeError("unavailable", "world op unavailable (game anchors or update hook not ready)");
    }

    int timeoutMs = 2000;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    json        out;
    std::string err;
    bool const  ran = runOnGameThread(
        [&](void* ci) {
            std::string const screen      = callGetTopScreenName(ci, a.ciGetTopScreenNameVa);
            bool const        inGame      = reinterpret_cast<CiBoolFn>(a.ciIsInGameVa)(ci);
            bool const        showingMenu = reinterpret_cast<CiBoolFn>(a.ciIsShowingMenuVa)(ci);
            int const         inputRaw    = reinterpret_cast<CiGetInputModeFn>(a.ciGetCurrentInputModeVa)(ci);

            bool  mouseGrabbed = false;
            void* mg           = readField<void*>(ci, a.ciMinecraftGameOff);
            if (isSanePtr(mg)) {
                mouseGrabbed = readField<uint8_t>(mg, a.mgMouseGrabbedOff) != 0;
            }

            void* lp = inGame ? reinterpret_cast<CiGetLocalPlayerFn>(a.ciGetLocalPlayerVa)(ci) : nullptr;

            out = json{
                {"ok",           true                                         },
                {"screen",       screen                                       },
                {"inGame",       inGame                                       },
                {"showingMenu",  showingMenu                                  },
                {"mouseGrabbed", mouseGrabbed                                 },
                {"inputMode",    inputModeName(inputRaw)                      },
                {"inputModeRaw", inputRaw                                     },
                {"ticks",        gUpdateTicks.load(std::memory_order_relaxed) },
                {"localPlayer",  inGame && isSanePtr(lp)                      },
                {"pos",          nullptr                                      },
                {"rot",          nullptr                                      },
                {"slot",         nullptr                                      },
            };

            if (inGame && isSanePtr(lp)) {
                appendWorldState(out, lp, a);
                void* svc = readField<void*>(lp, a.actorStateVectorOff);
                if (isSanePtr(svc)) {
                    Vec3 const pos = readField<Vec3>(svc, 0);
                    out["pos"]     = json::array({pos.x, pos.y, pos.z});
                }
                void* rotComp = readField<void*>(lp, a.actorRotationOff);
                if (isSanePtr(rotComp)) {
                    ActorRotationData const rot = readField<ActorRotationData>(rotComp, 0);
                    out["rot"]                  = json::array({rot.pitch, rot.yaw});
                }
                void* supplies = readField<void*>(lp, a.playerSuppliesOff);
                if (isSanePtr(supplies)) {
                    int32_t const slot = readField<int32_t>(supplies, a.playerInventorySelectedOff);
                    out["slot"]        = slot;
                }
            }
        },
        timeoutMs,
        err
    );
    if (!ran) return makeError("timeout", err);
    return out;
}

// =============================================================================
// Op 2: slot
// =============================================================================
nlohmann::json BeddGameOps::opSlot(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canSlot || !isReady()) {
        return makeError("unavailable", "slot op unavailable (game anchors or update hook not ready)");
    }

    bool const hasSlot = req.contains("slot") && !req["slot"].is_null();
    int        newSlot = 0;
    if (hasSlot) {
        if (!req["slot"].is_number_integer()) {
            return makeError("bad_args", "slot must be an integer in 0..8");
        }
        int64_t const raw = req["slot"].get<int64_t>();
        if (raw < 0 || raw > 8) {
            return makeError("bad_args", "slot must be in 0..8");
        }
        newSlot = static_cast<int>(raw);
    }

    int timeoutMs = 2500;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    json        out;
    std::string err;
    bool const  ran = runOnGameThread(
        [&](void* ci) {
            if (a.isValidCodePtr(a.ciIsInGameVa) && !reinterpret_cast<CiBoolFn>(a.ciIsInGameVa)(ci)) {
                out = makeError("not_in_level", "not in a world");
                return;
            }
            void* lp = reinterpret_cast<CiGetLocalPlayerFn>(a.ciGetLocalPlayerVa)(ci);
            if (!isSanePtr(lp)) {
                out = makeError("not_in_level", "no local player");
                return;
            }
            void* supplies = readField<void*>(lp, a.playerSuppliesOff);
            if (!isSanePtr(supplies)) {
                out = makeError("not_in_level", "player supplies unavailable");
                return;
            }

            int32_t const prevSlot = readField<int32_t>(supplies, a.playerInventorySelectedOff);
            if (!hasSlot) {
                out = json{
                    {"ok",   true    },
                    {"slot", prevSlot},
                };
                return;
            }

            char const* via = "direct";
            if (a.isValidCodePtr(a.playerInventorySelectSlotVa)) {
                (void)reinterpret_cast<PlayerInventorySelectSlotFn>(a.playerInventorySelectSlotVa)(
                    supplies,
                    static_cast<int32_t>(newSlot),
                    0u
                );
                via = "selectSlot";
            }
            int32_t curSlot = readField<int32_t>(supplies, a.playerInventorySelectedOff);
            if (curSlot != newSlot) {
                writeField<int32_t>(supplies, a.playerInventorySelectedOff, static_cast<int32_t>(newSlot));
                curSlot = readField<int32_t>(supplies, a.playerInventorySelectedOff);
                via     = "direct";
            }
            out = json{
                {"ok",           true    },
                {"slot",         curSlot },
                {"previousSlot", prevSlot},
                {"via",          via     },
            };
        },
        timeoutMs,
        err
    );
    if (!ran) return makeError("timeout", err);
    return out;
}

// =============================================================================
// Op 3: look
// =============================================================================
nlohmann::json BeddGameOps::opLook(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canLook || !isReady()) {
        return makeError("unavailable", "look op unavailable (game anchors or update hook not ready)");
    }

    auto parseOptFloat = [&](char const* key, bool& has, float& val, std::string& parseErr) -> bool {
        if (!req.contains(key) || req[key].is_null()) {
            has = false;
            return true;
        }
        if (!req[key].is_number()) {
            parseErr = std::string(key) + " must be a finite number";
            return false;
        }
        double const d = req[key].get<double>();
        if (!std::isfinite(d)) {
            parseErr = std::string(key) + " must be finite";
            return false;
        }
        has = true;
        val = static_cast<float>(d);
        return true;
    };

    bool        hasYaw = false, hasPitch = false, hasDyaw = false, hasDpitch = false;
    float       reqYaw = 0.0f, reqPitch = 0.0f, reqDyaw = 0.0f, reqDpitch = 0.0f;
    std::string parseErr;
    if (!parseOptFloat("yaw", hasYaw, reqYaw, parseErr) || !parseOptFloat("pitch", hasPitch, reqPitch, parseErr)
        || !parseOptFloat("dyaw", hasDyaw, reqDyaw, parseErr)
        || !parseOptFloat("dpitch", hasDpitch, reqDpitch, parseErr)) {
        return makeError("bad_args", parseErr);
    }

    int timeoutMs = 2500;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    bool const isWrite = hasYaw || hasPitch || hasDyaw || hasDpitch;

    bool        hasPlayer   = false;
    float       prevPitch   = 0.0f;
    float       prevYaw     = 0.0f;
    float       targetPitch = 0.0f;
    float       targetYaw   = 0.0f;
    float       afterPitch  = 0.0f;
    float       afterYaw    = 0.0f;
    std::string err;

    bool const ran1 = runOnGameThread(
        [&](void* ci) {
            void* lp = reinterpret_cast<CiGetLocalPlayerFn>(a.ciGetLocalPlayerVa)(ci);
            if (!isSanePtr(lp)) return;
            void* rotComp = readField<void*>(lp, a.actorRotationOff);
            if (!isSanePtr(rotComp)) return;

            hasPlayer                     = true;
            ActorRotationData const cur   = readField<ActorRotationData>(rotComp, 0);
            prevPitch                     = cur.pitch;
            prevYaw                       = cur.yaw;
            afterPitch                    = cur.pitch;
            afterYaw                      = cur.yaw;

            if (!isWrite) return;

            targetYaw = hasYaw ? wrapDegrees(reqYaw) : prevYaw;
            if (hasDyaw) targetYaw = wrapDegrees(targetYaw + reqDyaw);

            targetPitch = hasPitch ? reqPitch : prevPitch;
            if (hasDpitch) targetPitch += reqDpitch;
            targetPitch = std::clamp(targetPitch, kMinPitch, kMaxPitch);

            float const dYaw   = wrapDegrees(targetYaw - prevYaw);
            float const dPitch = targetPitch - prevPitch;

            // applyTurnDelta(lp, {-dPitch, dYaw}) applies exact 1:1 degrees without FOV scaling
            // and queues the turn into Minecraft's ECS / PlayerAuthInput pipeline.
            Vec2 const delta{-dPitch, dYaw};
            reinterpret_cast<LpTurnFn>(a.lpApplyTurnDeltaVa)(lp, &delta);

            ActorRotationData const now = readField<ActorRotationData>(rotComp, 0);
            afterPitch                  = now.pitch;
            afterYaw                    = now.yaw;
        },
        timeoutMs,
        err
    );
    if (!ran1) return makeError("timeout", err);
    if (!hasPlayer) return makeError("not_in_level", "no local player");

    if (!isWrite) {
        return json{
            {"ok",        true     },
            {"pitch",     prevPitch},
            {"yaw",       prevYaw  },
            {"prevPitch", prevPitch},
            {"prevYaw",   prevYaw  },
        };
    }

    // applyTurnDelta queues into the next sim tick; check briefly if ECS landed the rotation.
    // If the game is paused or touch input suppressed the queued turn, fall back to direct
    // ActorRotationComponent update so camera updates immediately without double-turning.
    bool const needsDelta =
        (std::fabs(wrapDegrees(targetYaw - prevYaw)) > 0.05f || std::fabs(targetPitch - prevPitch) > 0.05f);
    bool const movedImmediately =
        (std::fabs(wrapDegrees(afterYaw - prevYaw)) > 0.01f || std::fabs(afterPitch - prevPitch) > 0.01f);

    if (needsDelta && !movedImmediately && !gStopping.load(std::memory_order_acquire)) {
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        std::string err2;
        (void)runOnGameThread(
            [&](void* ci) {
                void* lp = reinterpret_cast<CiGetLocalPlayerFn>(a.ciGetLocalPlayerVa)(ci);
                if (!isSanePtr(lp)) return;
                void* rotComp = readField<void*>(lp, a.actorRotationOff);
                if (!isSanePtr(rotComp)) return;

                ActorRotationData cur = readField<ActorRotationData>(rotComp, 0);
                bool const moved =
                    (std::fabs(wrapDegrees(cur.yaw - prevYaw)) > 0.01f || std::fabs(cur.pitch - prevPitch) > 0.01f);
                if (!moved) {
                    cur.pitch     = targetPitch;
                    cur.yaw       = targetYaw;
                    cur.prevPitch = targetPitch;
                    cur.prevYaw   = targetYaw;
                    writeField<ActorRotationData>(rotComp, 0, cur);
                    cur = readField<ActorRotationData>(rotComp, 0);
                }
                afterPitch = cur.pitch;
                afterYaw   = cur.yaw;
            },
            std::min(timeoutMs, 1000),
            err2
        );
    }

    return json{
        {"ok",        true      },
        {"pitch",     afterPitch},
        {"yaw",       afterYaw  },
        {"prevPitch", prevPitch },
        {"prevYaw",   prevYaw   },
    };
}

// =============================================================================
// Op 4: timescale
// =============================================================================
nlohmann::json BeddGameOps::opTimeScale(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canTimeScale || !isReady()) {
        return makeError("unavailable", "timescale op unavailable (game anchors or update hook not ready)");
    }

    bool const hasScale  = req.contains("scale") && !req["scale"].is_null();
    bool const hasPaused = req.contains("paused") && !req["paused"].is_null();

    float reqScale  = 1.0f;
    bool  reqPaused = false;
    if (hasScale) {
        if (!req["scale"].is_number()) {
            return makeError("bad_args", "scale must be a number in 0.05..20.0");
        }
        double const s = req["scale"].get<double>();
        if (!std::isfinite(s) || s < static_cast<double>(kMinTimeScale) || s > static_cast<double>(kMaxTimeScale)) {
            return makeError("bad_args", "scale must be in 0.05..20.0");
        }
        reqScale = static_cast<float>(s);
    }
    if (hasPaused) {
        if (!req["paused"].is_boolean()) {
            return makeError("bad_args", "paused must be a boolean");
        }
        reqPaused = req["paused"].get<bool>();
    }

    int timeoutMs = 2500;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    json        out;
    std::string err;
    bool const  ran = runOnGameThread(
        [&](void* ci) {
            void* mc = readField<void*>(ci, a.ciMinecraftOff);
            if (!isSanePtr(mc)) {
                out = makeError("no_minecraft", "ClientInstance has no Minecraft instance");
                return;
            }
            void* timer = readField<void*>(mc, a.mcSimTimerOff);
            if (!isSanePtr(timer)) {
                out = makeError("no_timer", "Minecraft has no sim Timer");
                return;
            }

            if (hasScale) {
                writeField<float>(timer, a.timerTimeScaleOff, reqScale);
                float const persist = (std::fabs(reqScale - 1.0f) < 1e-4f) ? 0.0f : reqScale;
                gTargetTimeScale.store(persist, std::memory_order_release);
            }
            if (hasPaused) {
                reinterpret_cast<McSetSimTimePauseFn>(a.mcSetSimTimePauseVa)(mc, reqPaused);
            }

            float const curScale = readField<float>(timer, a.timerTimeScaleOff);
            float const tps      = readField<float>(timer, a.timerTicksPerSecondOff);
            bool const  paused   = reinterpret_cast<McGetSimPausedFn>(a.mcGetSimPausedVa)(mc);

            out = json{
                {"ok",             true    },
                {"scale",          curScale},
                {"ticksPerSecond", tps     },
                {"paused",         paused  },
            };
        },
        timeoutMs,
        err
    );
    if (!ran) return makeError("timeout", err);
    return out;
}

// =============================================================================
// Op 5: join
// =============================================================================
nlohmann::json BeddGameOps::opJoin(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canJoin || !isReady()) {
        return makeError("unavailable", "join op unavailable (game anchors or update hook not ready)");
    }

    std::string action;
    if (req.contains("action") && !req["action"].is_null()) {
        if (!req["action"].is_string()) {
            return makeError("bad_args", "action must be a string");
        }
        action = req["action"].get<std::string>();
    }

    bool const  explicitNullHost = req.contains("host") && req["host"].is_null();
    bool const  doLeave          = (action == "leave") || explicitNullHost;
    bool        doConnect        = false;
    std::string host;
    int         port = 19132;

    if (!doLeave && req.contains("host")) {
        if (!req["host"].is_string() || req["host"].get<std::string>().empty()) {
            return makeError("bad_args", "host must be a non-empty string or null");
        }
        host      = req["host"].get<std::string>();
        doConnect = true;
        if (req.contains("port") && !req["port"].is_null()) {
            if (!req["port"].is_number_integer()) {
                return makeError("bad_args", "port must be an integer in 1..65535");
            }
            int64_t const p = req["port"].get<int64_t>();
            if (p < 1 || p > 65535) {
                return makeError("bad_args", "port must be in 1..65535");
            }
            port = static_cast<int>(p);
        }
    } else if (!doLeave && !action.empty() && action != "status") {
        return makeError("bad_args", "unknown join action (expected leave, status, or host)");
    }

    int timeoutMs = 2500;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    json        out;
    std::string err;
    bool const  ran = runOnGameThread(
        [&](void* ci) {
            if (doLeave) {
                reinterpret_cast<CiRequestLeaveGameFn>(a.ciRequestLeaveGameVa)(ci, true, false);
                bool const        inGame = reinterpret_cast<CiBoolFn>(a.ciIsInGameVa)(ci);
                std::string const screen = callGetTopScreenName(ci, a.ciGetTopScreenNameVa);
                out                      = json{
                    {"ok",     true   },
                    {"action", "leave"},
                    {"inGame", inGame },
                    {"screen", screen },
                };
                return;
            }

            if (doConnect) {
                McLibcxxString mcHost;
                buildConstMcString(host, mcHost);
                reinterpret_cast<CiConnectToThirdPartyServerFn>(a.ciConnectToThirdPartyVa)(ci, &mcHost, port);
                out = json{
                    {"ok",     true     },
                    {"action", "connect"},
                    {"host",   host     },
                    {"port",   port     },
                };
                return;
            }

            bool const        inGame    = reinterpret_cast<CiBoolFn>(a.ciIsInGameVa)(ci);
            std::string const screen    = callGetTopScreenName(ci, a.ciGetTopScreenNameVa);
            bool const        leaveDone = reinterpret_cast<CiBoolFn>(a.ciIsLeaveGameDoneVa)(ci);
            out                         = json{
                {"ok",              true     },
                {"inGame",          inGame   },
                {"screen",          screen   },
                {"isLeaveGameDone", leaveDone},
            };
        },
        timeoutMs,
        err
    );
    if (!ran) return makeError("timeout", err);
    return out;
}

// =============================================================================
// Op 6: ui (Legacy JSON UI walker, read-only)
// =============================================================================
nlohmann::json BeddGameOps::opUi(nlohmann::json const& req, int clientWidth, int clientHeight) {
    GameAnchors const a = getAnchors();
    if (!a.canJsonUi || !isReady()) {
        return makeError("unavailable", "ui op unavailable (Legacy JSON UI anchors or update hook not ready)");
    }

    int timeoutMs = 2500;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    json        out;
    std::string err;
    bool const  ran = runOnGameThread(
        [&](void* ci) {
            bool        hasScreen = false;
            std::string screen;
            if (a.isValidCodePtr(a.ciGetTopScreenNameVa)) {
                hasScreen = true;
                screen    = callGetTopScreenName(ci, a.ciGetTopScreenNameVa);
                if (isLoadingScreenName(screen)) {
                    out = json{
                        {"ok",      true         },
                        {"source",  "jsonui"     },
                        {"screen",  screen       },
                        {"loading", true         },
                        {"nodes",   json::array()},
                    };
                    return;
                }
            }
            out = walkLegacyUiOnGameThread(ci, a, req, clientWidth, clientHeight);
            if (out.is_object() && hasScreen) {
                out["screen"] = std::move(screen);
            }
        },
        timeoutMs,
        err
    );
    if (!ran) return makeError("timeout", err);
    return out;
}

// =============================================================================
// Op 7: settings (renderDistance)
// =============================================================================
nlohmann::json BeddGameOps::opSettings(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canSettings || !isReady()) {
        return makeError("unavailable", "settings op unavailable (settings anchors or update hook not ready)");
    }

    bool const hasRenderDist = req.contains("renderDistance") && !req["renderDistance"].is_null();
    int32_t    wantDist      = 0;
    if (hasRenderDist) {
        if (!req["renderDistance"].is_number_integer()) {
            return makeError("bad_args", "renderDistance must be an integer");
        }
        int64_t const raw = req["renderDistance"].get<int64_t>();
        if (raw < 2 || raw > 128) {
            return makeError("bad_args", "renderDistance must be in 2..128");
        }
        wantDist = static_cast<int32_t>(raw);
    }

    int timeoutMs = 2500;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    json        out;
    std::string err;
    bool const  ran = runOnGameThread(
        [&](void* ci) {
            void* options = reinterpret_cast<CiGetOptionsFn>(a.ciGetOptionsVa)(ci);
            if (!isSanePtr(options)) {
                out = makeError("unavailable", "ClientInstance::getOptions returned null");
                return;
            }

            if (!hasRenderDist) {
                int32_t const cur = reinterpret_cast<OptionsGetViewDistanceFn>(a.optionsGetViewDistanceChunksVa)(options);
                out = json{
                    {"ok",             true},
                    {"renderDistance", cur },
                };
                return;
            }

            std::array<int32_t, 3> const optIds = {
                a.optIdViewDistance,
                a.optIdDeferredViewDistance,
                a.optIdRayTracingViewDistance,
            };

            int updated = 0;
            for (int32_t optId : optIds) {
                if (optId < 0) continue;
                void* opt = reinterpret_cast<OptionsGetFn>(a.optionsGetVa)(options, static_cast<uint32_t>(optId));
                if (!isSanePtr(opt)) continue;
                uintptr_t const optVt = readField<uintptr_t>(opt, 0);
                if (a.vtableIntOption != 0 && stripTag(optVt) != stripTag(a.vtableIntOption)) continue;

                int32_t       clamped  = wantDist;
                uint8_t const hasClamp = readField<uint8_t>(opt, a.intOptionHasClampValuesOff);
                if (hasClamp != 0u) {
                    uintptr_t const vBegin = readField<uintptr_t>(opt, a.intOptionValuesOff);
                    uintptr_t const vEnd   = readField<uintptr_t>(opt, a.intOptionValuesOff + 8);
                    if (isSaneAddr(vBegin) && vEnd > vBegin && ((vEnd - vBegin) & 3u) == 0u) {
                        size_t const   cnt   = std::min<size_t>(static_cast<size_t>((vEnd - vBegin) / 4u), 256u);
                        auto const*    elems = reinterpret_cast<int32_t const*>(vBegin);
                        int32_t        best  = elems[0];
                        int64_t        bDiff = std::llabs(static_cast<int64_t>(wantDist) - static_cast<int64_t>(best));
                        for (size_t i = 1u; i < cnt; ++i) {
                            int64_t const d = std::llabs(static_cast<int64_t>(wantDist) - static_cast<int64_t>(elems[i]));
                            if (d < bDiff) {
                                bDiff = d;
                                best  = elems[i];
                            }
                        }
                        clamped = best;
                    } else if (a.intOptionMinMaxOff >= 0) {
                        int32_t const maxV = readField<int32_t>(opt, a.intOptionMinMaxOff);
                        int32_t const minV = readField<int32_t>(opt, a.intOptionMinMaxOff + 4);
                        if (minV <= maxV) {
                            clamped = std::clamp(wantDist, minV, maxV);
                        }
                    }
                }

                writeField<int32_t>(opt, a.intOptionValueOff, clamped);
                void* observer = readField<void*>(opt, a.intOptionObserverOff);
                if (isSanePtr(observer)) {
                    reinterpret_cast<OptionNotifyFn>(a.optionNotifyValueChangedVa)(observer, opt);
                }
                ++updated;
            }

            if (updated == 0) {
                out = makeError("unavailable", "no integer renderDistance option found");
                return;
            }

            reinterpret_cast<CiVoidFn>(a.ciUpdateChunkRadiusVa)(ci);
            int32_t const actual = reinterpret_cast<OptionsGetViewDistanceFn>(a.optionsGetViewDistanceChunksVa)(options);
            out = json{
                {"ok",             true    },
                {"renderDistance", actual  },
                {"requested",      wantDist},
                {"updatedOptions", updated },
            };
        },
        timeoutMs,
        err
    );
    if (!ran) return makeError("timeout", err);
    return out;
}

// =============================================================================
// Op 8: input (continuous locomotion via RawMoveInputComponent hook)
// =============================================================================
nlohmann::json BeddGameOps::opInput(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canInput || !isReady() || !gInputHooked.load(std::memory_order_acquire)) {
        return makeError("unavailable", "input op unavailable (RawMoveInput anchors or CIUS::tick hook not ready)");
    }

    bool const hasAction = req.contains("move") || req.contains("jump") || req.contains("sneak")
                        || req.contains("sprint") || req.contains("ttlMs") || req.contains("clear");

    if (!hasAction) {
        bool active = false;
        {
            std::lock_guard lock(gInputMutex);
            if (gMoveOverride.active && Clock::now() >= gMoveOverride.deadline) {
                gMoveOverride.active = false;
            }
            active = gMoveOverride.active;
        }
        return json{
            {"ok",      true                                         },
            {"via",     "hooks"                                      },
            {"active",  active                                       },
            {"ticks",   gInputTicks.load(std::memory_order_relaxed)  },
            {"applied", gInputApplied.load(std::memory_order_relaxed)},
        };
    }

    if (req.contains("clear") && req["clear"].is_boolean() && req["clear"].get<bool>()) {
        {
            std::lock_guard lock(gInputMutex);
            gMoveOverride.active = false;
        }
        return json{
            {"ok",     true   },
            {"via",    "hooks"},
            {"active", false  },
        };
    }

    MoveOverride next{};
    if (req.contains("move") && !req["move"].is_null()) {
        auto const& m = req["move"];
        if (!m.is_object()) {
            return makeError("bad_args", "move must be an object {x, z}");
        }
        if (m.contains("x") && !m["x"].is_null()) {
            if (!m["x"].is_number() || !std::isfinite(m["x"].get<double>())) {
                return makeError("bad_args", "move.x must be a finite number");
            }
            next.x = std::clamp(static_cast<float>(m["x"].get<double>()), -1.0f, 1.0f);
        }
        if (m.contains("z") && !m["z"].is_null()) {
            if (!m["z"].is_number() || !std::isfinite(m["z"].get<double>())) {
                return makeError("bad_args", "move.z must be a finite number");
            }
            next.z = std::clamp(static_cast<float>(m["z"].get<double>()), -1.0f, 1.0f);
        }
        float const len = std::sqrt(next.x * next.x + next.z * next.z);
        if (len > 1.0f) {
            next.x /= len;
            next.z /= len;
        }
    }

    auto parseBoolField = [&](char const* key, bool& dst) -> bool {
        if (!req.contains(key) || req[key].is_null()) return true;
        if (!req[key].is_boolean()) return false;
        dst = req[key].get<bool>();
        return true;
    };
    if (!parseBoolField("jump", next.jump) || !parseBoolField("sneak", next.sneak)
        || !parseBoolField("sprint", next.sprint)) {
        return makeError("bad_args", "jump, sneak, and sprint must be booleans");
    }

    int ttlMs = kDefaultInputTtl;
    if (req.contains("ttlMs") && !req["ttlMs"].is_null()) {
        if (!req["ttlMs"].is_number_integer()) {
            return makeError("bad_args", "ttlMs must be an integer");
        }
        int64_t const rawTtl = req["ttlMs"].get<int64_t>();
        if (rawTtl < 0) {
            return makeError("bad_args", "ttlMs must be >= 0");
        }
        if (rawTtl == 0) {
            {
                std::lock_guard lock(gInputMutex);
                gMoveOverride.active = false;
            }
            return json{
                {"ok",     true   },
                {"via",    "hooks"},
                {"active", false  },
                {"ttlMs",  0      },
            };
        }
        ttlMs = static_cast<int>(std::clamp<int64_t>(rawTtl, kMinInputTtlMs, kMaxInputTtlMs));
    }

    next.active   = true;
    next.deadline = Clock::now() + std::chrono::milliseconds(ttlMs);
    {
        std::lock_guard lock(gInputMutex);
        gMoveOverride = next;
    }

    return json{
        {"ok",     true                                 },
        {"via",    "hooks"                              },
        {"active", true                                 },
        {"move",   {{"x", next.x}, {"z", next.z}}       },
        {"jump",   next.jump                            },
        {"sneak",  next.sneak                           },
        {"sprint", next.sprint                          },
        {"ttlMs",  ttlMs                                },
    };
}

// =============================================================================
// Op 9: action (swing, perspective, drop, dropAll, inventory, pause)
// =============================================================================
nlohmann::json BeddGameOps::opAction(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canAction || !isReady()) {
        return makeError("unavailable", "action op unavailable (action anchors or update hook not ready)");
    }

    if (!req.contains("name") || !req["name"].is_string()) {
        return makeError("bad_args", "name must be a string (swing, perspective, drop, dropAll, inventory, pause)");
    }
    std::string const name = req["name"].get<std::string>();

    bool const isSwing = (name == "swing");
    uintptr_t  mihFnVa = 0;
    if (!isSwing) {
        if (name == "perspective") mihFnVa = a.mihBtnTogglePerspectiveVa;
        else if (name == "drop") mihFnVa = a.mihBtnDropVa;
        else if (name == "dropAll") mihFnVa = a.mihBtnDropAllVa;
        else if (name == "inventory") mihFnVa = a.mihBtnInventoryVa;
        else if (name == "pause") mihFnVa = a.mihBtnPauseVa;
        else {
            return makeError("bad_args", "unknown action name: " + name);
        }
        if (!a.isValidCodePtr(mihFnVa)) {
            return makeError("unavailable", "MIH callback unresolved for action: " + name);
        }
    }

    std::string hand = "main";
    if (isSwing && req.contains("hand") && !req["hand"].is_null()) {
        if (!req["hand"].is_string()) {
            return makeError("bad_args", "hand must be 'main' or 'off'");
        }
        hand = req["hand"].get<std::string>();
        if (hand != "main" && hand != "off") {
            return makeError("bad_args", "hand must be 'main' or 'off'");
        }
    }

    int timeoutMs = 2500;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    json        out;
    std::string err;
    bool const  ran = runOnGameThread(
        [&](void* ci) {
            if (a.isValidCodePtr(a.ciIsInGameVa) && !reinterpret_cast<CiBoolFn>(a.ciIsInGameVa)(ci)) {
                out = makeError("not_in_level", "not in a world");
                return;
            }
            void* lp = reinterpret_cast<CiGetLocalPlayerFn>(a.ciGetLocalPlayerVa)(ci);
            if (!isSanePtr(lp)) {
                out = makeError("not_in_level", "no local player");
                return;
            }

            if (isSwing) {
                reinterpret_cast<LpSwingFn>(a.lpSwingVa)(lp, 0, hand == "off");
                out = json{
                    {"ok",   true},
                    {"name", name},
                    {"hand", hand},
                };
                return;
            }

            if (name != "pause" && a.isValidCodePtr(a.ciIsShowingMenuVa)
                && reinterpret_cast<CiBoolFn>(a.ciIsShowingMenuVa)(ci)) {
                std::string const scr = a.isValidCodePtr(a.ciGetTopScreenNameVa)
                                          ? callGetTopScreenName(ci, a.ciGetTopScreenNameVa)
                                          : std::string();
                out                   = makeError("busy", "a screen is open (" + scr + ")");
                return;
            }

            uint64_t dummyFocus = 0;
            reinterpret_cast<MihButtonOpFn>(mihFnVa)(nullptr, &dummyFocus, ci);
            out = json{
                {"ok",   true},
                {"name", name},
            };
        },
        timeoutMs,
        err
    );
    if (!ran) return makeError("timeout", err);
    return out;
}

// =============================================================================
// Op 10: button (attack, use, pick; click, down, up; holdTicks)
// =============================================================================
nlohmann::json BeddGameOps::opButton(nlohmann::json const& req) {
    GameAnchors const a = getAnchors();
    if (!a.canButton || !isReady()) {
        return makeError("unavailable", "button op unavailable (button anchors or update hook not ready)");
    }

    if (!req.contains("button") || !req["button"].is_string()) {
        return makeError("bad_args", "button must be 'attack', 'use', or 'pick'");
    }
    std::string const btnName = req["button"].get<std::string>();
    size_t            btnIdx  = kButtonNames.size();
    for (size_t i = 0; i < kButtonNames.size(); ++i) {
        if (btnName == kButtonNames[i]) {
            btnIdx = i;
            break;
        }
    }
    if (btnIdx >= kButtonNames.size()) {
        return makeError("bad_args", "unknown button: " + btnName + " (expected attack, use, or pick)");
    }

    std::string action = "click";
    if (req.contains("action") && !req["action"].is_null()) {
        if (!req["action"].is_string()) {
            return makeError("bad_args", "action must be 'click', 'down', or 'up'");
        }
        action = req["action"].get<std::string>();
        if (action != "click" && action != "down" && action != "up") {
            return makeError("bad_args", "action must be 'click', 'down', or 'up'");
        }
    }

    bool const hasHoldTicks = req.contains("holdTicks") && !req["holdTicks"].is_null();
    int        holdTicks    = (action == "click") ? 2 : 0;
    if (hasHoldTicks) {
        if (!req["holdTicks"].is_number_integer()) {
            return makeError("bad_args", "holdTicks must be an integer in 0..1200");
        }
        int64_t const raw = req["holdTicks"].get<int64_t>();
        if (raw < 0 || raw > 1200) {
            return makeError("bad_args", "holdTicks must be in 0..1200");
        }
        holdTicks = static_cast<int>(raw);
    }

    int timeoutMs = 2500;
    if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
        timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 100, 15000);
    }

    json        out;
    std::string err;
    bool const  ran = runOnGameThread(
        [&](void* ci) {
            uint64_t const curTick = gUpdateTicks.load(std::memory_order_relaxed);
            if (action == "up") {
                json held;
                {
                    std::lock_guard lock(gButtonMutex);
                    gHeldButtons[btnIdx] = {};
                    held                 = heldButtonNamesLocked();
                }
                dispatchButtonEdgeOnGameThread(ci, a, btnIdx, false);
                out = json{
                    {"ok",     true   },
                    {"button", btnName},
                    {"action", "up"   },
                    {"tick",   curTick},
                    {"held",   held   },
                };
                return;
            }

            if (a.isValidCodePtr(a.ciIsInGameVa) && !reinterpret_cast<CiBoolFn>(a.ciIsInGameVa)(ci)) {
                out = makeError("not_in_level", "not in a world");
                return;
            }
            void* lp = reinterpret_cast<CiGetLocalPlayerFn>(a.ciGetLocalPlayerVa)(ci);
            if (!isSanePtr(lp)) {
                out = makeError("not_in_level", "no local player");
                return;
            }
            if (a.isValidCodePtr(a.ciIsShowingMenuVa) && reinterpret_cast<CiBoolFn>(a.ciIsShowingMenuVa)(ci)) {
                std::string const scr = a.isValidCodePtr(a.ciGetTopScreenNameVa)
                                          ? callGetTopScreenName(ci, a.ciGetTopScreenNameVa)
                                          : std::string();
                out                   = makeError("busy", "a screen is open (" + scr + ")");
                return;
            }

            dispatchButtonEdgeOnGameThread(ci, a, btnIdx, true);
            json held;
            {
                std::lock_guard lock(gButtonMutex);
                auto& h          = gHeldButtons[btnIdx];
                h.down           = true;
                h.hasAutoRelease = (holdTicks > 0);
                h.releaseAtTick  = (holdTicks > 0) ? (curTick + static_cast<uint64_t>(holdTicks)) : 0u;
                held             = heldButtonNamesLocked();
            }

            out = json{
                {"ok",        true     },
                {"button",    btnName  },
                {"action",    action   },
                {"holdTicks", holdTicks},
                {"tick",      curTick  },
                {"held",      held     },
            };
        },
        timeoutMs,
        err
    );
    if (!ran) return makeError("timeout", err);
    return out;
}

BeddGameOps& gameOps() {
    static BeddGameOps instance;
    return instance;
}

} // namespace bedd::android
