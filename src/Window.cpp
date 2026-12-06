// The game window: subclassing, synthetic input dispatch, focus shield, and keeping it hidden.
#include "BeDD.h"

#include <shobjidl.h>

#include <algorithm>
#include <array>
#include <condition_variable>
#include <deque>
#include <format>
#include <mutex>
#include <thread>
#include <unordered_map>

namespace bedd {

namespace {

std::atomic<HWND>    gWindow{nullptr};
std::atomic<HWND>    gSubclassedWindow{nullptr};
std::atomic<DWORD>   gGameThread{0};
std::atomic<WNDPROC> gOrigProc{nullptr};
std::atomic<bool>    gSubclassActive{false};
UINT                 gInputMsg = 0;
// Hiding the window again runs on the game thread: from another thread the style change would
// wait for the game thread, which may be waiting for that thread.
UINT gSyncMsg = 0;

std::mutex              gQueueMutex;
std::deque<Event>       gQueue;
uint64_t                gPosted = 0; // guarded by gQueueMutex
uint64_t                gDispatched = 0;
std::condition_variable gDispatchedCv;

std::mutex                              gRawMutex;
std::unordered_map<uintptr_t, RAWMOUSE> gRaw;
uintptr_t                               gNextRaw = 0x7E5D'0000'0000ull;

thread_local int tSyntheticDepth = 0;

Stats gStats;
// Per-message counters for trace mode (index = message id, 0x400 = anything at or above WM_USER).
std::array<std::atomic<uint32_t>, 0x401> gMsgCounts{};

std::jthread      gWatcher;
HWND              gReturnFocus = nullptr;

// The game window is always a tool window (no taskbar button, not in Alt+Tab) kept off screen; the
// manager window (Manager.cpp) shows it through a DWM thumbnail.
std::atomic<bool> gManaged{false};
std::atomic<bool> gCreatedHidden{false}; // the game window was created hidden (CreateWindowExW)
// Set on a window this mod made a tool window (findGameWindow skips other tool windows).
wchar_t const* const kHiddenProp = L"BeDD.Hidden";

bool isClientInput(UINT m) {
    return (m >= WM_KEYFIRST && m <= WM_KEYLAST) || (m >= WM_MOUSEFIRST && m <= WM_MOUSELAST) || m == WM_MOUSEHOVER
        || m == WM_MOUSELEAVE || (m >= 0x0241 && m <= 0x0257) /* WM_POINTER* */ || m == WM_TOUCH
        || m == WM_INPUT;
}

LRESULT CALLBACK subclassProc(HWND h, UINT m, WPARAM w, LPARAM l);

void dispatchOne(HWND h) {
    Event e;
    {
        std::lock_guard lock(gQueueMutex);
        if (gQueue.empty()) return;
        e = gQueue.front();
        gQueue.pop_front();
    }
    if (e.vk >= 0) vstate::setKey(e.vk, e.vkDown);
    if (e.moveCursor) vstate::setCursor(e.cursor);
    LPARAM lp = e.lp;
    uintptr_t rawHandle = 0;
    if (e.raw) {
        std::lock_guard lock(gRawMutex);
        rawHandle       = gNextRaw++;
        gRaw[rawHandle] = e.rawMouse;
        lp              = static_cast<LPARAM>(rawHandle);
    }
    if (e.msg) {
        WNDPROC orig = gOrigProc.load(std::memory_order_acquire);
        WNDPROC head = reinterpret_cast<WNDPROC>(GetWindowLongPtrW(h, GWLP_WNDPROC));
        // Dispatch from the head of the WndProc chain so mods that subclassed after BeDD (e.g.
        // ImGui overlays) observe synthetic messages too; subclassProc passes them through while
        // tSyntheticDepth > 0.
        WNDPROC target = (head && head != &subclassProc) ? head : orig;
        if (target) {
            struct Guard {
                Guard() { ++tSyntheticDepth; }
                ~Guard() { --tSyntheticDepth; }
            } guard;
            gStats.synthetic.fetch_add(1, std::memory_order_relaxed);
            CallWindowProcW(target, h, e.msg, e.wp, lp);
        }
    }
    if (rawHandle) {
        std::lock_guard lock(gRawMutex);
        gRaw.erase(rawHandle);
    }
    {
        std::lock_guard lock(gQueueMutex);
        ++gDispatched;
    }
    gDispatchedCv.notify_all();
}

void keepHidden(HWND h);

LRESULT CALLBACK subclassProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    WNDPROC orig = gOrigProc.load(std::memory_order_acquire);
    if (!gSubclassActive.load(std::memory_order_acquire)) {
        return orig ? CallWindowProcW(orig, h, m, w, l) : DefWindowProcW(h, m, w, l);
    }
    if (m == gInputMsg) {
        dispatchOne(h);
        return 0;
    }
    if (m == gSyncMsg) {
        keepHidden(h);
        return 0;
    }
    if (tSyntheticDepth > 0) {
        return orig ? CallWindowProcW(orig, h, m, w, l) : DefWindowProcW(h, m, w, l);
    }
    if (options().trace) gMsgCounts[m < 0x400 ? m : 0x400].fetch_add(1, std::memory_order_relaxed);
    switch (m) {
    case WM_ACTIVATEAPP:
        if (!w) {
            gStats.swallowedFocus.fetch_add(1, std::memory_order_relaxed);
            return 0;
        }
        break;
    case WM_ACTIVATE:
        if (LOWORD(w) == WA_INACTIVE) {
            gStats.swallowedFocus.fetch_add(1, std::memory_order_relaxed);
            return 0;
        }
        break;
    case WM_KILLFOCUS:
    case WM_CAPTURECHANGED: gStats.swallowedFocus.fetch_add(1, std::memory_order_relaxed); return 0;
    case WM_NCACTIVATE:
        // Let Windows draw the inactive caption, but don't tell the game.
        if (!w) return DefWindowProcW(h, m, w, l);
        break;
    default: break;
    }
    if (isClientInput(m)) {
        gStats.swallowedInput.fetch_add(1, std::memory_order_relaxed);
        // Real raw input still needs DefWindowProc for the system's cleanup.
        if (m == WM_INPUT) return DefWindowProcW(h, m, w, l);
        return 0;
    }
    gStats.passed.fetch_add(1, std::memory_order_relaxed);
    return orig ? CallWindowProcW(orig, h, m, w, l) : DefWindowProcW(h, m, w, l);
}

DWORD processOf(HWND h) {
    DWORD pid = 0;
    GetWindowThreadProcessId(h, &pid);
    return pid;
}

std::wstring classOf(HWND h) {
    wchar_t buf[256]{};
    GetClassNameW(h, buf, 256);
    return buf;
}

std::string narrow(std::wstring const& w) {
    if (w.empty()) return {};
    int         n = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(n), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), n, nullptr, nullptr);
    return s;
}

// The largest visible, unowned top-level window of this process.
HWND findGameWindow() {
    struct Ctx {
        DWORD pid;
        HWND  best = nullptr;
        long  area = 0;
    } ctx{GetCurrentProcessId()};
    EnumWindows(
        [](HWND h, LPARAM p) -> BOOL {
            auto& c = *reinterpret_cast<Ctx*>(p);
            if (processOf(h) != c.pid || !IsWindowVisible(h) || GetWindow(h, GW_OWNER)) return TRUE;
            if ((GetWindowLongW(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) && !GetPropW(h, kHiddenProp)) return TRUE;
            RECT r{};
            GetWindowRect(h, &r);
            long area = (r.right - r.left) * (r.bottom - r.top);
            if (area > c.area) {
                c.area = area;
                c.best = h;
            }
            return TRUE;
        },
        reinterpret_cast<LPARAM>(&ctx)
    );
    return ctx.best;
}

bool isGoodFocusTarget(HWND h) {
    if (!h || !IsWindow(h) || !IsWindowVisible(h) || IsIconic(h)) return false;
    if (processOf(h) == GetCurrentProcessId()) return false;
    if (GetWindowLongW(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) return false;
    return true;
}

// Hand the foreground back (to the window that had it when the game started, else the next
// window below in Z order). Allowed because this process is the foreground process.
void giveAwayForeground(HWND game) {
    if (real::GetForegroundWindow() != game) return;
    HWND target = isGoodFocusTarget(gReturnFocus) ? gReturnFocus : nullptr;
    for (HWND w = GetTopWindow(nullptr); !target && w; w = GetWindow(w, GW_HWNDNEXT)) {
        if (w != game && isGoodFocusTarget(w) && !GetWindow(w, GW_OWNER)) target = w;
    }
    if (!target) return;
    real::SetForegroundWindow(target);
    log().info("gave the foreground back to {} [{}]", static_cast<void*>(target), narrow(classOf(target)));
}

// Left of the whole virtual desktop, so no monitor shows it.
int offScreenX(int windowWidth) { return GetSystemMetrics(SM_XVIRTUALSCREEN) - windowWidth - 64; }

bool isOnScreen(HWND h) {
    RECT r{}, v{GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN)}, both{};
    v.right  = v.left + GetSystemMetrics(SM_CXVIRTUALSCREEN);
    v.bottom = v.top + GetSystemMetrics(SM_CYVIRTUALSCREEN);
    GetWindowRect(h, &r);
    return IntersectRect(&both, &r, &v) != FALSE;
}

void setTaskbarButton(HWND h, bool shown) {
    // The taskbar does not follow WS_EX_TOOLWINDOW changes of a visible window: tell it directly.
    HRESULT       init = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    ITaskbarList* list = nullptr;
    if (SUCCEEDED(CoCreateInstance(CLSID_TaskbarList, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&list)))) {
        if (SUCCEEDED(list->HrInit())) shown ? list->AddTab(h) : list->DeleteTab(h);
        list->Release();
    }
    if (SUCCEEDED(init)) CoUninitialize();
}

// A tool window: no taskbar button, not in Alt+Tab.
void setHidden(HWND h) {
    SetPropW(h, kHiddenProp, reinterpret_cast<HANDLE>(1));
    LONG_PTR ex   = GetWindowLongPtrW(h, GWL_EXSTYLE);
    LONG_PTR want = (ex | WS_EX_TOOLWINDOW) & ~static_cast<LONG_PTR>(WS_EX_APPWINDOW);
    if (want == ex) return;
    SetWindowLongPtrW(h, GWL_EXSTYLE, want);
    real::SetWindowPos(h, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    if (IsWindowVisible(h)) setTaskbarButton(h, false);
    log().info("game window {} hidden from the taskbar and Alt+Tab", static_cast<void*>(h));
}

bool isHidden(HWND h) { return GetPropW(h, kHiddenProp) && (GetWindowLongW(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW); }

bool needsSync(HWND h) { return !isHidden(h) || isOnScreen(h); }

// Makes the window a hidden tool window off screen again. On the game thread only (requestSync):
// once it is found, and whenever the watcher sees it out of line (the game or a script moved it).
void keepHidden(HWND h) {
    bool changed = !isHidden(h);
    if (changed) setHidden(h);
    // Again after a style change: the frame (and so the client area) is smaller now.
    if (changed || isOnScreen(h)) log().info("{}", applyWindowLayout(options().clientWidth, options().clientHeight));
}

void requestSync() {
    HWND h = gWindow.load();
    if (h && gSyncMsg) PostMessageW(h, gSyncMsg, 0, 0);
}

void rememberReturnFocus() {
    char buf[32]{};
    if (GetEnvironmentVariableA("BEDD_RETURN_FOCUS", buf, sizeof(buf)) > 0) {
        gReturnFocus = reinterpret_cast<HWND>(static_cast<uintptr_t>(std::strtoull(buf, nullptr, 0)));
        return;
    }
    HWND fg = real::GetForegroundWindow();
    if (!fg || processOf(fg) == GetCurrentProcessId()) return;
    gReturnFocus = fg;
}

void traceTick() {
    std::string msgs;
    for (size_t i = 0; i < gMsgCounts.size(); ++i) {
        uint32_t n = gMsgCounts[i].exchange(0);
        if (!n) continue;
        msgs += std::format(" 0x{:04X}={}", i, n);
    }
    log().info(
        "trace: synthetic={} swallowedInput={} swallowedFocus={} passed={} realForeground={} | msgs:{} | api: {} | gameinput: {}",
        gStats.synthetic.load(),
        gStats.swallowedInput.load(),
        gStats.swallowedFocus.load(),
        gStats.passed.load(),
        real::GetForegroundWindow() == gWindow.load(),
        msgs.empty() ? " none" : msgs,
        apiHookStats(),
        gameInputStats()
    );
}

void subclass(HWND h) {
    gGameThread = GetWindowThreadProcessId(h, nullptr);
    if (gSubclassedWindow.load(std::memory_order_acquire) == h) {
        gWindow.store(h, std::memory_order_release);
        gSubclassActive.store(true, std::memory_order_release);
        RECT c{};
        GetClientRect(h, &c);
        log().info(
            "game window {} [{}] re-activated in existing WndProc chain (client {}x{}, thread {})",
            static_cast<void*>(h),
            narrow(classOf(h)),
            c.right,
            c.bottom,
            gGameThread.load()
        );
        return;
    }
    // Seed gOrigProc before installing subclassProc so a message arriving on the game thread
    // before SetWindowLongPtrW returns already has a valid next WndProc.
    auto cur = reinterpret_cast<WNDPROC>(GetWindowLongPtrW(h, GWLP_WNDPROC));
    if (cur && cur != &subclassProc) gOrigProc.store(cur, std::memory_order_release);
    SetLastError(0);
    WNDPROC prev = reinterpret_cast<WNDPROC>(
        SetWindowLongPtrW(h, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(&subclassProc))
    );
    if (!prev && GetLastError() != 0) {
        log().warn("failed to subclass game window {} (err={})", static_cast<void*>(h), GetLastError());
        return;
    }
    if (prev && prev != &subclassProc) gOrigProc.store(prev, std::memory_order_release);
    gSubclassedWindow.store(h, std::memory_order_release);
    gSubclassActive.store(true, std::memory_order_release);
    gWindow.store(h, std::memory_order_release);
    RECT c{};
    GetClientRect(h, &c);
    log().info(
        "game window {} [{}] subclassed (client {}x{}, thread {})",
        static_cast<void*>(h),
        narrow(classOf(h)),
        c.right,
        c.bottom,
        gGameThread.load()
    );
}

void watch(std::stop_token stop) {
    using namespace std::chrono;
    auto lastTrace  = steady_clock::now();
    auto lastSync   = steady_clock::now();
    auto guardUntil = steady_clock::time_point{};
    while (!stop.stop_requested()) {
        HWND h = gWindow.load();
        if (!h || !IsWindow(h)) {
            if (h) {
                log().warn("game window {} is gone", static_cast<void*>(h));
                gWindow       = nullptr;
                HWND expected = h;
                if (gSubclassedWindow.compare_exchange_strong(expected, nullptr, std::memory_order_acq_rel)) {
                    gOrigProc.store(nullptr, std::memory_order_release);
                }
            }
            if (HWND found = findGameWindow()) {
                subclass(found);
                requestSync();
                log().info("{}", applyWindowLayout(options().clientWidth, options().clientHeight));
                fakeFocusGained();
                // The game may still activate itself while it starts up: keep handing the
                // foreground back for a while.
                guardUntil = steady_clock::now() + seconds(30);
            }
        } else {
            if (real::GetForegroundWindow() == h) {
                gStats.realForegroundSeen.fetch_add(1, std::memory_order_relaxed);
                if (steady_clock::now() < guardUntil) giveAwayForeground(h);
            }
            if (steady_clock::now() - lastSync > milliseconds(500)) {
                lastSync = steady_clock::now();
                if (needsSync(h)) requestSync();
            }
        }
        if (options().trace && steady_clock::now() - lastTrace > seconds(5)) {
            lastTrace = steady_clock::now();
            traceTick();
        }
        std::this_thread::sleep_for(milliseconds(100));
    }
}

} // namespace

HWND gameWindow() { return gWindow.load(std::memory_order_relaxed); }

bool gameThreadIsCurrent() { return GetCurrentThreadId() == gGameThread.load(std::memory_order_relaxed); }

bool inSyntheticDispatch() { return tSyntheticDepth > 0; }

Stats& stats() { return gStats; }

bool post(Event const& e) {
    HWND h = gWindow.load();
    if (!h) return false;
    {
        std::lock_guard lock(gQueueMutex);
        gQueue.push_back(e);
        ++gPosted;
    }
    if (!PostMessageW(h, gInputMsg, 0, 0)) {
        std::lock_guard lock(gQueueMutex);
        gQueue.pop_back();
        --gPosted;
        return false;
    }
    return true;
}

bool flush(std::chrono::milliseconds timeout) {
    std::unique_lock lock(gQueueMutex);
    uint64_t target = gPosted;
    return gDispatchedCv.wait_for(lock, timeout, [&] { return gDispatched >= target; });
}

RAWMOUSE const* syntheticRawMouse(HRAWINPUT h) {
    std::lock_guard lock(gRawMutex);
    auto            it = gRaw.find(reinterpret_cast<uintptr_t>(h));
    return it == gRaw.end() ? nullptr : &it->second;
}

std::string applyWindowLayout(int clientW, int clientH) {
    HWND h = gWindow.load();
    if (!h) return "no game window yet";
    // The manager shows the game: the window itself always stays off screen.
    std::string done;
    int         x = 40, y = 40;
    if (clientW > 0 && clientH > 0) {
        RECT r{0, 0, clientW, clientH};
        AdjustWindowRectExForDpi(
            &r,
            static_cast<DWORD>(GetWindowLongW(h, GWL_STYLE)),
            FALSE,
            static_cast<DWORD>(GetWindowLongW(h, GWL_EXSTYLE)),
            GetDpiForWindow(h)
        );
        int w = r.right - r.left, hgt = r.bottom - r.top;
        x     = offScreenX(w);
        if (IsZoomed(h) || IsIconic(h)) {
            // Restore without activating: SetWindowPlacement with SW_SHOWNOACTIVATE.
            WINDOWPLACEMENT wp{sizeof(WINDOWPLACEMENT)};
            GetWindowPlacement(h, &wp);
            wp.showCmd          = SW_SHOWNOACTIVATE;
            wp.rcNormalPosition = RECT{x, y, x + w, y + hgt};
            SetWindowPlacement(h, &wp);
        }
        real::SetWindowPos(h, nullptr, x, y, w, hgt, SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOOWNERZORDER);
        RECT c{};
        GetClientRect(h, &c);
        done = std::format("client {}x{} at ({},{})", c.right, c.bottom, x, y);
    } else {
        RECT wr{};
        GetWindowRect(h, &wr);
        x = offScreenX(wr.right - wr.left);
        real::SetWindowPos(h, nullptr, x, wr.top, 0, 0, SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOSIZE);
        done = std::format("moved off screen to x={}", x);
    }
    real::SetWindowPos(h, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    giveAwayForeground(h);
    return "window layout: " + done + ", sent to the back of the Z order";
}

void fakeFocusGained() {
    HWND h = gWindow.load();
    if (!h) return;
    post(Event{.msg = WM_ACTIVATEAPP, .wp = TRUE, .lp = 0});
    post(Event{.msg = WM_ACTIVATE, .wp = WA_ACTIVE, .lp = 0});
    post(Event{.msg = WM_SETFOCUS, .wp = 0, .lp = 0});
}

void setManaged(bool on) { gManaged = on; }

bool managed() { return gManaged.load(); }

void prepareFirstShow(HWND h) {
    if (IsWindowVisible(h) || GetWindow(h, GW_OWNER) || (GetWindowLongW(h, GWL_STYLE) & WS_CHILD)) return;
    // Before the first show: no taskbar button and no frame on screen, not even for a moment.
    setHidden(h);
    RECT r{};
    GetWindowRect(h, &r);
    real::SetWindowPos(h, nullptr, offScreenX(r.right - r.left), r.top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
}

bool keepOffScreen(HWND h) { return isHidden(h); }

bool hideNewWindows() { return !gCreatedHidden.load(); }

void markHidden(HWND h) {
    SetPropW(h, kHiddenProp, reinterpret_cast<HANDLE>(1));
    gCreatedHidden = true;
}

int offScreenLeft(int windowWidth) { return offScreenX(windowWidth); }

void startWindowWatcher() {
    gInputMsg = RegisterWindowMessageW(L"BeDD.Event");
    gSyncMsg  = RegisterWindowMessageW(L"BeDD.Sync");
    rememberReturnFocus();
    gWatcher = std::jthread(watch);
}

void stopWindowWatcher() {
    if (gWatcher.joinable()) {
        gWatcher.request_stop();
        gWatcher.join();
    }
    gSubclassActive.store(false, std::memory_order_release);
    HWND    h      = gWindow.exchange(nullptr);
    HWND    sub    = gSubclassedWindow.load(std::memory_order_acquire);
    HWND    target = h ? h : sub;
    WNDPROC orig   = gOrigProc.load(std::memory_order_acquire);
    if (!target) return;
    if (!IsWindow(target)) {
        gSubclassedWindow.store(nullptr, std::memory_order_release);
        gOrigProc.store(nullptr, std::memory_order_release);
        return;
    }
    auto cur = reinterpret_cast<WNDPROC>(GetWindowLongPtrW(target, GWLP_WNDPROC));
    if (orig && cur == &subclassProc) {
        SetLastError(0);
        if (SetWindowLongPtrW(target, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(orig)) != 0 || GetLastError() == 0) {
            gSubclassedWindow.store(nullptr, std::memory_order_release);
            gOrigProc.store(nullptr, std::memory_order_release);
            return;
        }
    }
    // Another mod sits at the head of target's WndProc chain (or restoring failed), so
    // subclassProc must stay in the chain in pass-through mode; pin our module so FreeLibrary
    // cannot unmap subclassProc while target still references it.
    gSubclassedWindow.store(target, std::memory_order_release);
    HMODULE pinned = nullptr;
    GetModuleHandleExW(
        GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
        reinterpret_cast<LPCWSTR>(&subclassProc),
        &pinned
    );
    log().warn(
        "game window {} WndProc was subclassed by another mod; leaving chain intact in pass-through mode (module "
        "pinned)",
        static_cast<void*>(target)
    );
}

} // namespace bedd
