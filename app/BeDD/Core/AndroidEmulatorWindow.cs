using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace BeDD.Core;

public interface IEmulatorWindowController
{
    nint FindWindow(string serial, string avdName);
    bool Cloak(nint hwnd);
    void Restore(nint hwnd);
    bool Reveal(nint hwnd) => false;
}

internal sealed class NullEmulatorWindowController : IEmulatorWindowController
{
    public static readonly NullEmulatorWindowController Instance = new();

    public nint FindWindow(string serial, string avdName) => 0;
    public bool Cloak(nint hwnd) => false;
    public void Restore(nint hwnd) { }
    public bool Reveal(nint hwnd) => false;
}

// Discovers and cloaks the standalone Android Emulator (qemu-system-*) Win32 window using the exact
// same technique as PC BeDD (Window.cpp): WS_EX_TOOLWINDOW without WS_EX_APPWINDOW, ITaskbarList::DeleteTab
// so WS_VISIBLE stays intact for live 60 FPS DWM Thumbnails, moved off-screen to the left of the
// virtual desktop and lowered to HWND_BOTTOM. Restores style, position, and taskbar entry on detach/dispose.
internal sealed unsafe partial class Win32EmulatorWindowController : IEmulatorWindowController
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint CLSCTX_INPROC_SERVER = 0x1;

    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11d0-958A-006097C9A090");
    private static readonly Guid IidITaskbarList = new("56FDF342-FD6D-11d0-958A-006097C9A090");
    private static readonly WNDENUMPROC s_enumProc = EnumWindowCallback;
    private static readonly WNDENUMPROC s_enumOwnedProc = EnumOwnedWindowCallback;

    private sealed class SearchState
    {
        public string AvdName = "";
        public string ConsolePort = "";
        public HWND Best;
        public bool BestVisible;
        public long BestArea = -1;
    }

    private sealed class OwnedSearchState
    {
        public HWND Owner;
        public uint OwnerPid;
        public bool VisibleOnly;
        public List<HWND> Results = [];
    }

    private sealed record CloakedWindowState(HWND Hwnd, int OrigExStyle, RECT OrigRect, List<HWND> OwnedWindows);

    private readonly object _lock = new();
    private CloakedWindowState? _cloaked;

    public nint FindWindow(string serial, string avdName)
    {
        string port = TryExtractConsolePort(serial);
        string avd = (avdName ?? "").Trim();
        if (port.Length == 0 && avd.Length == 0)
            return 0;

        var state = new SearchState
        {
            AvdName = avd,
            ConsolePort = port,
        };
        var handle = GCHandle.Alloc(state);
        try
        {
            PInvoke.EnumWindows(s_enumProc, (LPARAM)GCHandle.ToIntPtr(handle));
            return state.Best;
        }
        finally
        {
            handle.Free();
        }
    }

    public bool Cloak(nint hwnd)
    {
        if (hwnd == 0)
            return false;
        var h = new HWND(hwnd);
        if (!PInvoke.IsWindow(h))
            return false;

        lock (_lock)
        {
            if (_cloaked is { } existing)
            {
                if (existing.Hwnd == h)
                {
                    ApplyCloak(h, existing.OrigRect, existing.OwnedWindows);
                    return true;
                }
                RestoreLocked(existing);
                _cloaked = null;
            }

            int origEx = PInvoke.GetWindowLong(h, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
            RECT origRect = default;
            bool gotRect = false;
            if (PInvoke.IsIconic(h) || PInvoke.IsZoomed(h))
            {
                var wp = new WINDOWPLACEMENT { length = (uint)sizeof(WINDOWPLACEMENT) };
                if (PInvoke.GetWindowPlacement(h, ref wp))
                {
                    origRect = wp.rcNormalPosition;
                    gotRect = true;
                }
            }
            if (!gotRect && !PInvoke.GetWindowRect(h, out origRect))
                return false;

            var ownedWindows = new List<HWND>();
            _cloaked = new CloakedWindowState(h, origEx, origRect, ownedWindows);
            ApplyCloak(h, origRect, ownedWindows);
            return true;
        }
    }

    public void Restore(nint hwnd)
    {
        lock (_lock)
        {
            if (_cloaked is not { } state)
                return;
            if (hwnd != 0 && state.Hwnd != new HWND(hwnd))
                return;
            _cloaked = null;
            RestoreLocked(state);
        }
    }

    public bool Reveal(nint hwnd)
    {
        if (hwnd == 0)
            return false;
        var h = new HWND(hwnd);
        if (!PInvoke.IsWindow(h))
            return false;

        lock (_lock)
        {
            if (_cloaked is { } existing && existing.Hwnd == h)
            {
                PInvoke.SetWindowLong(h, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, existing.OrigExStyle);
                foreach (HWND owned in existing.OwnedWindows)
                {
                    if (PInvoke.IsWindow(owned))
                        PInvoke.ShowWindow(owned, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
                }
                _cloaked = null;
            }

            int ex = PInvoke.GetWindowLong(h, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
            int wantEx = (ex & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW;
            if (wantEx != ex)
            {
                PInvoke.SetWindowLong(h, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, wantEx);
                PInvoke.SetWindowPos(
                    h,
                    default,
                    0,
                    0,
                    0,
                    0,
                    SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
                    SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                    SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
                    SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
                    SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
            }

            RECT rect = default;
            bool gotRect = false;
            if (PInvoke.IsIconic(h) || PInvoke.IsZoomed(h))
            {
                var wp = new WINDOWPLACEMENT { length = (uint)sizeof(WINDOWPLACEMENT) };
                if (PInvoke.GetWindowPlacement(h, ref wp))
                {
                    rect = wp.rcNormalPosition;
                    gotRect = true;
                }
            }
            if (!gotRect)
                gotRect = PInvoke.GetWindowRect(h, out rect);

            int width = gotRect ? Math.Max(1, rect.right - rect.left) : 480;
            int height = gotRect ? Math.Max(1, rect.bottom - rect.top) : 800;
            int screenW = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXSCREEN);
            int screenH = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYSCREEN);
            int x = Math.Max(60, (screenW - width) / 2);
            int y = Math.Max(40, (screenH - height) / 2);

            foreach (HWND owned in EnumerateOwnedWindows(h, visibleOnly: false))
            {
                if (!PInvoke.IsWindowVisible(owned))
                    PInvoke.ShowWindow(owned, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
            }

            PInvoke.ShowWindow(h, SHOW_WINDOW_CMD.SW_SHOWNORMAL);
            PInvoke.SetWindowPos(
                h,
                default, // HWND_TOP
                x,
                y,
                0,
                0,
                SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
            SetTaskbarButton(h, shown: true);
            PInvoke.SetForegroundWindow(h);
            return true;
        }
    }

    private static void ApplyCloak(HWND h, RECT origRect, List<HWND> hiddenOwned)
    {
        int ex = PInvoke.GetWindowLong(h, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        int want = (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        if (want != ex)
        {
            PInvoke.SetWindowLong(h, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, want);
            PInvoke.SetWindowPos(
                h,
                default,
                0,
                0,
                0,
                0,
                SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
                SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
                SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
                SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
            if (PInvoke.IsWindowVisible(h))
                SetTaskbarButton(h, shown: false);
        }

        int width = Math.Max(1, origRect.right - origRect.left);
        int height = Math.Max(1, origRect.bottom - origRect.top);
        int offX = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN) - width - 256;
        int y = origRect.top;

        if (PInvoke.IsZoomed(h) || PInvoke.IsIconic(h))
        {
            var wp = new WINDOWPLACEMENT { length = (uint)sizeof(WINDOWPLACEMENT) };
            if (PInvoke.GetWindowPlacement(h, ref wp))
            {
                wp.showCmd = SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE;
                wp.rcNormalPosition = new RECT(offX, y, offX + width, y + height);
                PInvoke.SetWindowPlacement(h, in wp);
            }
        }

        PInvoke.SetWindowPos(
            h,
            default,
            offX,
            y,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER);
        PInvoke.SetWindowPos(
            h,
            new HWND(1), // HWND_BOTTOM
            0,
            0,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);

        foreach (HWND owned in EnumerateOwnedWindows(h, visibleOnly: true))
        {
            PInvoke.ShowWindow(owned, SHOW_WINDOW_CMD.SW_HIDE);
            if (!hiddenOwned.Contains(owned))
                hiddenOwned.Add(owned);
        }
    }

    private static void RestoreLocked(CloakedWindowState state)
    {
        if (!PInvoke.IsWindow(state.Hwnd))
            return;

        int restoreX = state.OrigRect.left;
        int restoreY = state.OrigRect.top;
        if (state.OrigRect.right <= PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN))
        {
            restoreX = 100;
            restoreY = 100;
        }

        PInvoke.SetWindowLong(state.Hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, state.OrigExStyle);
        PInvoke.SetWindowPos(
            state.Hwnd,
            default,
            restoreX,
            restoreY,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
        if (PInvoke.IsWindowVisible(state.Hwnd))
            SetTaskbarButton(state.Hwnd, shown: true);

        foreach (HWND owned in state.OwnedWindows)
        {
            if (PInvoke.IsWindow(owned))
                PInvoke.ShowWindow(owned, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
        }
    }

    private static BOOL EnumWindowCallback(HWND h, LPARAM lParam)
    {
        var handle = GCHandle.FromIntPtr(lParam);
        if (handle.Target is not SearchState state)
            return false;

        if (!PInvoke.IsWindow(h))
            return true;
        if (!PInvoke.GetWindow(h, GET_WINDOW_CMD.GW_OWNER).IsNull)
            return true;
        if ((PInvoke.GetWindowLong(h, WINDOW_LONG_PTR_INDEX.GWL_STYLE) & WS_CHILD) != 0)
            return true;

        uint pid = 0;
        PInvoke.GetWindowThreadProcessId(h, &pid);
        if (pid == 0)
            return true;

        string? proc = ForegroundWatch.ProcessName(pid);
        if (proc is null || !proc.StartsWith("qemu-system", StringComparison.OrdinalIgnoreCase))
            return true;

        Span<char> buf = stackalloc char[256];
        string title;
        fixed (char* p = buf)
        {
            int n = PInvoke.GetWindowText(h, p, buf.Length);
            if (n <= 0)
                return true;
            title = new string(p, 0, n);
        }

        if (!MatchesEmulatorWindowTitle(title, state.AvdName, state.ConsolePort))
            return true;

        if (!PInvoke.GetWindowRect(h, out var rect))
            return true;
        long area = (long)Math.Max(0, rect.right - rect.left) * Math.Max(0, rect.bottom - rect.top);
        bool visible = PInvoke.IsWindowVisible(h);

        if (state.Best.IsNull ||
            (visible && !state.BestVisible) ||
            (visible == state.BestVisible && area > state.BestArea))
        {
            state.Best = h;
            state.BestVisible = visible;
            state.BestArea = area;
        }

        return true;
    }

    private static List<HWND> EnumerateOwnedWindows(HWND owner, bool visibleOnly)
    {
        uint ownerPid = 0;
        PInvoke.GetWindowThreadProcessId(owner, &ownerPid);
        if (ownerPid == 0)
            return [];

        var state = new OwnedSearchState
        {
            Owner = owner,
            OwnerPid = ownerPid,
            VisibleOnly = visibleOnly,
        };
        var handle = GCHandle.Alloc(state);
        try
        {
            PInvoke.EnumWindows(s_enumOwnedProc, (LPARAM)GCHandle.ToIntPtr(handle));
            return state.Results;
        }
        finally
        {
            handle.Free();
        }
    }

    private static BOOL EnumOwnedWindowCallback(HWND h, LPARAM lParam)
    {
        var handle = GCHandle.FromIntPtr(lParam);
        if (handle.Target is not OwnedSearchState state)
            return false;

        if (h == state.Owner || !PInvoke.IsWindow(h))
            return true;
        if (state.VisibleOnly && !PInvoke.IsWindowVisible(h))
            return true;
        if ((PInvoke.GetWindowLong(h, WINDOW_LONG_PTR_INDEX.GWL_STYLE) & WS_CHILD) != 0)
            return true;
        if (PInvoke.GetWindow(h, GET_WINDOW_CMD.GW_OWNER) != state.Owner)
            return true;

        uint pid = 0;
        PInvoke.GetWindowThreadProcessId(h, &pid);
        if (pid != state.OwnerPid)
            return true;

        state.Results.Add(h);
        return true;
    }

    internal static string TryExtractConsolePort(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return "";
        string s = serial.Trim();
        const string prefix = "emulator-";
        if (!s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return "";
        string port = s[prefix.Length..].Trim();
        if (port.Length == 0)
            return "";
        foreach (char c in port)
        {
            if (c is < '0' or > '9')
                return "";
        }
        return port;
    }

    internal static bool MatchesEmulatorWindowTitle(string title, string avdName, string consolePort)
    {
        if (string.IsNullOrWhiteSpace(title))
            return false;

        if (!string.IsNullOrWhiteSpace(consolePort))
        {
            string port = consolePort.Trim();
            if (TryMatchExplicitColonPort(title, port, out bool matchedExplicitPort))
                return matchedExplicitPort;

            int idx = 0;
            while ((idx = title.IndexOf(port, idx, StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = idx == 0 || !char.IsAsciiDigit(title[idx - 1]);
                int end = idx + port.Length;
                bool rightOk = end == title.Length || !char.IsAsciiDigit(title[end]);
                if (leftOk && rightOk)
                    return true;
                idx = end;
            }
        }

        if (!string.IsNullOrWhiteSpace(avdName))
        {
            string avd = avdName.Trim();
            int idx = 0;
            while ((idx = title.IndexOf(avd, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                bool leftOk = idx == 0 || !IsAvdIdentifierChar(title[idx - 1]);
                int end = idx + avd.Length;
                bool rightOk = end == title.Length || !IsAvdIdentifierChar(title[end]);
                if (leftOk && rightOk)
                    return true;
                idx += 1;
            }
        }

        return false;
    }

    private static bool TryMatchExplicitColonPort(string title, string expectedPort, out bool matched)
    {
        bool foundExplicitPort = false;
        for (int i = 0; i < title.Length; i++)
        {
            if (title[i] != ':')
                continue;
            int start = i + 1;
            int end = start;
            while (end < title.Length && char.IsAsciiDigit(title[end]))
                end++;
            int len = end - start;
            if (len is 4 or 5)
            {
                foundExplicitPort = true;
                if (title.AsSpan(start, len).SequenceEqual(expectedPort.AsSpan()))
                {
                    matched = true;
                    return true;
                }
            }
        }

        matched = false;
        return foundExplicitPort;
    }

    private static bool IsAvdIdentifierChar(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-';

    // Raw COM vtable call into ITaskbarList::AddTab / DeleteTab (zero RCW / zero reflection / NativeAOT-safe).
    private static void SetTaskbarButton(HWND h, bool shown)
    {
        int init = CoInitializeEx(null, COINIT_APARTMENTTHREADED);
        try
        {
            Guid clsid = ClsidTaskbarList;
            Guid iid = IidITaskbarList;
            void* unk = null;
            if (CoCreateInstance(&clsid, null, CLSCTX_INPROC_SERVER, &iid, &unk) < 0 || unk is null)
                return;
            try
            {
                void** vtbl = *(void***)unk;
                var hrInit = (delegate* unmanaged[Stdcall]<void*, int>)vtbl[3];
                if (hrInit(unk) >= 0)
                {
                    if (shown)
                    {
                        var addTab = (delegate* unmanaged[Stdcall]<void*, nint, int>)vtbl[4];
                        addTab(unk, (nint)h.Value);
                    }
                    else
                    {
                        var deleteTab = (delegate* unmanaged[Stdcall]<void*, nint, int>)vtbl[5];
                        deleteTab(unk, (nint)h.Value);
                    }
                }
            }
            finally
            {
                void** vtbl = *(void***)unk;
                var release = (delegate* unmanaged[Stdcall]<void*, uint>)vtbl[2];
                release(unk);
            }
        }
        finally
        {
            if (init >= 0)
                CoUninitialize();
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(void* pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* rclsid, void* pUnkOuter, uint dwClsContext, Guid* riid, void** ppv);
}
