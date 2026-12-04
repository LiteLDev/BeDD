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

public sealed record AdbDevice(string Serial, string State, string Model, string Product, string Device)
{
    public bool IsEmulator => Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase);
    public string Transport => IsEmulator ? "emulator" : (Serial.Contains(':') ? "tcpip" : "usb");
    public string TargetMode => IsEmulator ? "vm" : "device";
}

public interface IAdbClient
{
    List<AdbDevice> ListDevices();
    int Forward(string serial, int localPort, int remotePort);
    void RemoveForward(string serial, int localPort);
    (int ExitCode, string Stdout, string Stderr) Shell(string serial, string args, int timeoutMs = 15000);
    byte[] ExecOutBytes(string serial, string args, int timeoutMs = 30000);
    (int Width, int Height) GetScreenSize(string serial);

    string Connect(string hostPort) => throw new NotSupportedException("Connect is not implemented");
    string Pair(string hostPort, string code) => throw new NotSupportedException("Pair is not implemented");
    string Disconnect(string hostPort = "") => throw new NotSupportedException("Disconnect is not implemented");
    void Push(string serial, string localPath, string remotePath) => throw new NotSupportedException("Push is not implemented");
    void EmuKill(string serial) => throw new NotSupportedException("EmuKill is not implemented");

    string GetProp(string serial, string prop)
    {
        var (exit, stdout, _) = Shell(serial, $"getprop {prop}", 10000);
        return exit == 0 ? stdout.Trim() : "";
    }

    bool HasPackage(string serial, string packageName)
    {
        var (exit, stdout, _) = Shell(serial, $"pm path {packageName}", 10000);
        return exit == 0 && stdout.Contains("package:", StringComparison.Ordinal);
    }

    void StartApp(string serial, string packageName)
    {
        var (exit, _, stderr) = Shell(serial, $"monkey -p {packageName} -c android.intent.category.LAUNCHER 1", 15000);
        if (exit != 0)
            throw new InvalidOperationException($"failed to start '{packageName}': {stderr.Trim()}");
    }

    void ForceStopApp(string serial, string packageName)
    {
        var (exit, _, stderr) = Shell(serial, $"am force-stop {packageName}", 15000);
        if (exit != 0)
            throw new InvalidOperationException($"failed to force-stop '{packageName}': {stderr.Trim()}");
    }

    string DumpLogcat(string serial, string tag, int maxLines = 200) => "";
    NativeModEndpoint? DiscoverNativeEndpoint(string serial) => null;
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

    public string GetProp(string serial, string prop)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(prop))
            throw new ArgumentException("prop is required", nameof(prop));
        var (exit, stdout, _) = Shell(serial, $"getprop {prop.Trim()}", 10000);
        return exit == 0 ? stdout.Trim() : "";
    }

    public bool HasPackage(string serial, string packageName)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(packageName))
            throw new ArgumentException("packageName is required", nameof(packageName));
        var (exit, stdout, _) = Shell(serial, $"pm path {packageName.Trim()}", 10000);
        return exit == 0 && stdout.Contains("package:", StringComparison.Ordinal);
    }

    public void StartApp(string serial, string packageName)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(packageName))
            throw new ArgumentException("packageName is required", nameof(packageName));
        string pkg = packageName.Trim();
        var (exit, stdout, stderr) = Shell(serial, $"monkey -p {pkg} -c android.intent.category.LAUNCHER 1", 15000);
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
        var (exit, stdout, stderr) = Shell(serial, $"am force-stop {pkg}", 15000);
        if (exit != 0)
            throw CliError.Failure("ERR_ADB_STOP_APP", $"failed to force-stop '{pkg}' on {serial} (exit {exit}): {FirstNonEmpty(stderr, stdout)}");
    }

    public string DumpLogcat(string serial, string tag, int maxLines = 200)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("serial is required", nameof(serial));
        if (string.IsNullOrWhiteSpace(tag))
            throw new ArgumentException("tag is required", nameof(tag));
        // Do NOT pass `-t <n>` before `-s <tag>:I`: Android logcat applies `-t` to the unfiltered
        // global buffer, which drops older low-volume tag lines when system logs are noisy.
        var (exit, stdout, _) = RunText(
            ["-s", serial, "logcat", "-d", "-s", $"{tag.Trim()}:I"],
            15000);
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
            string logcat = DumpLogcat(serial, "BeDD", 200);
            var fromLogcat = ParseLogcatEndpoint(logcat, pid => IsRemotePidAlive(serial, pid));
            if (fromLogcat is not null)
                return fromLogcat;
        }
        catch (Exception)
        {
            // Fall through to run-file discovery.
        }

        string[] runFiles =
        [
            "/sdcard/Android/media/org.levimc.launcher/bedd_run.json",
            "/data/local/tmp/bedd_run.json",
        ];
        foreach (string path in runFiles)
        {
            try
            {
                var (exit, stdout, _) = Shell(serial, $"cat {path} 2>/dev/null", 10000);
                if (exit != 0 || string.IsNullOrWhiteSpace(stdout))
                    continue;
                var ep = ParseRunFileEndpoint(stdout, path);
                if (ep is not null && (ep.Pid <= 0 || IsRemotePidAlive(serial, ep.Pid)))
                    return ep;
            }
            catch (Exception)
            {
            }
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

    internal static NativeModEndpoint? ParseRunFileEndpoint(string json, string source)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        if (obj is null)
            return null;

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
            return null;

        string token = ((string?)obj["token"] ?? "").Trim();
        int pid = Math.Max(0, TryGetInt(obj, "pid"));
        string runtime = ((string?)obj["runtime"] ?? "").Trim();
        return new NativeModEndpoint(port, token, pid, source, runtime);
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
