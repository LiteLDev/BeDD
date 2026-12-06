#include "OreUiAndroid.h"

#include <dlfcn.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <cstdlib>
#include <mutex>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace bedd::android {

namespace {

using json = nlohmann::json;

// ---------------------------------------------------------------------------------------------
// V8 9.x ARM64 AAPCS64 embedder API (no hidden sret pointer on AArch64 Itanium ABI).
// Every symbol is resolved dynamically via dlsym (zero hardcoded offsets).
// ---------------------------------------------------------------------------------------------
using GetIsolateFn        = void* (*)(void* ctx);
using GetMicrotaskQueueFn = void* (*)(void* ctx);
using HandleScopeCtorFn   = void (*)(void* self, void* isolate);
using HandleScopeDtorFn   = void (*)(void* self);
using TryCatchCtorFn      = void (*)(void* self, void* isolate);
using TryCatchDtorFn      = void (*)(void* self);
using SuppressCtorFn      = void (*)(void* self, void* isolate, void* mq);
using SuppressDtorFn      = void (*)(void* self);
using HasCaughtFn         = bool (*)(void const* self);
using ExceptionFn         = void* (*)(void const* self);
using NewFromUtf8Fn       = void* (*)(void* isolate, char const* data, int type, int length);
using CompileFn           = void* (*)(void* context, void* source, void* origin);
using RunFn               = void* (*)(void* script, void* context);
using ToStringFn          = void* (*)(void const* value, void* context);
using Utf8LengthFn        = int (*)(void const* str, void* isolate);
using WriteUtf8Fn         = int (*)(void const* str, void* isolate, char* buf, int len, int* nchars, int opts);
using CallFn              = void* (*)(void* fnOrObj, void* context, void* recv, int argc, void** argv);
using VersionFn           = char const* (*)();

constexpr int    kExpectedV8Major        = 9;
constexpr int    kNewStringNormal        = 0; // v8::NewStringType::kNormal
constexpr int    kWriteNoNullTermination = 2; // v8::String::NO_NULL_TERMINATION
constexpr int    kWriteReplaceInvalid    = 8; // v8::String::REPLACE_INVALID_UTF8
constexpr size_t kHandleScopeBytes       = 64;
constexpr size_t kTryCatchBytes          = 128;
constexpr size_t kSuppressBytes          = 64;
constexpr size_t kProbeCap               = 4096;
constexpr size_t kResultCap              = 8u << 20; // 8 MiB, well under 16 MiB WS frame cap
constexpr int    kMinTimeoutMs           = 200;
constexpr int    kMaxTimeoutMs           = 15000;
constexpr int    kShutdownGraceMs        = 3000;

constexpr char kSymV8Version[]       = "_ZN2v82V810GetVersionEv";
constexpr char kSymGamefaceVersion[] = "_ZN6cohtml7Library17GetLibraryVersionEv";

struct V8Api {
    GetIsolateFn        getIsolate            = nullptr;
    GetMicrotaskQueueFn microtaskQueue        = nullptr;
    HandleScopeCtorFn   handleScope           = nullptr;
    HandleScopeDtorFn   handleScopeEnd        = nullptr;
    TryCatchCtorFn      tryCatch              = nullptr;
    TryCatchDtorFn      tryCatchEnd           = nullptr;
    SuppressCtorFn      suppressMicrotasks    = nullptr;
    SuppressDtorFn      suppressMicrotasksEnd = nullptr;
    HasCaughtFn         hasCaught             = nullptr;
    ExceptionFn         exception             = nullptr;
    NewFromUtf8Fn       newFromUtf8           = nullptr;
    CompileFn           compile               = nullptr;
    RunFn               run                   = nullptr;
    ToStringFn          toString              = nullptr;
    Utf8LengthFn        utf8Length            = nullptr;
    WriteUtf8Fn         writeUtf8             = nullptr;
    void*               callTarget            = nullptr;
    void*               callAsFunctionTarget  = nullptr;
    VersionFn           getV8Version          = nullptr;
    VersionFn           getGamefaceVersion    = nullptr;
};

// Exact PC-compatible read-only DOM walker (from BeDD v2 UiOre.cpp).
constexpr char kWalker[] = R"JS((function () {
  var MAX = %MAX%, MAXT = %MAXT%;
  var nodes = [], truncated = false, active = null;
  try { active = document.activeElement; } catch (x) {}
  function clip(s) { s = String(s).replace(/\s+/g, ' ').trim(); return s.length > MAXT ? s.slice(0, MAXT) : s; }
  function attr(e, n) { try { var v = e.getAttribute(n); return v == null ? null : String(v); } catch (x) { return null; } }
  function ownText(e) {
    var s = '';
    try { var c = e.childNodes; for (var i = 0; c && i < c.length; i++) if (c[i].nodeType === 3) s += c[i].nodeValue; } catch (x) {}
    return clip(s);
  }
  var HANDLERS = ['onClick', 'onPointerDown', 'onPointerUp', 'onMouseDown', 'onMouseUp', 'onTouchStart'];
  var ROLES = /^(button|link|tab|menuitem|menuitemcheckbox|menuitemradio|option|checkbox|switch|radio|slider|textbox|searchbox|combobox)$/;
  var TESTIDS = /(button|action|tab|toggle|checkbox|switch|dropdown|slider|link)(-\d+)?$/i;
  function clickable(e, n, inAct) {
    if (/^(button|a|input|select|textarea)$/.test(n.tag)) return true;
    if (n.role && ROLES.test(n.role)) return true;
    var t = attr(e, 'tabindex'); if (t != null && +t >= 0) return true;
    if (n.testId && TESTIDS.test(n.testId)) return true;
    if (!inAct && n['class'] && /-interactive\b/.test(n['class'])) return 2;
    try {
      var keys = Object.keys(e);
      for (var i = 0; i < keys.length; i++) {
        var k = keys[i], o = e[k];
        if (!o || typeof o !== 'object') continue;
        if (k.indexOf('__reactProps') === 0 || k.indexOf('__reactEventHandlers') === 0) {
          for (var h = 0; h < HANDLERS.length; h++) if (typeof o[HANDLERS[h]] === 'function') return true;
        } else if (k === 'l' || k === '__l') {
          for (var m in o) if (/^(click|pointerdown|pointerup|mousedown|mouseup|touchstart)/i.test(m)) return true;
        }
      }
    } catch (x) {}
    return false;
  }
  function walk(e, depth, inAct) {
    if (nodes.length >= MAX || depth > 256) { truncated = true; return -1; }
    var n = { tag: String(e.tagName || e.nodeName || '').toLowerCase() }, i = nodes.length, v;
    nodes.push(n);
    try { if ((v = e.id)) n.id = String(v); } catch (x) {}
    if ((v = attr(e, 'class'))) n['class'] = clip(v);
    if ((v = attr(e, 'data-testid'))) n.testId = v;
    if ((v = attr(e, 'role'))) n.role = v;
    v = attr(e, 'aria-label') || attr(e, 'title') || attr(e, 'alt') || attr(e, 'placeholder') || attr(e, 'name');
    if (v) n.name = clip(v);
    if ((v = ownText(e))) n.text = v;
    try { if ('value' in e && e.value != null && e.value !== '') n.value = clip(e.value); } catch (x) {}
    if ((v = attr(e, 'type'))) n.type = v;
    if ((v = clickable(e, n, inAct))) n.act = v === 2 ? 2 : 1;
    var st = {};
    try { if (e.disabled || attr(e, 'aria-disabled') === 'true') st.disabled = true; } catch (x) {}
    try { if (e.checked || attr(e, 'aria-checked') === 'true') st.checked = true; } catch (x) {}
    if (attr(e, 'aria-selected') === 'true') st.selected = true;
    if ((v = attr(e, 'aria-expanded'))) st.expanded = v === 'true';
    if (attr(e, 'aria-hidden') === 'true') st.hidden = true;
    if (e === active) st.focused = true;
    try { var cs = getComputedStyle(e); if (cs && (cs.display === 'none' || cs.visibility === 'hidden')) st.invisible = true; } catch (x) {}
    n.state = st;
    try {
      var r = e.getBoundingClientRect();
      n.bounds = { x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height) };
    } catch (x) {}
    var kids = [], ch = e.children;
    for (var j = 0; ch && j < ch.length; j++) {
      var k = walk(ch[j], depth + 1, inAct || !!n.act);
      if (k >= 0) kids.push(k); else if (nodes.length >= MAX) break;
    }
    n.children = kids;
    return i;
  }
  var root = document.documentElement || document.body;
  if (root) walk(root, 0, false);
  return JSON.stringify({ href: String(location.href), width: innerWidth, height: innerHeight,
    title: String(document.title || ''), nodes: nodes, truncated: truncated });
})())JS";

constexpr char kProbe[] = "String(location.href).slice(0, 1024)";

enum ScriptRc : int {
    kOk       = 0,
    kThrew    = 1,
    kTooLarge = 2,
    kFailed   = 3,
};

enum RequestState : int {
    kIdle    = 0,
    kPending = 1,
    kRunning = 2,
    kDone    = 3,
};

// Lifecycle & metadata (guarded by gInitMutex)
std::mutex       gInitMutex;
V8Api            gApi;
OreUiHookBackend gBackend;
bool             gLibNotLoadedYet    = false;
bool             gHookedFunctionCall = false;
bool             gHookedObjectCall   = false;
std::string      gV8Version;
std::string      gGamefaceVersion;
std::string      gReason = "oreui not initialized";

// Raw trampoline slots written directly by GlossHook before patching the prologue.
void* gOrigCallSlot           = nullptr;
void* gOrigCallAsFunctionSlot = nullptr;

// Hot-path atomics & request synchronization
std::atomic<int>      gState{kIdle};
std::atomic<bool>     gAvailable{false};
std::atomic<bool>     gCancel{false};
std::atomic<bool>     gShutdown{false};
std::atomic<bool>     gBroken{false};
std::atomic<uint64_t> gTotalV8Calls{0};
std::atomic<uint64_t> gReqCalls{0};

std::mutex               gOpMutex;   // Serializes oreui RPC requests
std::mutex               gWaitMutex; // Guards kDone / kPending transitions with gCv
std::condition_variable  gCv;
std::mutex               gSeenMutex; // Guards gSeen and gLastUrl
std::vector<std::string> gSeen;
std::string              gLastUrl;

// Request/response buffers (written by RPC thread before kPending, read/written by script thread during kRunning)
std::string       gScript;
std::string       gUrlFilter;
std::vector<char> gBuf;
int               gLen = 0;
int               gRc  = kFailed;

// Empty-node context skipping & timeout fallback (serialized by kPending -> kRunning CAS + gSeenMutex)
std::chrono::steady_clock::time_point                                     gReqDeadline{};
bool                                                                      gHasEmptyFallback = false;
std::string                                                               gEmptyFallbackText;
std::vector<std::pair<void*, std::chrono::steady_clock::time_point>>      gEmptyContextSkipUntil;

thread_local bool tInOreUi = false;

struct ReentrancyGuard {
    ReentrancyGuard() noexcept { tInOreUi = true; }
    ~ReentrancyGuard() noexcept { tInOreUi = false; }
    ReentrancyGuard(ReentrancyGuard const&)            = delete;
    ReentrancyGuard& operator=(ReentrancyGuard const&) = delete;
};

std::string replaceAll(std::string s, std::string const& from, std::string const& to) {
    for (size_t at = s.find(from); at != std::string::npos; at = s.find(from, at + to.size())) {
        s.replace(at, from.size(), to);
    }
    return s;
}

bool parseLeadingMajor(char const* versionStr, int& majorOut) {
    if (!versionStr || versionStr[0] < '0' || versionStr[0] > '9') {
        return false;
    }
    char*      end = nullptr;
    long const val = std::strtol(versionStr, &end, 10);
    if (end == versionStr || val <= 0 || val > 1000) {
        return false;
    }
    majorOut = static_cast<int>(val);
    return true;
}

int toUtf8(void const* value, void* context, void* isolate, char* buf, int cap, int* len) {
    void* str = gApi.toString(value, context);
    if (!str) return kFailed;
    int const n = gApi.utf8Length(str, isolate);
    *len        = n;
    if (n < 0) return kFailed;
    if (n > cap) return kTooLarge;
    if (n > 0) {
        gApi.writeUtf8(str, isolate, buf, cap, nullptr, kWriteNoNullTermination | kWriteReplaceInvalid);
    }
    return kOk;
}

int runScript(void* context, char const* src, int srcLen, char* buf, int cap, int* len) {
    void* isolate = gApi.getIsolate(context);
    if (!isolate) return kFailed;

    alignas(16) uint8_t scope[kHandleScopeBytes]{};
    alignas(16) uint8_t trycatch[kTryCatchBytes]{};
    alignas(16) uint8_t noMicrotasks[kSuppressBytes]{};

    gApi.handleScope(scope, isolate);
    void* mq = gApi.microtaskQueue(context);
    gApi.suppressMicrotasks(noMicrotasks, isolate, mq);
    gApi.tryCatch(trycatch, isolate);

    int   rc     = kFailed;
    void* source = gApi.newFromUtf8(isolate, src, kNewStringNormal, srcLen);
    if (source) {
        void* script = gApi.compile(context, source, nullptr);
        if (script) {
            void* value = gApi.run(script, context);
            if (value) {
                rc = toUtf8(value, context, isolate, buf, cap, len);
            }
        }
    }
    if (rc == kFailed && gApi.hasCaught(trycatch)) {
        void* ex = gApi.exception(trycatch);
        rc       = (ex && toUtf8(ex, context, isolate, buf, cap, len) == kOk) ? kThrew : kFailed;
    }

    gApi.tryCatchEnd(trycatch);
    gApi.suppressMicrotasksEnd(noMicrotasks);
    gApi.handleScopeEnd(scope);
    return rc;
}

bool serveOnScriptThread(void* context) {
    auto const now = std::chrono::steady_clock::now();
    for (auto const& [ctx, skipUntil] : gEmptyContextSkipUntil) {
        if (ctx == context && now < skipUntil && now < gReqDeadline) {
            return false;
        }
    }

    char probe[kProbeCap];
    int  len = 0;
    int  rc  = runScript(context, kProbe, static_cast<int>(sizeof(kProbe) - 1), probe, static_cast<int>(sizeof(probe)), &len);

    std::string href = (rc == kOk) ? std::string(probe, static_cast<size_t>(std::clamp(len, 0, static_cast<int>(sizeof(probe)))))
                                   : std::string("<probe failed>");
    {
        std::lock_guard lock(gSeenMutex);
        if (rc == kOk && !href.empty()) {
            gLastUrl = href;
        }
        if (gSeen.size() < 16 && std::find(gSeen.begin(), gSeen.end(), href) == gSeen.end()) {
            gSeen.push_back(href);
        }
    }

    if (rc != kOk) {
        return false;
    }
    if (!gUrlFilter.empty() && href.find(gUrlFilter) == std::string::npos) {
        return false;
    }

    int       walkLen = 0;
    int const walkRc  = runScript(
        context,
        gScript.data(),
        static_cast<int>(gScript.size()),
        gBuf.data(),
        static_cast<int>(gBuf.size()),
        &walkLen
    );

    // If this V8 context produced an empty DOM ("nodes":[]), cache it as lastEmptyResult and keep waiting
    // for another V8 context with actual nodes while time remains before the deadline.
    if (walkRc == kOk && walkLen > 0 && walkLen <= static_cast<int>(gBuf.size())
        && !gCancel.load(std::memory_order_acquire) && std::chrono::steady_clock::now() < gReqDeadline) {
        std::string_view const sv(gBuf.data(), static_cast<size_t>(walkLen));
        if (sv.find("\"nodes\":[]") != std::string_view::npos) {
            json parsed = json::parse(sv, nullptr, false);
            if (!parsed.is_discarded() && parsed.is_object() && parsed.contains("nodes") && parsed["nodes"].is_array()
                && parsed["nodes"].empty()) {
                {
                    std::lock_guard lock(gSeenMutex);
                    gEmptyFallbackText.assign(sv.data(), sv.size());
                    gHasEmptyFallback = true;
                }
                auto const skipUntil = std::chrono::steady_clock::now() + std::chrono::milliseconds(100);
                bool       updated   = false;
                for (auto& [ctx, until] : gEmptyContextSkipUntil) {
                    if (ctx == context) {
                        until   = skipUntil;
                        updated = true;
                        break;
                    }
                }
                if (!updated && gEmptyContextSkipUntil.size() < 32u) {
                    gEmptyContextSkipUntil.emplace_back(context, skipUntil);
                }
                return false;
            }
        }
    }

    gLen = walkLen;
    gRc  = walkRc;
    return true;
}

void onScriptCall(void* context) {
    if (tInOreUi) {
        return;
    }
    gTotalV8Calls.fetch_add(1, std::memory_order_relaxed);

    if (gState.load(std::memory_order_acquire) != kPending) {
        return;
    }
    if (!context || gBroken.load(std::memory_order_acquire) || gCancel.load(std::memory_order_acquire)
        || gShutdown.load(std::memory_order_acquire)) {
        return;
    }

    gReqCalls.fetch_add(1, std::memory_order_relaxed);

    int expected = kPending;
    if (!gState.compare_exchange_strong(expected, kRunning, std::memory_order_acq_rel)) {
        return;
    }

    bool done = false;
    {
        ReentrancyGuard guard;
        done = serveOnScriptThread(context);
    }

    {
        std::lock_guard lock(gWaitMutex);
        gState.store(done ? kDone : kPending, std::memory_order_release);
    }
    gCv.notify_all();
}

void* detourFunctionCall(void* fn, void* context, void* recv, int argc, void** argv) {
    onScriptCall(context);
    auto orig = reinterpret_cast<CallFn>(__atomic_load_n(&gOrigCallSlot, __ATOMIC_ACQUIRE));
    return orig ? orig(fn, context, recv, argc, argv) : nullptr;
}

void* detourObjectCallAsFunction(void* obj, void* context, void* recv, int argc, void** argv) {
    onScriptCall(context);
    auto orig = reinterpret_cast<CallFn>(__atomic_load_n(&gOrigCallAsFunctionSlot, __ATOMIC_ACQUIRE));
    return orig ? orig(obj, context, recv, argc, argv) : nullptr;
}

bool tryInitLocked() {
    if (gHookedFunctionCall && gHookedObjectCall) {
        gAvailable.store(true, std::memory_order_release);
        return true;
    }
    if (gBroken.load(std::memory_order_acquire)) {
        gAvailable.store(false, std::memory_order_release);
        gReason = "oreui disabled after an unrecoverable script hang in this session";
        return false;
    }

    void* libHandle = ::dlopen("libminecraftpe.so", RTLD_NOLOAD | RTLD_LAZY);
    auto  lookup    = [&](char const* sym) -> void* {
        if (libHandle) {
            if (void* p = ::dlsym(libHandle, sym)) {
                return p;
            }
        }
        return ::dlsym(RTLD_DEFAULT, sym);
    };

    V8Api resolved;
    struct RequiredEntry {
        char const* name;
        void*       addr;
    };
    std::array<RequiredEntry, 18> req = {{
        {"_ZN2v87Context10GetIsolateEv", nullptr},
        {"_ZN2v87Context17GetMicrotaskQueueEv", nullptr},
        {"_ZN2v811HandleScopeC1EPNS_7IsolateE", nullptr},
        {"_ZN2v811HandleScopeD1Ev", nullptr},
        {"_ZN2v88TryCatchC1EPNS_7IsolateE", nullptr},
        {"_ZN2v88TryCatchD1Ev", nullptr},
        {"_ZN2v87Isolate31SuppressMicrotaskExecutionScopeC1EPS0_PNS_14MicrotaskQueueE", nullptr},
        {"_ZN2v87Isolate31SuppressMicrotaskExecutionScopeD1Ev", nullptr},
        {"_ZNK2v88TryCatch9HasCaughtEv", nullptr},
        {"_ZNK2v88TryCatch9ExceptionEv", nullptr},
        {"_ZN2v86String11NewFromUtf8EPNS_7IsolateEPKcNS_13NewStringTypeEi", nullptr},
        {"_ZN2v86Script7CompileENS_5LocalINS_7ContextEEENS1_INS_6StringEEEPNS_12ScriptOriginE", nullptr},
        {"_ZN2v86Script3RunENS_5LocalINS_7ContextEEE", nullptr},
        {"_ZNK2v85Value8ToStringENS_5LocalINS_7ContextEEE", nullptr},
        {"_ZNK2v86String10Utf8LengthEPNS_7IsolateE", nullptr},
        {"_ZNK2v86String9WriteUtf8EPNS_7IsolateEPciPii", nullptr},
        {"_ZN2v88Function4CallENS_5LocalINS_7ContextEEENS1_INS_5ValueEEEiPS5_", nullptr},
        {"_ZN2v86Object14CallAsFunctionENS_5LocalINS_7ContextEEENS1_INS_5ValueEEEiPS5_", nullptr},
    }};

    std::vector<std::string> missing;
    for (auto& entry : req) {
        entry.addr = lookup(entry.name);
        if (!entry.addr) {
            missing.emplace_back(entry.name);
        }
    }

    resolved.getV8Version       = reinterpret_cast<VersionFn>(lookup(kSymV8Version));
    resolved.getGamefaceVersion = reinterpret_cast<VersionFn>(lookup(kSymGamefaceVersion));

    if (libHandle) {
        ::dlclose(libHandle);
        libHandle = nullptr;
        gLibNotLoadedYet = false;
    } else if (missing.size() == req.size()) {
        gLibNotLoadedYet = true;
        gAvailable.store(false, std::memory_order_release);
        gReason = "libminecraftpe.so is not loaded (V8 symbols unavailable)";
        return false;
    } else {
        gLibNotLoadedYet = false;
    }

    if (resolved.getGamefaceVersion) {
        char const* gf = resolved.getGamefaceVersion();
        gGamefaceVersion = (gf && gf[0] != '\0') ? std::string(gf) : std::string();
    } else {
        gGamefaceVersion.clear();
    }

    if (resolved.getV8Version) {
        char const* v8 = resolved.getV8Version();
        gV8Version = (v8 && v8[0] != '\0') ? std::string(v8) : std::string();
    } else {
        gV8Version.clear();
    }

    if (!missing.empty()) {
        gAvailable.store(false, std::memory_order_release);
        gReason = "missing " + std::to_string(missing.size()) + " required V8 symbol(s), first: " + missing.front();
        return false;
    }

    int v8Major = 0;
    if (!parseLeadingMajor(gV8Version.c_str(), v8Major)) {
        gAvailable.store(false, std::memory_order_release);
        gReason = gV8Version.empty() ? "cannot verify V8 version (_ZN2v82V810GetVersionEv unavailable or empty)"
                                     : ("cannot parse V8 major version from '" + gV8Version + "'");
        return false;
    }
    if (v8Major != kExpectedV8Major) {
        gAvailable.store(false, std::memory_order_release);
        gReason = "unsupported V8 major version " + gV8Version + " (expected V8 " + std::to_string(kExpectedV8Major)
                + ".x)";
        return false;
    }

    resolved.getIsolate            = reinterpret_cast<GetIsolateFn>(req[0].addr);
    resolved.microtaskQueue        = reinterpret_cast<GetMicrotaskQueueFn>(req[1].addr);
    resolved.handleScope           = reinterpret_cast<HandleScopeCtorFn>(req[2].addr);
    resolved.handleScopeEnd        = reinterpret_cast<HandleScopeDtorFn>(req[3].addr);
    resolved.tryCatch              = reinterpret_cast<TryCatchCtorFn>(req[4].addr);
    resolved.tryCatchEnd           = reinterpret_cast<TryCatchDtorFn>(req[5].addr);
    resolved.suppressMicrotasks    = reinterpret_cast<SuppressCtorFn>(req[6].addr);
    resolved.suppressMicrotasksEnd = reinterpret_cast<SuppressDtorFn>(req[7].addr);
    resolved.hasCaught             = reinterpret_cast<HasCaughtFn>(req[8].addr);
    resolved.exception             = reinterpret_cast<ExceptionFn>(req[9].addr);
    resolved.newFromUtf8           = reinterpret_cast<NewFromUtf8Fn>(req[10].addr);
    resolved.compile               = reinterpret_cast<CompileFn>(req[11].addr);
    resolved.run                   = reinterpret_cast<RunFn>(req[12].addr);
    resolved.toString              = reinterpret_cast<ToStringFn>(req[13].addr);
    resolved.utf8Length            = reinterpret_cast<Utf8LengthFn>(req[14].addr);
    resolved.writeUtf8             = reinterpret_cast<WriteUtf8Fn>(req[15].addr);
    resolved.callTarget            = req[16].addr;
    resolved.callAsFunctionTarget  = req[17].addr;

    if (!gBackend.install) {
        gAvailable.store(false, std::memory_order_release);
        gReason = "hook backend is not available in this runtime";
        return false;
    }

    gApi = resolved;

    __atomic_store_n(&gOrigCallSlot, nullptr, __ATOMIC_RELEASE);
    __atomic_store_n(&gOrigCallAsFunctionSlot, nullptr, __ATOMIC_RELEASE);

    bool const okCall = gBackend.install(
        gApi.callTarget,
        reinterpret_cast<void*>(&detourFunctionCall),
        &gOrigCallSlot
    );
    bool const okObj = okCall && gBackend.install(
        gApi.callAsFunctionTarget,
        reinterpret_cast<void*>(&detourObjectCallAsFunction),
        &gOrigCallAsFunctionSlot
    );

    if (!okCall || !okObj || __atomic_load_n(&gOrigCallSlot, __ATOMIC_ACQUIRE) == nullptr
        || __atomic_load_n(&gOrigCallAsFunctionSlot, __ATOMIC_ACQUIRE) == nullptr) {
        if (okObj && gBackend.remove) {
            gBackend.remove(gApi.callAsFunctionTarget, reinterpret_cast<void*>(&detourObjectCallAsFunction));
        }
        if (okCall && gBackend.remove) {
            gBackend.remove(gApi.callTarget, reinterpret_cast<void*>(&detourFunctionCall));
        }
        __atomic_store_n(&gOrigCallAsFunctionSlot, nullptr, __ATOMIC_RELEASE);
        __atomic_store_n(&gOrigCallSlot, nullptr, __ATOMIC_RELEASE);
        gHookedFunctionCall = false;
        gHookedObjectCall   = false;
        gAvailable.store(false, std::memory_order_release);
        gReason = "failed to install V8 call hooks";
        return false;
    }

    gHookedFunctionCall = true;
    gHookedObjectCall   = true;
    gReason.clear();
    gAvailable.store(true, std::memory_order_release);
    return true;
}

json makeError(std::string errorCode, std::string pcCode, std::string message, json findings) {
    return {
        {"ok",       false              },
        {"error",    std::move(errorCode)},
        {"code",     std::move(pcCode)  },
        {"message",  std::move(message) },
        {"findings", std::move(findings)},
    };
}

} // namespace

bool OreUiManager::init(OreUiHookBackend backend) {
    std::lock_guard lock(gInitMutex);
    gShutdown.store(false, std::memory_order_release);
    gCancel.store(false, std::memory_order_release);
    gBackend = backend;
    return tryInitLocked();
}

void OreUiManager::shutdown() {
    gShutdown.store(true, std::memory_order_release);
    gCancel.store(true, std::memory_order_release);
    gAvailable.store(false, std::memory_order_release);
    gCv.notify_all();

    // Wait briefly if a script thread is currently inside serveOnScriptThread.
    {
        std::unique_lock lock(gWaitMutex);
        auto const       deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(kShutdownGraceMs);
        (void)gCv.wait_until(lock, deadline, [] { return gState.load(std::memory_order_acquire) != kRunning; });
    }

    std::lock_guard lock(gInitMutex);
    if (gHookedObjectCall && gBackend.remove && gApi.callAsFunctionTarget) {
        gBackend.remove(gApi.callAsFunctionTarget, reinterpret_cast<void*>(&detourObjectCallAsFunction));
    }
    if (gHookedFunctionCall && gBackend.remove && gApi.callTarget) {
        gBackend.remove(gApi.callTarget, reinterpret_cast<void*>(&detourFunctionCall));
    }
    __atomic_store_n(&gOrigCallAsFunctionSlot, nullptr, __ATOMIC_RELEASE);
    __atomic_store_n(&gOrigCallSlot, nullptr, __ATOMIC_RELEASE);
    gHookedFunctionCall = false;
    gHookedObjectCall   = false;
    gReason             = "oreui shut down";
}

OreUiStatus OreUiManager::getStatus() {
    OreUiStatus st;
    {
        std::lock_guard lock(gInitMutex);
        if (gLibNotLoadedYet && !gHookedFunctionCall && !gShutdown.load(std::memory_order_acquire)
            && !gBroken.load(std::memory_order_acquire) && gBackend.install != nullptr) {
            (void)tryInitLocked();
        }
        st.available          = gAvailable.load(std::memory_order_acquire) && !gBroken.load(std::memory_order_acquire);
        st.hookedFunctionCall = gHookedFunctionCall;
        st.hookedObjectCall   = gHookedObjectCall;
        st.v8Version          = gV8Version;
        st.gamefaceVersion    = gGamefaceVersion;
        st.reason             = gReason;
    }
    st.v8Calls = gTotalV8Calls.load(std::memory_order_relaxed);
    {
        std::lock_guard lock(gSeenMutex);
        st.lastUrl = gLastUrl;
    }
    return st;
}

json OreUiManager::run(std::string const& urlFilter, int timeoutMs, int maxNodes, int maxText) {
    auto const      startTime = std::chrono::steady_clock::now();
    std::lock_guard serial(gOpMutex);

    OreUiStatus const status = getStatus();
    json              findings{
        {"method",
         "a read-only script run in the Ore UI view's V8 context from hooks on v8::Function::Call and "
         "v8::Object::CallAsFunction"},
        {"v8",       status.v8Version      },
        {"gameface", status.gamefaceVersion},
    };

    if (gBroken.load(std::memory_order_acquire)) {
        return makeError(
            "ERR_OREUI_UNAVAILABLE",
            "unsupported",
            "oreui is disabled for this session because an earlier DOM script did not finish",
            std::move(findings)
        );
    }

    if (!status.available) {
        return makeError(
            "ERR_OREUI_UNAVAILABLE",
            "unsupported",
            status.reason.empty() ? "Ore UI V8 hooks are not available" : status.reason,
            std::move(findings)
        );
    }

    int const clampedTimeout  = std::clamp(timeoutMs, kMinTimeoutMs, kMaxTimeoutMs);
    int const clampedMaxNodes = std::clamp(maxNodes, 1, 50000);
    int const clampedMaxText  = std::clamp(maxText, 8, 4096);

    if (gBuf.size() != kResultCap) {
        gBuf.resize(kResultCap);
    }

    gScript = replaceAll(
        replaceAll(std::string(kWalker), "%MAX%", std::to_string(clampedMaxNodes)),
        "%MAXT%",
        std::to_string(clampedMaxText)
    );
    gUrlFilter   = urlFilter;
    gReqDeadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(clampedTimeout);
    gReqCalls.store(0, std::memory_order_relaxed);
    gCancel.store(false, std::memory_order_release);
    gRc  = kFailed;
    gLen = 0;
    gEmptyContextSkipUntil.clear();
    {
        std::lock_guard lock(gSeenMutex);
        gSeen.clear();
        gHasEmptyFallback = false;
        gEmptyFallbackText.clear();
    }

    gState.store(kPending, std::memory_order_release);

    std::unique_lock lock(gWaitMutex);
    bool             done = gCv.wait_until(lock, gReqDeadline, [] {
        return gState.load(std::memory_order_acquire) == kDone || gShutdown.load(std::memory_order_acquire);
    });
    if (gState.load(std::memory_order_acquire) != kDone) {
        done = false;
    }

    if (!done) {
        gCancel.store(true, std::memory_order_release);
        auto const deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(kMaxTimeoutMs);
        for (;;) {
            int s = gState.load(std::memory_order_acquire);
            if (s == kDone) {
                done = !gShutdown.load(std::memory_order_acquire);
                break;
            }
            if (s == kIdle) {
                break;
            }
            if (s == kPending && gState.compare_exchange_strong(s, kIdle, std::memory_order_acq_rel)) {
                break;
            }
            if (s == kRunning
                && !gCv.wait_until(lock, deadline, [] { return gState.load(std::memory_order_acquire) != kRunning; })) {
                gBroken.store(true, std::memory_order_release);
                gAvailable.store(false, std::memory_order_release);
                return makeError(
                    "ERR_OREUI_UNAVAILABLE",
                    "unsupported",
                    "the DOM script did not finish; oreui is disabled until the game restarts",
                    std::move(findings)
                );
            }
        }
    }
    lock.unlock();

    findings["jsCalls"] = gReqCalls.load(std::memory_order_relaxed);
    bool        usedEmptyFallback = false;
    std::string emptyFallbackCopy;
    {
        std::lock_guard seenLock(gSeenMutex);
        findings["contextsSeen"] = gSeen;
        if (!done && gHasEmptyFallback) {
            emptyFallbackCopy = gEmptyFallbackText;
            usedEmptyFallback = true;
        }
    }

    if (!done) {
        if (gShutdown.load(std::memory_order_acquire)) {
            gState.store(kIdle, std::memory_order_release);
            return makeError("ERR_OREUI_UNAVAILABLE", "unsupported", "oreui interrupted by mod shutdown", std::move(findings));
        }
        if (!usedEmptyFallback) {
            return makeError(
                "ERR_OREUI_TIMEOUT",
                "not_ready",
                urlFilter.empty()
                    ? "no Ore UI view ran JavaScript within the timeout (is the top screen a JSON UI one?)"
                    : ("no Ore UI view whose URL contains '" + urlFilter + "' ran JavaScript within the timeout"),
                std::move(findings)
            );
        }
        findings["fallbackEmptyContext"] = true;
    }

    int const         rc   = usedEmptyFallback ? kOk : gRc;
    int const         len  = usedEmptyFallback ? static_cast<int>(emptyFallbackCopy.size()) : gLen;
    std::string const text = usedEmptyFallback
                               ? std::move(emptyFallbackCopy)
                               : ((rc == kTooLarge)
                                      ? std::string()
                                      : std::string(
                                            gBuf.data(),
                                            static_cast<size_t>(std::clamp(len, 0, static_cast<int>(gBuf.size())))
                                        ));
    gState.store(kIdle, std::memory_order_release);

    switch (rc) {
    case kOk:
        break;
    case kThrew:
        return makeError("ERR_OREUI_SCRIPT_ERROR", "unsupported", "the DOM script threw: " + text, std::move(findings));
    case kTooLarge:
        return makeError(
            "ERR_OREUI_SCRIPT_ERROR",
            "unsupported",
            "the DOM snapshot is " + std::to_string(len) + " bytes; lower maxNodes",
            std::move(findings)
        );
    default:
        return makeError("ERR_OREUI_SCRIPT_ERROR", "unsupported", "the DOM script returned nothing", std::move(findings));
    }

    json snap = json::parse(text, nullptr, false);
    if (snap.is_discarded() || !snap.is_object()) {
        return makeError(
            "ERR_OREUI_SCRIPT_ERROR",
            "unsupported",
            "the DOM script returned no valid JSON object",
            std::move(findings)
        );
    }

    int const     width     = snap.value("width", 0);
    int const     height    = snap.value("height", 0);
    int64_t const elapsedMs = std::chrono::duration_cast<std::chrono::milliseconds>(
                                  std::chrono::steady_clock::now() - startTime
                              )
                                  .count();

    json nodes = snap.contains("nodes") && snap["nodes"].is_array() ? std::move(snap["nodes"]) : json::array();

    return {
        {"ok",              true                    },
        {"url",             snap.value("href", "")  },
        {"title",           snap.value("title", "") },
        {"width",           width                   },
        {"height",          height                  },
        {"viewport",        {{"width", width}, {"height", height}}},
        {"nodes",           std::move(nodes)        },
        {"truncated",       snap.value("truncated", false)},
        {"v8Version",       status.v8Version        },
        {"gamefaceVersion", status.gamefaceVersion  },
        {"elapsedMs",       elapsedMs               },
        {"findings",        std::move(findings)     },
    };
}

OreUiManager& oreUi() {
    static OreUiManager instance;
    return instance;
}

} // namespace bedd::android
