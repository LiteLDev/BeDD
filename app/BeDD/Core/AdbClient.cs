using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeDD.Cli;

namespace BeDD.Core;

public enum AndroidTargetMode
{
    Auto,
    Vm,
    Device,
}

public sealed record NativeModEndpoint(int Port, string Token, int Pid, string Source, string Runtime);

// Keep the target verbatim: a TCP listener can also point to e.g. a localabstract socket.
public sealed record AdbForward(string Serial, int LocalPort, string Remote)
{
    public int? RemotePort => ParseTcpPort(Remote);

    internal static int? ParseTcpPort(string endpoint) =>
        endpoint.StartsWith("tcp:", StringComparison.Ordinal) &&
        int.TryParse(endpoint.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int port) &&
        port is > 0 and <= 65535 ? port : null;
}

public sealed record AdbDevice(string Serial, string State, string Model, string Product, string Device)
{
    public bool IsEmulator => Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase);
    public string Transport => IsEmulator ? "emulator" : (Serial.Contains(':') ? "tcpip" : "usb");
    public string TargetMode => IsEmulator ? "vm" : "device";
}

public interface IAndroidInputSession : IDisposable
{
    bool SupportsMotionEvent { get; }
    bool SupportsMouseScroll { get; }
    bool TryExecute(string command, int timeoutMs = 2500);
}

public interface IAdbClient
{
    List<AdbDevice> ListDevices();
    List<AdbForward> ListForwards() => throw new NotSupportedException("ListForwards is not implemented");
    int Forward(string serial, int localPort, int remotePort);
    void RemoveForward(string serial, int localPort);
    (int ExitCode, string Stdout, string Stderr) Shell(string serial, string args, int timeoutMs = 15000);
    byte[] ExecOutBytes(string serial, string args, int timeoutMs = 30000);
    (int Width, int Height) GetScreenSize(string serial);
    (int Width, int Height) TryGetDisplaySize(string serial) => GetScreenSize(serial);

    string Connect(string hostPort) => throw new NotSupportedException("Connect is not implemented");
    string Pair(string hostPort, string code) => throw new NotSupportedException("Pair is not implemented");
    string Disconnect(string hostPort = "") => throw new NotSupportedException("Disconnect is not implemented");
    void Push(string serial, string localPath, string remotePath) => throw new NotSupportedException("Push is not implemented");
    void EmuKill(string serial) => throw new NotSupportedException("EmuKill is not implemented");

    string GetProp(string serial, string prop)
    {
        if (string.IsNullOrWhiteSpace(prop))
            throw new ArgumentException("prop is required", nameof(prop));
        string key = prop.Trim();
        if (!AdbClient.IsValidPropKey(key))
            throw new ArgumentException($"invalid Android property key '{prop}'", nameof(prop));
        var (exit, stdout, _) = Shell(serial, $"getprop {key}", 10000);
        return exit == 0 ? stdout.Trim() : "";
    }

    bool HasPackage(string serial, string packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
            throw new ArgumentException("packageName is required", nameof(packageName));
        string pkg = packageName.Trim();
        if (!AdbClient.IsValidPackageName(pkg))
            throw new ArgumentException($"invalid Android package name '{packageName}'", nameof(packageName));
        var (exit, stdout, _) = Shell(serial, $"pm path {pkg}", 10000);
        return exit == 0 && stdout.Contains("package:", StringComparison.Ordinal);
    }

    void StartApp(string serial, string packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
            throw new ArgumentException("packageName is required", nameof(packageName));
        string pkg = packageName.Trim();
        if (!AdbClient.IsValidPackageName(pkg))
            throw new ArgumentException($"invalid Android package name '{packageName}'", nameof(packageName));
        var (exit, _, stderr) = Shell(serial, $"monkey -p {pkg} -c android.intent.category.LAUNCHER 1", 15000);
        if (exit != 0)
            throw new InvalidOperationException($"failed to start '{pkg}': {stderr.Trim()}");
    }

    void ForceStopApp(string serial, string packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
            throw new ArgumentException("packageName is required", nameof(packageName));
        string pkg = packageName.Trim();
        if (!AdbClient.IsValidPackageName(pkg))
            throw new ArgumentException($"invalid Android package name '{packageName}'", nameof(packageName));
        var (exit, _, stderr) = Shell(serial, $"am force-stop {pkg}", 15000);
        if (exit != 0)
            throw new InvalidOperationException($"failed to force-stop '{pkg}': {stderr.Trim()}");
    }

    string DumpLogcat(string serial, string tag, int maxLines = 200) => "";
    NativeModEndpoint? DiscoverNativeEndpoint(string serial) => null;
    IAndroidInputSession? OpenInputSession(string serial) => null;
}

// Thin wrapper around adb.exe for listing devices, port forwarding, shell commands and screencap.
public sealed class AdbClient : IAdbClient
{
    private readonly string? _explicitPath;

    public AdbClient(string? adbPath = null)
    {
        _explicitPath = string.IsNullOrWhiteSpace(adbPath) ? null : adbPath.Trim();
    }

    public static string? FindAdbPath()
    {
        string? envOverride = Environment.GetEnvironmentVariable("BEDD_ADB");
        if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(envOverride.Trim()))
            return Path.GetFullPath(envOverride.Trim());

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (dir.Length == 0)
                    continue;
                try
                {
                    string candidate = Path.Combine(dir, "adb.exe");
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
                catch (ArgumentException)
                {
                }
            }
        }

        foreach (string envVar in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            string? sdk = Environment.GetEnvironmentVariable(envVar);
            if (string.IsNullOrWhiteSpace(sdk))
                continue;
            try
            {
                string candidate = Path.Combine(sdk.Trim().Trim('"'), "platform-tools", "adb.exe");
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch (ArgumentException)
            {
            }
        }

        string managedCandidate = Path.Combine(AndroidSdkInstaller.ManagedSdkRoot, "platform-tools", "adb.exe");
        if (File.Exists(managedCandidate))
            return Path.GetFullPath(managedCandidate);

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string sdkCandidate = Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe");
            if (File.Exists(sdkCandidate))
                return sdkCandidate;
        }

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.ProgramFiles,
        })
        {
            string baseDir = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(baseDir))
                continue;
            foreach (string rel in new[] { Path.Combine("platform-tools", "adb.exe"), Path.Combine("Android", "android-sdk", "platform-tools", "adb.exe") })
            {
                string candidate = Path.Combine(baseDir, rel);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public string ResolveAdbPath()
    {
        if (_explicitPath is not null)
        {
            if (File.Exists(_explicitPath))
                return _explicitPath;
            throw CliError.NotFound("ERR_ADB_NOT_FOUND", $"adb.exe not found at '{_explicitPath}'");
        }

        string? found = FindAdbPath();
        if (found is not null)
            return found;

        if (!AndroidSdkInstaller.AutoDownloadDisabled)
        {
            try
            {
                return AndroidSdkInstaller.EnsureAdb(msg => Console.Error.WriteLine($"notice: {msg}"));
            }
            catch (Exception ex)
            {
                throw CliError.NotFound(
                    "ERR_ADB_NOT_FOUND",
                    $"adb.exe not found and automatic download failed: {ex.Message}",
                    "install Android platform-tools, set BEDD_ADB, or run 'BeDD.exe android vm setup'");
            }
        }

        throw CliError.NotFound(
            "ERR_ADB_NOT_FOUND",
            "adb.exe not found (auto-download disabled via BEDD_NO_AUTO_DOWNLOAD)",
            "install Android platform-tools or set BEDD_ADB");
    }

    public List<AdbDevice> ListDevices()
    {
        var (exit, stdout, stderr) = RunText(["devices", "-l"], 15000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_FAILED", $"adb devices failed (exit {exit}): {stderr.Trim()}");
        return ParseDevicesOutput(stdout);
    }

    public List<AdbForward> ListForwards()
    {
        var (exit, stdout, stderr) = RunText(["forward", "--list"], 10000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_FORWARD", $"adb forward --list failed (exit {exit}): {stderr.Trim()}");
        return ParseForwardsOutput(stdout);
    }

    public static List<AdbForward> ParseForwardsOutput(string output)
    {
        var forwards = new List<AdbForward>();
        foreach (string line in output.Split('\n'))
        {
            var parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && AdbForward.ParseTcpPort(parts[1]) is int local)
                forwards.Add(new AdbForward(parts[0], local, parts.Length == 3 ? parts[2] : ""));
        }
        return forwards;
    }

    public int Forward(string serial, int localPort, int remotePort)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (localPort < 0 || remotePort <= 0)
            throw new ArgumentOutOfRangeException(nameof(remotePort), "remotePort must be positive and localPort non-negative");

        var (exit, stdout, stderr) = RunText(["-s", serial, "forward", $"tcp:{localPort}", $"tcp:{remotePort}"], 15000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_FORWARD",
                $"adb forward failed for {serial} (tcp:{localPort} -> tcp:{remotePort}, exit {exit}): {stderr.Trim()}");

        string trimmed = stdout.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int chosen) && chosen > 0)
            return chosen;
        if (localPort > 0)
            return localPort;
        throw CliError.Failure("ERR_ADB_FORWARD", $"adb forward returned unexpected port output: '{trimmed}'");
    }

    public int ForwardLocalAbstract(string serial, string remoteSocketName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteSocketName);

        string remote = $"localabstract:{remoteSocketName}";
        var (exit, stdout, stderr) = RunText(["-s", serial, "forward", "tcp:0", remote], 15000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_FORWARD",
                $"adb forward failed for {serial} (tcp:0 -> {remote}, exit {exit}): {stderr.Trim()}");

        string trimmed = stdout.Trim();
        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535)
            return port;
        throw CliError.Failure("ERR_ADB_FORWARD", $"adb forward returned unexpected port output: '{trimmed}'");
    }

    public void RemoveForward(string serial, int localPort)
    {
        if (string.IsNullOrWhiteSpace(serial) || localPort <= 0)
            return;
        try
        {
            RunText(["-s", serial, "forward", "--remove", $"tcp:{localPort}"], 10000);
        }
        catch (Exception)
        {
            // Best effort during teardown.
        }
    }

    internal static bool IsUniqueForward(IEnumerable<AdbForward> forwards, AdbForward owned)
    {
        bool found = false;
        foreach (var entry in forwards)
        {
            if (entry.LocalPort != owned.LocalPort)
                continue;
            if (found || entry != owned)
                return false;
            found = true;
        }
        return found;
    }

    public bool RemoveForwardIfOwned(AdbForward owned)
    {
        ArgumentNullException.ThrowIfNull(owned);
        if (string.IsNullOrWhiteSpace(owned.Serial) || owned.LocalPort <= 0 || string.IsNullOrWhiteSpace(owned.Remote))
            return false;
        try
        {
            if (!IsUniqueForward(ListForwards(), owned))
                return false;
        }
        catch (Exception)
        {
            // Skip removal when current forward ownership cannot be verified.
            return false;
        }
        RemoveForward(owned.Serial, owned.LocalPort);
        return true;
    }

    public (int ExitCode, string Stdout, string Stderr) Shell(string serial, string args, int timeoutMs = 15000)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        return RunText(["-s", serial, "shell", args], timeoutMs);
    }

    public byte[] ExecOutBytes(string serial, string args, int timeoutMs = 30000)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        var (exit, bytes, stderr) = RunBytes(["-s", serial, "exec-out", args], timeoutMs);
        if (exit != 0)
            throw new InvalidOperationException($"adb exec-out failed (exit {exit}): {stderr.Trim()}");
        return bytes;
    }

    public (int Width, int Height) GetScreenSize(string serial)
    {
        var (exit, stdout, _) = Shell(serial, "wm size", 10000);
        if (exit != 0)
            return (0, 0);
        return ParseScreenSize(stdout);
    }

    public (int Width, int Height) TryGetDisplaySize(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        try
        {
            var (exit, stdout, _) = Shell(serial, "dumpsys window displays", 10000);
            if (exit == 0)
            {
                var (w, h) = ParseDisplaySizeFromDumpsys(stdout);
                if (w > 0 && h > 0)
                    return (w, h);
            }
        }
        catch (Exception)
        {
        }
        return GetScreenSize(serial);
    }

    public string Connect(string hostPort)
    {
        if (string.IsNullOrWhiteSpace(hostPort))
            throw new ArgumentException("hostPort is required", nameof(hostPort));
        string target = hostPort.Trim();
        var (exit, stdout, stderr) = RunText(["connect", target], 15000);
        string msg = FirstNonEmpty(stdout, stderr);
        if (exit != 0 ||
            stdout.Contains("failed to connect", StringComparison.OrdinalIgnoreCase) ||
            stdout.Contains("cannot connect", StringComparison.OrdinalIgnoreCase) ||
            stdout.Contains("unable to connect", StringComparison.OrdinalIgnoreCase))
        {
            throw CliError.Failure("ERR_ADB_CONNECT", $"adb connect {target} failed (exit {exit}): {msg}");
        }
        return stdout.Trim();
    }

    public string Pair(string hostPort, string code)
    {
        if (string.IsNullOrWhiteSpace(hostPort))
            throw new ArgumentException("hostPort is required", nameof(hostPort));
        if (string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("code is required", nameof(code));
        string target = hostPort.Trim();
        var (exit, stdout, stderr) = RunText(["pair", target, code.Trim()], 20000);
        string msg = FirstNonEmpty(stdout, stderr);
        if (exit != 0 || stdout.Contains("Failed:", StringComparison.OrdinalIgnoreCase))
            throw CliError.Failure("ERR_ADB_PAIR", $"adb pair {target} failed (exit {exit}): {msg}");
        return stdout.Trim();
    }

    public string Disconnect(string hostPort = "")
    {
        string target = (hostPort ?? "").Trim();
        string[] args = target.Length > 0 ? ["disconnect", target] : ["disconnect"];
        var (exit, stdout, stderr) = RunText(args, 15000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_DISCONNECT",
                target.Length > 0
                    ? $"adb disconnect {target} failed (exit {exit}): {FirstNonEmpty(stderr, stdout)}"
                    : $"adb disconnect failed (exit {exit}): {FirstNonEmpty(stderr, stdout)}");
        return stdout.Trim();
    }

    public void Push(string serial, string localPath, string remotePath)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(localPath))
            throw new ArgumentException("localPath is required", nameof(localPath));
        if (string.IsNullOrWhiteSpace(remotePath))
            throw new ArgumentException("remotePath is required", nameof(remotePath));
        if (!File.Exists(localPath) && !Directory.Exists(localPath))
            throw CliError.NotFound("ERR_FILE_NOT_FOUND", $"local path not found: '{localPath}'");

        var (exit, stdout, stderr) = RunText(["-s", serial, "push", localPath, remotePath], 60000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_PUSH", $"adb push failed for {serial} (exit {exit}): {FirstNonEmpty(stderr, stdout)}");
    }

    public void EmuKill(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        var (exit, stdout, stderr) = RunText(["-s", serial, "emu", "kill"], 15000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_EMU_KILL", $"adb emu kill failed for {serial} (exit {exit}): {FirstNonEmpty(stderr, stdout)}");
    }

    internal string GetEmuAvdName(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return "";
        try
        {
            var (exit, stdout, _) = RunText(["-s", serial, "emu", "avd", "name"], 5000);
            if (exit != 0)
                return "";
            foreach (string rawLine in stdout.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.Equals("OK", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (line.StartsWith("KO:", StringComparison.OrdinalIgnoreCase))
                    return "";
                return line;
            }
            return "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static readonly Regex PackageNameRegex = new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+\z", RegexOptions.CultureInvariant);
    private static readonly Regex PropKeyRegex = new(@"^[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant);

    internal static string QuotePosixSingle(string arg) =>
        "'" + arg.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    internal static bool IsValidPackageName(string? pkg) =>
        !string.IsNullOrEmpty(pkg) && PackageNameRegex.IsMatch(pkg);

    internal static bool IsValidPropKey(string? prop) =>
        !string.IsNullOrEmpty(prop) && PropKeyRegex.IsMatch(prop);

    public string GetProp(string serial, string prop)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(prop))
            throw new ArgumentException("prop is required", nameof(prop));
        string key = prop.Trim();
        if (!IsValidPropKey(key))
            throw new ArgumentException($"invalid Android property key '{prop}'", nameof(prop));
        var (exit, stdout, _) = Shell(serial, $"getprop {QuotePosixSingle(key)}", 10000);
        return exit == 0 ? stdout.Trim() : "";
    }

    public bool HasPackage(string serial, string packageName)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(packageName))
            throw new ArgumentException("packageName is required", nameof(packageName));
        string pkg = packageName.Trim();
        if (!IsValidPackageName(pkg))
            throw new ArgumentException($"invalid Android package name '{packageName}'", nameof(packageName));
        var (exit, stdout, _) = Shell(serial, $"pm path {QuotePosixSingle(pkg)}", 10000);
        return exit == 0 && stdout.Contains("package:", StringComparison.Ordinal);
    }

    public void StartApp(string serial, string packageName)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(packageName))
            throw new ArgumentException("packageName is required", nameof(packageName));
        string pkg = packageName.Trim();
        if (!IsValidPackageName(pkg))
            throw new ArgumentException($"invalid Android package name '{packageName}'", nameof(packageName));
        var (exit, stdout, stderr) = Shell(serial, $"monkey -p {QuotePosixSingle(pkg)} -c android.intent.category.LAUNCHER 1", 15000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_START_APP", $"failed to start '{pkg}' on {serial} (exit {exit}): {FirstNonEmpty(stderr, stdout)}");
    }

    public void ForceStopApp(string serial, string packageName)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(packageName))
            throw new ArgumentException("packageName is required", nameof(packageName));
        string pkg = packageName.Trim();
        if (!IsValidPackageName(pkg))
            throw new ArgumentException($"invalid Android package name '{packageName}'", nameof(packageName));
        var (exit, stdout, stderr) = Shell(serial, $"am force-stop {QuotePosixSingle(pkg)}", 15000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_STOP_APP", $"failed to force-stop '{pkg}' on {serial} (exit {exit}): {FirstNonEmpty(stderr, stdout)}");
    }

    public string DumpLogcat(string serial, string tag, int maxLines = 200)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(tag))
            throw new ArgumentException("tag is required", nameof(tag));
        return DumpLogcatTags(serial, maxLines, tag.Trim());
    }

    private string DumpLogcatTags(string serial, int maxLines, params string[] tags)
    {
        // Do NOT pass `-t <n>` before `-s <tag>:I`: Android logcat applies `-t` to the unfiltered
        // global buffer, which drops older low-volume tag lines when system logs are noisy.
        var args = new List<string>(5 + tags.Length) { "-s", serial, "logcat", "-d", "-s" };
        foreach (string t in tags)
        {
            if (!string.IsNullOrWhiteSpace(t))
                args.Add($"{t.Trim()}:I");
        }
        var (exit, stdout, _) = RunText(args, 15000);
        if (exit != 0)
            return "";
        int limit = Math.Max(1, maxLines);
        string[] lines = stdout.Split('\n');
        return lines.Length <= limit ? stdout : string.Join('\n', lines[^limit..]);
    }

    public NativeModEndpoint? DiscoverNativeEndpoint(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));

        try
        {
            string logcat = DumpLogcatTags(serial, 200, "BeDD", "BeDDAndroid");
            var fromLogcat = ParseLogcatEndpoint(logcat, pid => IsRemotePidAlive(serial, pid));
            if (fromLogcat is not null)
                return fromLogcat;
        }
        catch (Exception)
        {
            // Fall through to run-file discovery.
        }

        const string runFileScanCmd =
            "for p in /sdcard/Android/media/org.levimc.launcher/bedd_run.json " +
            "/data/local/tmp/bedd_run.json " +
            "/sdcard/Android/media/org.levimc.launcher/minecraft/*/mods/*/data/bedd_run.json; " +
            "do if [ -f \"$p\" ]; then printf '===BEDD_RUN:%s===\\n' \"$p\" && cat \"$p\" 2>/dev/null && printf '\\n'; fi; done; true";

        try
        {
            var (exit, stdout, _) = Shell(serial, runFileScanCmd, 10000);
            if (exit != 0 || string.IsNullOrWhiteSpace(stdout))
                return null;

            var candidates = new List<(NativeModEndpoint Endpoint, DateTimeOffset StartedAt, int Order)>();
            string? currentPath = null;
            var jsonBuf = new StringBuilder();

            void FlushCandidate()
            {
                if (currentPath is null || jsonBuf.Length == 0)
                    return;
                var (ep, startedAt) = ParseRunFileEndpointWithTimestamp(jsonBuf.ToString(), currentPath);
                if (ep is not null)
                    candidates.Add((ep, startedAt, candidates.Count));
            }

            foreach (string rawLine in stdout.Split('\n'))
            {
                string trimmed = rawLine.TrimEnd('\r');
                if (trimmed.StartsWith("===BEDD_RUN:", StringComparison.Ordinal) &&
                    trimmed.EndsWith("===", StringComparison.Ordinal) &&
                    trimmed.Length > "===BEDD_RUN:===".Length)
                {
                    FlushCandidate();
                    currentPath = trimmed["===BEDD_RUN:".Length..^3];
                    jsonBuf.Clear();
                }
                else if (currentPath is not null)
                {
                    jsonBuf.AppendLine(trimmed);
                }
            }
            FlushCandidate();

            if (candidates.Count == 0)
                return null;

            candidates.Sort(static (a, b) =>
            {
                int cmp = b.StartedAt.CompareTo(a.StartedAt);
                if (cmp != 0)
                    return cmp;
                cmp = (b.Endpoint.Pid > 0).CompareTo(a.Endpoint.Pid > 0);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });

            var pidAliveCache = new Dictionary<int, bool>();
            foreach (var (ep, _, _) in candidates)
            {
                if (ep.Pid <= 0)
                    return ep;
                if (!pidAliveCache.TryGetValue(ep.Pid, out bool alive))
                {
                    alive = IsRemotePidAlive(serial, ep.Pid);
                    pidAliveCache[ep.Pid] = alive;
                }
                if (alive)
                    return ep;
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    internal static NativeModEndpoint? ParseLogcatEndpoint(string logcatOutput, Func<int, bool>? isPidAlive = null)
    {
        if (string.IsNullOrWhiteSpace(logcatOutput))
            return null;

        string[] lines = logcatOutput.Split('\n');
        var closedPids = new HashSet<int>();
        bool closedWithoutPid = false;

        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string line = lines[i].Trim();
            if (line.Length == 0)
                continue;

            int closedIdx = line.IndexOf("BEDD_ENDPOINT_CLOSED", StringComparison.Ordinal);
            if (closedIdx >= 0)
            {
                int closedPid = TryExtractPidFromClosedLine(line[closedIdx..], line);
                if (closedPid > 0)
                    closedPids.Add(closedPid);
                else
                    closedWithoutPid = true;
                continue;
            }

            int epIdx = line.IndexOf("BEDD_ENDPOINT", StringComparison.Ordinal);
            if (epIdx < 0)
                continue;

            string tail = line[(epIdx + "BEDD_ENDPOINT".Length)..];
            int brace = tail.IndexOf('{');
            if (brace < 0)
                continue;

            var parsed = ParseRunFileEndpoint(tail[brace..], "logcat");
            if (parsed is null)
                continue;

            int pid = parsed.Pid > 0 ? parsed.Pid : TryExtractLogcatHeaderPid(line);
            if (pid > 0 && pid != parsed.Pid)
                parsed = parsed with { Pid = pid };

            if (pid > 0)
            {
                if (closedPids.Contains(pid))
                    continue;
                if (isPidAlive is not null && !isPidAlive(pid))
                {
                    closedPids.Add(pid);
                    continue;
                }
            }
            else if (closedWithoutPid)
            {
                continue;
            }

            return parsed;
        }

        return null;
    }

    internal static NativeModEndpoint? ParseRunFileEndpoint(string json, string source) =>
        ParseRunFileEndpointWithTimestamp(json, source).Endpoint;

    private static (NativeModEndpoint? Endpoint, DateTimeOffset StartedAt) ParseRunFileEndpointWithTimestamp(string json, string source)
    {
        if (string.IsNullOrWhiteSpace(json))
            return (null, DateTimeOffset.MinValue);

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return (null, DateTimeOffset.MinValue);
        }
        if (obj is null)
            return (null, DateTimeOffset.MinValue);

        int port = TryGetInt(obj, "port");
        if (port <= 0)
        {
            string? url = (string?)obj["url"];
            if (!string.IsNullOrWhiteSpace(url) &&
                Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
                uri.Port is > 0 and <= 65535)
            {
                port = uri.Port;
            }
        }
        if (port is <= 0 or > 65535)
            return (null, DateTimeOffset.MinValue);

        string token = ((string?)obj["token"] ?? "").Trim();
        int pid = Math.Max(0, TryGetInt(obj, "pid"));
        string runtime = ((string?)obj["runtime"] ?? "").Trim();
        DateTimeOffset startedAt = DateTimeOffset.MinValue;
        string? startedAtRaw = (string?)obj["startedAt"];
        if (!string.IsNullOrWhiteSpace(startedAtRaw) &&
            DateTimeOffset.TryParse(startedAtRaw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTs))
        {
            startedAt = parsedTs;
        }
        return (new NativeModEndpoint(port, token, pid, source, runtime), startedAt);
    }

    private bool IsRemotePidAlive(string serial, int pid)
    {
        if (pid <= 0)
            return true;
        try
        {
            var (exit, stdout, _) = Shell(
                serial,
                $"if kill -0 {pid} 2>/dev/null || [ -e /proc/{pid}/cmdline ]; then echo ALIVE; else k=$(kill -0 {pid} 2>&1); case \"$k\" in *permitted*|*EPERM*) echo ALIVE;; *) ps -p {pid} -o pid= 2>/dev/null | grep -q {pid} && echo ALIVE || echo DEAD;; esac; fi",
                5000);
            return exit == 0 && stdout.Contains("ALIVE", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int TryExtractPidFromClosedLine(string markerTail, string fullLine)
    {
        int brace = markerTail.IndexOf('{');
        if (brace >= 0)
        {
            try
            {
                if (JsonNode.Parse(markerTail[brace..]) is JsonObject obj)
                {
                    int jsonPid = TryGetInt(obj, "pid");
                    if (jsonPid > 0)
                        return jsonPid;
                }
            }
            catch (JsonException)
            {
            }
        }

        var m = Regex.Match(markerTail, @"\bpid\s*=\s*(\d+)\b", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int kvPid) && kvPid > 0)
            return kvPid;

        return TryExtractLogcatHeaderPid(fullLine);
    }

    private static int TryExtractLogcatHeaderPid(string line)
    {
        // threadtime: "12-03 06:00:00.123  4567  4589 I BeDD    : ..."
        var m = Regex.Match(line, @"^\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}\.\d+\s+(\d+)\s+\d+\s+[VDIWEFA]\s+");
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 0)
            return pid;

        // brief / time: "I/BeDD( 4567): ..."
        m = Regex.Match(line, @"\b[VDIWEFA]/[^:(]+\(\s*(\d+)\s*\):");
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid) && pid > 0)
            return pid;

        // process: "I( 4567) ..."
        m = Regex.Match(line, @"^[VDIWEFA]\(\s*(\d+)\s*\)");
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid) && pid > 0)
            return pid;

        return 0;
    }

    private static int TryGetInt(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue v)
        {
            if (v.TryGetValue(out int i))
                return i;
            if (v.TryGetValue(out long l) && l is >= int.MinValue and <= int.MaxValue)
                return (int)l;
            if (v.TryGetValue(out string? s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                return parsed;
        }
        return 0;
    }

    private static string FirstNonEmpty(string a, string b)
    {
        string ta = a.Trim();
        return ta.Length > 0 ? ta : b.Trim();
    }

    public static List<AdbDevice> ParseDevicesOutput(string output)
    {
        var result = new List<AdbDevice>();
        if (string.IsNullOrEmpty(output))
            return result;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 ||
                line.StartsWith('*') ||
                line.StartsWith("List of devices attached", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            string serial = parts[0];
            string state = parts[1];
            string model = "";
            string product = "";
            string device = "";

            for (int i = 2; i < parts.Length; i++)
            {
                int colon = parts[i].IndexOf(':');
                if (colon <= 0 || colon == parts[i].Length - 1)
                    continue;
                string key = parts[i][..colon];
                string val = parts[i][(colon + 1)..];
                if (key.Equals("model", StringComparison.OrdinalIgnoreCase))
                    model = val;
                else if (key.Equals("product", StringComparison.OrdinalIgnoreCase))
                    product = val;
                else if (key.Equals("device", StringComparison.OrdinalIgnoreCase))
                    device = val;
            }

            result.Add(new AdbDevice(serial, state, model, product, device));
        }

        return result;
    }

    public static (int Width, int Height) ParseScreenSize(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return (0, 0);

        (int Width, int Height)? overrideSize = null;
        (int Width, int Height)? physicalSize = null;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            var m = Regex.Match(line, @"^(Override|Physical)\s+size:\s*(\d+)\s*x\s*(\d+)", RegexOptions.IgnoreCase);
            if (!m.Success)
                continue;
            if (!int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ||
                !int.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
            {
                continue;
            }
            if (m.Groups[1].Value.Equals("Override", StringComparison.OrdinalIgnoreCase))
                overrideSize = (w, h);
            else
                physicalSize = (w, h);
        }

        return overrideSize ?? physicalSize ?? (0, 0);
    }

    private static readonly Regex DisplayBlockHeaderRegex =
        new(@"(?m)^[ \t]*Display(?::\s*mDisplayId=|\s+#)(\d+)\b", RegexOptions.CultureInvariant);
    private static readonly Regex DumpsysCurSizeRegex =
        new(@"\bcur=(\d+)x(\d+)\b", RegexOptions.CultureInvariant);
    private static readonly Regex DumpsysDisplayFramesRegex =
        new(@"\bDisplayFrames\s+w=(\d+)\s+h=(\d+)\b", RegexOptions.CultureInvariant);

    public static (int Width, int Height) ParseDisplaySizeFromDumpsys(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return (0, 0);

        var headers = DisplayBlockHeaderRegex.Matches(output);
        if (headers.Count > 0)
        {
            bool hasPrimaryBlock = false;
            for (int i = 0; i < headers.Count; i++)
            {
                if (!int.TryParse(headers[i].Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int displayId) ||
                    displayId != 0)
                {
                    continue;
                }
                hasPrimaryBlock = true;
                int start = headers[i].Index;
                int end = i + 1 < headers.Count ? headers[i + 1].Index : output.Length;
                var size = ParseDisplaySizeFromDumpsysBlock(output[start..end]);
                if (size.Width > 0 && size.Height > 0)
                    return size;
            }

            if (hasPrimaryBlock)
                return (0, 0);

            for (int i = 0; i < headers.Count; i++)
            {
                int start = headers[i].Index;
                int end = i + 1 < headers.Count ? headers[i + 1].Index : output.Length;
                var size = ParseDisplaySizeFromDumpsysBlock(output[start..end]);
                if (size.Width > 0 && size.Height > 0)
                    return size;
            }

            return (0, 0);
        }

        return ParseDisplaySizeFromDumpsysBlock(output);
    }

    private static (int Width, int Height) ParseDisplaySizeFromDumpsysBlock(string block)
    {
        foreach (Match m in DumpsysCurSizeRegex.Matches(block))
        {
            if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
                int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                w > 0 && h > 0)
            {
                return (w, h);
            }
        }

        foreach (Match m in DumpsysDisplayFramesRegex.Matches(block))
        {
            if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
                int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                w > 0 && h > 0)
            {
                return (w, h);
            }
        }

        return (0, 0);
    }

    // Escapes text for `adb shell input text <arg>`: spaces become %s and POSIX sh metacharacters are backslash-escaped.
    public static string EscapeInputText(string text)
    {
        var sb = new StringBuilder(text.Length * 2);
        foreach (char c in text)
        {
            if (c == ' ')
            {
                sb.Append("%s");
            }
            else if (c is '\\' or '"' or '\'' or '$' or '`' or '&' or '|' or ';' or '(' or ')' or '<' or '>' or '*' or '?' or '[' or ']' or '~' or '#' or '!' or '{' or '}' or '%')
            {
                sb.Append('\\').Append(c);
            }
            else if (c is '\r' or '\n')
            {
                continue;
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public IAndroidInputSession? OpenInputSession(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        return new AdbInputSession(ResolveAdbPath(), serial);
    }

    private (int ExitCode, string Stdout, string Stderr) RunText(IReadOnlyList<string> args, int timeoutMs)
    {
        string adb = ResolveAdbPath();
        var psi = new ProcessStartInfo(adb)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start '{adb}'");
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();

        if (!p.WaitForExit(timeoutMs))
        {
            TryKill(p);
            ObserveQuietly(stdoutTask, stderrTask);
            throw new TimeoutException($"adb timed out after {timeoutMs} ms");
        }
        p.WaitForExit();
        return (p.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    private (int ExitCode, byte[] Stdout, string Stderr) RunBytes(IReadOnlyList<string> args, int timeoutMs)
    {
        string adb = ResolveAdbPath();
        var psi = new ProcessStartInfo(adb)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start '{adb}'");
        using var ms = new MemoryStream();
        var stdoutTask = p.StandardOutput.BaseStream.CopyToAsync(ms);
        var stderrTask = p.StandardError.ReadToEndAsync();

        if (!p.WaitForExit(timeoutMs))
        {
            TryKill(p);
            ObserveQuietly(stdoutTask, stderrTask);
            throw new TimeoutException($"adb timed out after {timeoutMs} ms");
        }
        Task.WaitAll(stdoutTask, stderrTask);
        p.WaitForExit();
        return (p.ExitCode, ms.ToArray(), stderrTask.GetAwaiter().GetResult());
    }

    private static void TryKill(Process p)
    {
        try
        {
            p.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }
    }

    private static void ObserveQuietly(params Task[] tasks)
    {
        foreach (var t in tasks)
        {
            _ = t.ContinueWith(static x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}

// Persistent `adb -s <serial> shell` session for low-latency, synchronized Android input injection.
public sealed class AdbInputSession : IAndroidInputSession
{
    private const string ProbePrefix = "__BEDD_PROBE__:";
    private readonly string _adbPath;
    private readonly string _serial;
    private readonly object _ioLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private Process? _proc;
    private Process? _activeProc;
    private StreamWriter? _stdin;
    private BlockingCollection<string?>? _stdoutLines;
    private long _seq;
    private int _disposed;
    private bool _supportsMotionEvent;
    private bool _supportsMouseScroll;

    public AdbInputSession(string adbPath, string serial)
    {
        if (string.IsNullOrWhiteSpace(adbPath))
            throw new ArgumentException("adbPath is required", nameof(adbPath));
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));

        _adbPath = adbPath;
        _serial = serial;

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) == 0)
                EnsureStartedLocked(5000);
        }
    }

    public bool SupportsMotionEvent => Volatile.Read(ref _supportsMotionEvent);

    public bool SupportsMouseScroll => Volatile.Read(ref _supportsMouseScroll);

    public bool TryExecute(string command, int timeoutMs = 2500)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        string sanitized = command
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        if (sanitized.Length == 0)
            return false;

        int effectiveTimeout = Math.Max(100, timeoutMs);

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool hadExisting = _proc is not null && !IsProcessExited(_proc);
                if (!EnsureStartedLocked(Math.Max(effectiveTimeout, 3000)))
                    return false;

                long seq = ++_seq;
                string markerPrefix = $"__BEDD_INP_{seq}__:";
                try
                {
                    _stdin!.Write($"{sanitized}\nprintf '__BEDD_INP_%d__:%d\\n' {seq} $?\n");
                    if (TryReadMarkerLocked(markerPrefix, effectiveTimeout, out string payload))
                    {
                        return int.TryParse(payload.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int exitCode)
                            && exitCode == 0;
                    }
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception)
                {
                }

                TearDownLocked();
                if (!hadExisting || Volatile.Read(ref _disposed) != 0)
                    return false;
            }

            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        Process? active = Volatile.Read(ref _activeProc);
        if (active is not null)
            TryKill(active);

        lock (_ioLock)
        {
            TearDownLocked();
            _disposeCts.Dispose();
        }
    }

    private bool EnsureStartedLocked(int probeTimeoutMs)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        if (_proc is not null && _stdin is not null && _stdoutLines is not null && !IsProcessExited(_proc))
            return true;

        TearDownLocked();

        var psi = new ProcessStartInfo(_adbPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(_serial);
        psi.ArgumentList.Add("shell");

        Process? proc = null;
        StreamWriter? stdin = null;
        BlockingCollection<string?>? lines = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
                return false;

            lines = new BlockingCollection<string?>();
            var capturedLines = lines;
            proc.OutputDataReceived += (_, e) =>
            {
                try
                {
                    if (e.Data is null)
                        capturedLines.CompleteAdding();
                    else
                        capturedLines.Add(e.Data);
                }
                catch (Exception)
                {
                }
            };
            proc.ErrorDataReceived += static (_, _) => { };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false))
            {
                NewLine = "\n",
                AutoFlush = true,
            };

            _proc = proc;
            Volatile.Write(ref _activeProc, proc);
            _stdin = stdin;
            _stdoutLines = lines;

            stdin.Write(
                "h=$(cmd input help 2>&1)\n" +
                "case \"$h\" in *motionevent*) me=1;; *) me=0;; esac\n" +
                "case \"$h\" in *--axis*) sc=1;; *) sc=0;; esac\n" +
                "printf '__BEDD_PROBE__:%s:%s\\n' \"$me\" \"$sc\"\n");

            if (!TryReadMarkerLocked(ProbePrefix, probeTimeoutMs, out string probePayload))
            {
                TearDownLocked();
                return false;
            }

            string[] parts = probePayload.Trim().Split(':');
            if (parts.Length >= 2)
            {
                Volatile.Write(ref _supportsMotionEvent, parts[0] == "1");
                Volatile.Write(ref _supportsMouseScroll, parts[1] == "1");
            }
            return true;
        }
        catch (Exception)
        {
            if (_proc is null)
            {
                if (proc is not null)
                    TryKill(proc);
                try { stdin?.Dispose(); } catch (Exception) { }
                try { proc?.Dispose(); } catch (Exception) { }
                try { lines?.Dispose(); } catch (Exception) { }
            }
            else
            {
                TearDownLocked();
            }
            return false;
        }
    }

    private bool TryReadMarkerLocked(string prefix, int timeoutMs, out string payload)
    {
        payload = "";
        var lines = _stdoutLines;
        if (lines is null)
            return false;

        long deadline = Environment.TickCount64 + Math.Max(1, timeoutMs);
        var ct = _disposeCts.Token;

        while (true)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            long remainingLong = deadline - Environment.TickCount64;
            if (remainingLong <= 0)
                return false;

            int remaining = (int)Math.Min(remainingLong, int.MaxValue);
            string? line;
            try
            {
                if (!lines.TryTake(out line, remaining, ct))
                    return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            if (line is null)
                return false;

            string trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                payload = trimmed[prefix.Length..];
                return true;
            }
        }
    }

    private void TearDownLocked()
    {
        var stdin = _stdin;
        _stdin = null;

        var proc = _proc;
        _proc = null;
        Volatile.Write(ref _activeProc, null);

        var lines = _stdoutLines;
        _stdoutLines = null;

        if (proc is not null)
            TryKill(proc);

        try { stdin?.Dispose(); } catch (Exception) { }

        if (proc is not null)
        {
            try { proc.WaitForExit(200); } catch (Exception) { }
            try { proc.Dispose(); } catch (Exception) { }
        }

        if (lines is not null)
        {
            try { lines.CompleteAdding(); } catch (Exception) { }
            try { lines.Dispose(); } catch (Exception) { }
        }
    }

    private static bool IsProcessExited(Process p)
    {
        try
        {
            return p.HasExited;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static void TryKill(Process p)
    {
        try
        {
            p.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }
    }
}
