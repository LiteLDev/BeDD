using System.Diagnostics;
using System.Globalization;
using BeDD.Cli;

namespace BeDD.Core;

public sealed record AndroidAuthStatus(
    string Serial,
    bool HasGoogleAccount,
    int GoogleAccountCount,
    bool HasPlayStore,
    bool HasLeviLauncher,
    bool HasInstalledMinecraft,
    IReadOnlyList<string> LeviVersions);

public sealed record AndroidAuthOptions(
    string Serial,
    string AvdName = "",
    int TimeoutSeconds = 300,
    int PollIntervalMs = 2000,
    bool Interactive = true,
    bool PreferPlayStore = true);

public sealed record AndroidAuthResult(
    string Serial,
    string AvdName,
    bool Authenticated,
    bool AlreadyAuthenticated,
    bool WindowWasRevealed,
    int GoogleAccountCount,
    string Summary);

// Detects signed-in Google accounts (without leaking email addresses), drives interactive
// emulator reveal -> Google sign-in -> re-cloak, and launches LeviLauncher instances directly.
public static class AndroidGoogleAuth
{
    public const string PlayStorePackage = "com.android.vending";
    public const string LeviLauncherPackage = "org.levimc.launcher";
    public const string MinecraftPackage = "com.mojang.minecraftpe";
    public const string LaunchInstanceAction = "org.levimc.launcher.action.LAUNCH_INSTANCE_SHORTCUT";
    public const string ExtraInstanceType = "org.levimc.launcher.extra.SHORTCUT_INSTANCE_TYPE";
    public const string ExtraInstanceKey = "org.levimc.launcher.extra.SHORTCUT_INSTANCE_KEY";
    public const string InstanceTypeCustom = "custom";
    public const string InstanceTypeInstalled = "installed";

    public static int ParseGoogleAccountCount(string? dumpsysAccountOutput)
    {
        if (string.IsNullOrWhiteSpace(dumpsysAccountOutput))
            return 0;

        int count = 0;
        foreach (string rawLine in dumpsysAccountOutput.Split('\n'))
        {
            if (MatchesGoogleAccountLine(rawLine.AsSpan()))
                count++;
        }
        return count;
    }

    public static AndroidAuthStatus CheckStatus(IAdbClient adb, string serial)
    {
        ArgumentNullException.ThrowIfNull(adb);

        var (exit, stdout, _) = adb.Shell(serial, "dumpsys account", 15000);
        int googleCount = (exit == 0 || !string.IsNullOrWhiteSpace(stdout))
            ? ParseGoogleAccountCount(stdout)
            : 0;

        bool hasPlayStore = adb.HasPackage(serial, PlayStorePackage);
        bool hasLeviLauncher = adb.HasPackage(serial, LeviLauncherPackage);
        bool hasInstalledMinecraft = adb.HasPackage(serial, MinecraftPackage);
        IReadOnlyList<string> leviVersions = AndroidModDeploy.ListInstalledVersions(adb, serial);

        return new AndroidAuthStatus(
            serial,
            HasGoogleAccount: googleCount > 0,
            GoogleAccountCount: googleCount,
            HasPlayStore: hasPlayStore,
            HasLeviLauncher: hasLeviLauncher,
            HasInstalledMinecraft: hasInstalledMinecraft,
            LeviVersions: leviVersions);
    }

    public static bool ShouldGateLaunch(AndroidAuthStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return !status.HasGoogleAccount;
    }

    public static void OpenGoogleSignIn(IAdbClient adb, string serial, bool preferPlayStore = true)
    {
        ArgumentNullException.ThrowIfNull(adb);

        if (preferPlayStore && adb.HasPackage(serial, PlayStorePackage))
        {
            var (exit, _, _) = adb.Shell(
                serial,
                $"monkey -p {PlayStorePackage} -c android.intent.category.LAUNCHER 1",
                15000);
            if (exit == 0)
                return;
        }

        var (addExit, addOut, addErr) = adb.Shell(
            serial,
            "am start -a android.settings.ADD_ACCOUNT_SETTINGS",
            15000);
        if (addExit != 0)
        {
            string detail = !string.IsNullOrWhiteSpace(addErr) ? addErr.Trim() : addOut.Trim();
            throw CliError.Failure(
                "ERR_APP_START",
                $"failed to open Google sign-in on {serial} (exit {addExit}): {detail}");
        }
    }

    public static AndroidAuthResult EnsureAuthenticated(
        IAdbClient adb,
        AndroidAuthOptions options,
        IEmulatorWindowController? windowController = null,
        Action<string>? notice = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(adb);
        ArgumentNullException.ThrowIfNull(options);

        AndroidAuthStatus initial = CheckStatus(adb, options.Serial);
        if (initial.HasGoogleAccount)
        {
            return new AndroidAuthResult(
                options.Serial,
                options.AvdName,
                Authenticated: true,
                AlreadyAuthenticated: true,
                WindowWasRevealed: false,
                initial.GoogleAccountCount,
                "Google account already signed in");
        }

        if (!options.Interactive)
        {
            return new AndroidAuthResult(
                options.Serial,
                options.AvdName,
                Authenticated: false,
                AlreadyAuthenticated: false,
                WindowWasRevealed: false,
                0,
                "no Google account signed in (non-interactive check)");
        }

        IEmulatorWindowController ctrl = windowController ??
            (OperatingSystem.IsWindows() ? new Win32EmulatorWindowController() : NullEmulatorWindowController.Instance);

        bool isEmulator = options.Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase);
        nint hwnd = isEmulator ? ctrl.FindWindow(options.Serial, options.AvdName) : 0;
        if (isEmulator && hwnd == 0)
        {
            return new AndroidAuthResult(
                options.Serial,
                options.AvdName,
                Authenticated: false,
                AlreadyAuthenticated: false,
                WindowWasRevealed: false,
                0,
                "no emulator GUI window found (VM appears to be running in --headless mode)");
        }

        bool revealed = false;
        try
        {
            if (hwnd != 0)
            {
                revealed = ctrl.Reveal(hwnd);
                notice?.Invoke($"revealed emulator window for '{options.Serial}' — please sign in to your Google account");
            }
            else
            {
                notice?.Invoke($"opening Google sign-in on device '{options.Serial}' — please complete sign-in on the device");
            }

            OpenGoogleSignIn(adb, options.Serial, options.PreferPlayStore);

            int pollMs = Math.Clamp(options.PollIntervalMs, 10, 10000);
            int timeoutSec = Math.Max(1, options.TimeoutSeconds);
            long deadline = Stopwatch.GetTimestamp() + (long)(timeoutSec * (double)Stopwatch.Frequency);

            while (!cancel.IsCancellationRequested)
            {
                if (cancel.WaitHandle.WaitOne(pollMs))
                    break;

                AndroidAuthStatus st = CheckStatus(adb, options.Serial);
                if (st.HasGoogleAccount)
                {
                    notice?.Invoke("Google account sign-in detected; resuming hidden preview mode");
                    return new AndroidAuthResult(
                        options.Serial,
                        options.AvdName,
                        Authenticated: true,
                        AlreadyAuthenticated: false,
                        WindowWasRevealed: revealed,
                        st.GoogleAccountCount,
                        "Google account signed in");
                }

                if (Stopwatch.GetTimestamp() >= deadline)
                    break;
            }

            return new AndroidAuthResult(
                options.Serial,
                options.AvdName,
                Authenticated: false,
                AlreadyAuthenticated: false,
                WindowWasRevealed: revealed,
                0,
                cancel.IsCancellationRequested
                    ? "Google sign-in cancelled"
                    : $"timed out after {timeoutSec}s waiting for Google sign-in");
        }
        finally
        {
            if (revealed && hwnd != 0)
                ctrl.Cloak(hwnd);
        }
    }

    public static (string LaunchKind, string TargetKey) LaunchLeviInstance(
        IAdbClient adb,
        string serial,
        string? preferredVersion = null,
        Action<string>? notice = null)
    {
        ArgumentNullException.ThrowIfNull(adb);

        List<string> versions = AndroidModDeploy.ListInstalledVersions(adb, serial);

        if (!string.IsNullOrWhiteSpace(preferredVersion))
        {
            string target = preferredVersion.Trim();
            ValidateVersionTarget(target);

            if (target.Equals(MinecraftPackage, StringComparison.OrdinalIgnoreCase))
            {
                LaunchShortcut(adb, serial, InstanceTypeInstalled, MinecraftPackage);
                notice?.Invoke($"launched installed Minecraft via LeviLauncher shortcut on {serial}");
                return ("installed-shortcut", MinecraftPackage);
            }

            string matchedVersion = target;
            if (versions.Count > 0)
            {
                string? found = null;
                foreach (string v in versions)
                {
                    if (string.Equals(v, target, StringComparison.OrdinalIgnoreCase))
                    {
                        found = v;
                        break;
                    }
                }

                if (found is null)
                {
                    throw CliError.NotFound(
                        "ERR_MC_VERSION_NOT_FOUND",
                        $"Minecraft version '{target}' not found under LeviLauncher on {serial}",
                        $"available: {string.Join(", ", versions)}");
                }

                matchedVersion = found;
            }

            LaunchShortcut(adb, serial, InstanceTypeCustom, matchedVersion);
            notice?.Invoke($"launched LeviLauncher custom instance '{matchedVersion}' on {serial}");
            return ("custom-shortcut", matchedVersion);
        }

        if (SelectLatestVersion(versions) is { Length: > 0 } latest)
        {
            LaunchShortcut(adb, serial, InstanceTypeCustom, latest);
            notice?.Invoke($"launched LeviLauncher custom instance '{latest}' on {serial}");
            return ("custom-shortcut", latest);
        }

        if (adb.HasPackage(serial, MinecraftPackage))
        {
            LaunchShortcut(adb, serial, InstanceTypeInstalled, MinecraftPackage);
            notice?.Invoke($"launched installed Minecraft via LeviLauncher shortcut on {serial}");
            return ("installed-shortcut", MinecraftPackage);
        }

        adb.StartApp(serial, LeviLauncherPackage);
        notice?.Invoke($"launched LeviLauncher on {serial}");
        return ("launcher", LeviLauncherPackage);
    }

    public static string? SelectLatestVersion(IReadOnlyList<string> versions)
    {
        if (versions is null || versions.Count == 0)
            return null;

        string? best = null;
        foreach (string candidate in versions)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            if (best is null || CompareVersions(candidate, best) > 0)
                best = candidate;
        }
        return best;
    }

    private static bool MatchesGoogleAccountLine(ReadOnlySpan<char> line)
    {
        int acctIdx = line.IndexOf("Account {".AsSpan(), StringComparison.OrdinalIgnoreCase);
        if (acctIdx < 0)
            return false;

        ReadOnlySpan<char> rest = line[acctIdx..];
        const string marker = "type=com.google";
        int searchOffset = 0;
        while (searchOffset < rest.Length)
        {
            int rel = rest[searchOffset..].IndexOf(marker.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (rel < 0)
                return false;

            int idx = searchOffset + rel;
            bool leftOk = idx == 0 || rest[idx - 1] is '{' or ',' || char.IsWhiteSpace(rest[idx - 1]);
            int end = idx + marker.Length;
            bool rightOk = end == rest.Length || rest[end] is '}' or ',' || char.IsWhiteSpace(rest[end]);
            if (leftOk && rightOk)
                return true;

            searchOffset = idx + 1;
        }

        return false;
    }

    private static void LaunchShortcut(IAdbClient adb, string serial, string instanceType, string instanceKey)
    {
        string cmd =
            $"am start -n {LeviLauncherPackage}/.ui.activities.MainActivity " +
            $"-a {LaunchInstanceAction} " +
            $"--es {ExtraInstanceType} {instanceType} " +
            $"--es {ExtraInstanceKey} {QuotePosixSingle(instanceKey)}";
        var (exit, stdout, stderr) = adb.Shell(serial, cmd, 15000);
        if (exit != 0)
        {
            string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            throw CliError.Failure(
                "ERR_APP_START",
                $"failed to launch LeviLauncher shortcut ({instanceType}: {instanceKey}) on {serial} (exit {exit}): {detail}");
        }
    }

    private static void ValidateVersionTarget(string target)
    {
        if (target.Contains("..", StringComparison.Ordinal))
            throw CliError.Usage($"invalid Minecraft version '{target}': path traversal is not allowed");

        foreach (char c in target)
        {
            if (char.IsWhiteSpace(c) || c is '!' or '/' or '\\' or '\'' or '"' or ';' or '&' or '|' or '$' or '`')
                throw CliError.Usage($"invalid Minecraft version '{target}': contains disallowed character '{c}'");
        }
    }

    private static int CompareVersions(string a, string b)
    {
        string[] pa = a.Split('.');
        string[] pb = b.Split('.');
        int count = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < count; i++)
        {
            string sa = i < pa.Length ? pa[i] : "0";
            string sb = i < pb.Length ? pb[i] : "0";
            bool naOk = int.TryParse(sa, NumberStyles.Integer, CultureInfo.InvariantCulture, out int na);
            bool nbOk = int.TryParse(sb, NumberStyles.Integer, CultureInfo.InvariantCulture, out int nb);
            if (naOk && nbOk)
            {
                if (na != nb)
                    return na.CompareTo(nb);
            }
            else
            {
                int cmp = StringComparer.Ordinal.Compare(sa, sb);
                if (cmp != 0)
                    return cmp;
            }
        }
        return StringComparer.Ordinal.Compare(a, b);
    }

    private static string QuotePosixSingle(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
