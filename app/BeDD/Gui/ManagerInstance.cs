using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using BeDD.Core;
using Windows.Win32;

namespace BeDD.Gui;

// How the one manager of a logon session is found from outside: the named mutex it holds while it
// runs (`Local\BeDD.v2.Manager`), the named event that stops it (`Local\BeDD.v2.Manager.Stop`) and
// its window class. The names differ from v1's PowerShell manager (`Local\BeDD.Manager`), which
// links games over a pipe v2 games no longer have: one left running must not pass for a v2 manager. With BEDD_HOME pointing elsewhere every name gets a suffix made from that folder, so
// a BeDD tree of its own (tests, a recording) has a manager of its own that sees only its games.
public static class ManagerInstance
{
    private const string MutexBase = @"Local\BeDD.v2.Manager";
    private const string StopBase = @"Local\BeDD.v2.Manager.Stop";
    private const string ClassBase = "BeDD.v2.Manager";

    // Tests set this to get names nobody else uses.
    internal static string? SuffixOverride { get; set; }

    // "" for the default home, else "." and 16 hex digits of the home folder's hash.
    public static string Suffix
    {
        get
        {
            if (SuffixOverride is not null)
                return SuffixOverride;
            string root = Paths.Root;
            string def = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BeDD");
            if (string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(def), StringComparison.OrdinalIgnoreCase))
                return "";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(root).ToUpperInvariant()));
            return "." + Convert.ToHexStringLower(hash, 0, 8);
        }
    }

    // Held by the running manager; launchers check it to decide whether to start BeDD.exe.
    public static string MutexName => MutexBase + Suffix;

    // Set it and the manager closes every game without asking, then exits.
    public static string StopEventName => StopBase + Suffix;

    public static string WindowClass => ClassBase + Suffix;

    private static string StatePath => Path.Combine(Paths.Logs, $"manager{Suffix}.{SessionId}.json");
    private static readonly int SessionId = GetSession();
    private static int GetSession()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }

    // Written only by the mutex owner. A stale file cannot outlive its PID/start-time pair.
    internal static void Publish(string state, GameMonitor? monitor = null)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var previews = new JsonArray();
            if (monitor is not null)
            {
                lock (monitor.Sync)
                    foreach (var game in monitor.Games)
                        previews.Add((JsonNode)game.SamplePreview(Environment.TickCount64));
            }
            var data = new JsonObject
            {
                ["pid"] = process.Id, ["start"] = process.StartTime.ToUniversalTime().Ticks, ["state"] = state,
                ["previews"] = previews, ["previewMode"] = monitor?.Polling == true ? "poll" : "auto",
                ["previewFps"] = monitor is null ? null : monitor.Polling ? 1000.0 / Math.Max(250, monitor.PreviewPeriodMs) : monitor.StreamFps,
                ["previewMaxWidth"] = monitor?.PreviewMaxWidth,
            };
            Directory.CreateDirectory(Paths.Logs);
            string path = StatePath;
            File.WriteAllText(path + ".tmp", data.ToJsonString());
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void ClearState()
    {
        try { File.Delete(StatePath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static JsonObject? ReadState()
    {
        try
        {
            using var stream = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (JsonNode.Parse(stream) is not JsonObject data ||
                data["pid"] is not JsonValue id || !id.TryGetValue<int>(out int pid) ||
                data["start"] is not JsonValue stamp || !stamp.TryGetValue<long>(out long ticks) ||
                data["state"] is not JsonValue phase || !phase.TryGetValue<string>(out var state) ||
                state is not ("starting" or "running" or "hidden" or "stopping"))
                return null;
            return Discovery.MatchesProcess(new GameEndpoint { Pid = pid, ProcessStartUtcTicks = ticks }) ? data : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    // Whether a manager holds the mutex right now.
    public static bool IsRunning()
    {
        if (ReadState() is not null)
            return true;
        if (!Mutex.TryOpenExisting(MutexName, out var mutex))
            return FindWindow().Pid > 0;
        using (mutex)
        {
            bool owned;
            try
            {
                owned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                owned = true;
            }
            if (owned)
                mutex.ReleaseMutex();
            return !owned;
        }
    }

    // The manager's window and process id, or (0, 0) when it has no window (yet).
    public static (nint Hwnd, int Pid, bool Visible) FindWindow()
    {
        var hwnd = PInvoke.FindWindow(WindowClass, null);
        if (hwnd.IsNull)
            return (0, 0, false);
        uint pid;
        unsafe
        {
            _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        }
        return (hwnd, (int)pid, PInvoke.IsWindowVisible(hwnd));
    }

    // The games a manager would show: the running clients in the run folder.
    public static int CountGames(string? runDir = null) =>
        Discovery.List(runDir: runDir).Count(e => !e.HideFromManager && string.Equals(e.Kind, "client", StringComparison.OrdinalIgnoreCase));

    // Asks the running manager to close its games and exit. False when none runs.
    public static bool SignalStop()
    {
        if (!EventWaitHandle.TryOpenExisting(StopEventName, out var ev))
            return false;
        using (ev)
            return ev.Set();
    }

    // Waits until no manager holds the mutex. False on timeout.
    public static bool WaitForExit(TimeSpan timeout)
    {
        if (!Mutex.TryOpenExisting(MutexName, out var mutex))
            return true;
        using (mutex)
        {
            try
            {
                if (!mutex.WaitOne(timeout))
                    return false;
            }
            catch (AbandonedMutexException)
            {
            }
            mutex.ReleaseMutex();
            return true;
        }
    }
}
