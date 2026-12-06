using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using BeDD.Cli;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;

namespace BeDD.Core;

public sealed record AndroidSystemImage(
    int ApiLevel,
    string Tag,
    string Abi,
    string RelativePath,
    string FullPath);

public sealed record AndroidAvdInfo(
    string Name,
    int ApiLevel,
    string Tag,
    string Abi,
    int Width,
    int Height,
    int RamMb,
    string IniPath,
    string AvdDir,
    string? RunningSerial,
    int Cores = 0,
    string GpuMode = "");

public sealed record AndroidVmCreateOptions(
    string Name,
    int ApiLevel = 0,
    bool PlayStore = true,
    int Width = 1280,
    int Height = 720,
    int RamMb = 3072,
    int DiskMb = 8192,
    int Cores = 3);

public sealed record AndroidVmStartOptions(
    string Name,
    bool Headless = false,
    int ConsolePort = 0,
    string GpuMode = "host",
    bool WipeData = false,
    int BootTimeoutSeconds = 120,
    string? HttpProxy = null,
    int MemoryMb = 0,
    int Cores = 0,
    bool ShowWindow = false);

public sealed record AndroidVmStartResult(
    string AvdName,
    string Serial,
    int ConsolePort,
    int EmulatorPid,
    bool Reused);

// Manages local Android SDK, system images, and BeDD-managed AVDs (under BEDD_ANDROID_AVD_HOME
// or <Paths.Root>\avd so user profile folders are not polluted unless explicitly overridden).
public sealed class AndroidVmManager
{
    private const nuint ProcThreadAttributeHandleList = 0x00020002;
    private const uint ErrorAccessDenied = 5;
    private const ushort SwShowNoActivate = 4;

    private static readonly Regex SafeAvdNameRegex = new(@"^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex ApiDirRegex = new(@"^android-(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IAdbClient _adb;
    private readonly string? _sdkPathOverride;
    private readonly string? _avdHomeOverride;

    public AndroidVmManager(IAdbClient? adb = null, string? sdkPath = null, string? avdHome = null)
    {
        _adb = adb ?? new AdbClient();
        _sdkPathOverride = string.IsNullOrWhiteSpace(sdkPath) ? null : Path.GetFullPath(sdkPath.Trim());
        _avdHomeOverride = string.IsNullOrWhiteSpace(avdHome) ? null : Path.GetFullPath(avdHome.Trim());
    }

    public static string? FindAndroidSdkPath()
    {
        var candidates = new List<(string Path, bool RequireEmulatorOrImages)>();

        foreach (string envName in new[] { "BEDD_ANDROID_SDK", "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            string? val = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(val))
                candidates.Add((val.Trim().Trim('"'), false));
        }

        candidates.Add((AndroidSdkInstaller.ManagedSdkRoot, false));

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            candidates.Add((Path.Combine(localAppData, "Android", "Sdk"), false));

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            candidates.Add((Path.Combine(userProfile, "AppData", "Local", "Android", "Sdk"), false));

        string? adbPath = AdbClient.FindAdbPath();
        if (!string.IsNullOrWhiteSpace(adbPath))
        {
            string? platformTools = Path.GetDirectoryName(adbPath);
            if (!string.IsNullOrWhiteSpace(platformTools) &&
                string.Equals(Path.GetFileName(platformTools), "platform-tools", StringComparison.OrdinalIgnoreCase))
            {
                string? sdkParent = Path.GetDirectoryName(platformTools);
                if (!string.IsNullOrWhiteSpace(sdkParent))
                    candidates.Add((sdkParent, true));
            }
        }

        // First pass: prefer SDK roots that actually contain emulator or system-images.
        foreach (var (raw, _) in candidates)
        {
            if (TryNormalizeDir(raw, out string dir) && HasEmulatorOrImages(dir))
                return dir;
        }

        // Second pass: accept explicit/standard SDK dirs that contain platform-tools.
        foreach (var (raw, requireEmu) in candidates)
        {
            if (requireEmu)
                continue;
            if (TryNormalizeDir(raw, out string dir) && Directory.Exists(Path.Combine(dir, "platform-tools")))
                return dir;
        }

        return null;
    }

    public string ResolveSdkPath()
    {
        if (_sdkPathOverride is not null)
        {
            if (Directory.Exists(_sdkPathOverride))
                return _sdkPathOverride;
            throw CliError.NotFound(
                "ERR_ANDROID_SDK_NOT_FOUND",
                $"Android SDK directory not found at '{_sdkPathOverride}'",
                "check the SDK path or run 'BeDD.exe android vm setup'");
        }
        return FindAndroidSdkPath() ?? throw CliError.NotFound(
            "ERR_ANDROID_SDK_NOT_FOUND",
            "Android SDK not found in BEDD_ANDROID_SDK, ANDROID_HOME, ANDROID_SDK_ROOT, or standard Sdk locations",
            "run 'BeDD.exe android vm setup' or set BEDD_ANDROID_SDK / ANDROID_HOME");
    }

    public string ResolveEmulatorPath()
    {
        string sdk = ResolveSdkPath();
        string emu = Path.Combine(sdk, "emulator", "emulator.exe");
        if (!File.Exists(emu))
            throw CliError.NotFound(
                "ERR_ANDROID_EMULATOR_NOT_FOUND",
                $"Android emulator not found at '{emu}'",
                "run 'BeDD.exe android vm setup' to install the Android emulator");
        return emu;
    }

    public string ResolveAvdHome()
    {
        if (_avdHomeOverride is not null)
            return _avdHomeOverride;
        string? env = Environment.GetEnvironmentVariable("BEDD_ANDROID_AVD_HOME");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim().Trim('"'));
        string? androidAvdHome = Environment.GetEnvironmentVariable("ANDROID_AVD_HOME");
        if (!string.IsNullOrWhiteSpace(androidAvdHome))
            return Path.GetFullPath(androidAvdHome.Trim().Trim('"'));
        return Path.Combine(Paths.Root, "avd");
    }

    public List<AndroidSystemImage> ListSystemImages()
    {
        string? sdk = _sdkPathOverride ?? FindAndroidSdkPath();
        if (string.IsNullOrWhiteSpace(sdk) || !Directory.Exists(sdk))
            return [];
        return ScanSystemImages(sdk);
    }

    internal static List<AndroidSystemImage> ScanSystemImages(string sdkPath)
    {
        var result = new List<AndroidSystemImage>();
        string sysImagesRoot = Path.Combine(sdkPath, "system-images");
        if (!Directory.Exists(sysImagesRoot))
            return result;

        foreach (string apiDir in Directory.EnumerateDirectories(sysImagesRoot, "android-*"))
        {
            string apiDirName = Path.GetFileName(apiDir);
            var m = ApiDirRegex.Match(apiDirName);
            if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int apiLevel))
                continue;

            foreach (string tagDir in Directory.EnumerateDirectories(apiDir))
            {
                string tag = Path.GetFileName(tagDir);
                foreach (string abi in new[] { "x86_64", "arm64-v8a" })
                {
                    string abiDir = Path.Combine(tagDir, abi);
                    if (!Directory.Exists(abiDir))
                        continue;
                    if (!File.Exists(Path.Combine(abiDir, "system.img")) &&
                        !File.Exists(Path.Combine(abiDir, "source.properties")))
                    {
                        continue;
                    }
                    string rel = $"system-images/{apiDirName}/{tag}/{abi}/";
                    result.Add(new AndroidSystemImage(apiLevel, tag, abi, rel, abiDir));
                }
            }
        }

        result.Sort(static (a, b) =>
        {
            int c = b.ApiLevel.CompareTo(a.ApiLevel);
            if (c != 0)
                return c;
            c = AbiRank(a.Abi).CompareTo(AbiRank(b.Abi));
            if (c != 0)
                return c;
            c = TagRank(a.Tag, playStore: false).CompareTo(TagRank(b.Tag, playStore: false));
            if (c != 0)
                return c;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Tag, b.Tag);
        });
        return result;
    }

    public AndroidSystemImage SelectSystemImage(int apiLevel = 0, bool playStore = true)
    {
        var images = ListSystemImages();
        var selected = SelectSystemImage(images, apiLevel, playStore);
        if (selected is not null)
            return selected;
        if (apiLevel > 0)
            throw CliError.NotFound(
                "ERR_ANDROID_IMAGE_NOT_FOUND",
                $"no Android system image found for API {apiLevel}",
                $"run 'BeDD.exe android vm setup --api {apiLevel}' to install the system image");
        throw CliError.NotFound(
            "ERR_ANDROID_IMAGE_NOT_FOUND",
            "no Android system images found in SDK",
            "run 'BeDD.exe android vm setup' to install an Android system image");
    }

    internal static AndroidSystemImage? SelectSystemImage(IEnumerable<AndroidSystemImage> images, int apiLevel, bool playStore)
    {
        var candidates = images
            .Where(i => apiLevel <= 0 || i.ApiLevel == apiLevel)
            .ToList();
        if (candidates.Count == 0)
            return null;

        candidates.Sort((a, b) =>
        {
            int c = AbiRank(a.Abi).CompareTo(AbiRank(b.Abi));
            if (c != 0)
                return c;
            if (playStore)
            {
                c = TagRank(a.Tag, playStore: true).CompareTo(TagRank(b.Tag, playStore: true));
                if (c != 0)
                    return c;
                c = b.ApiLevel.CompareTo(a.ApiLevel);
                if (c != 0)
                    return c;
            }
            else
            {
                c = b.ApiLevel.CompareTo(a.ApiLevel);
                if (c != 0)
                    return c;
                c = TagRank(a.Tag, playStore: false).CompareTo(TagRank(b.Tag, playStore: false));
                if (c != 0)
                    return c;
            }
            return StringComparer.OrdinalIgnoreCase.Compare(a.Tag, b.Tag);
        });
        return candidates[0];
    }

    public List<AndroidAvdInfo> ListAvds()
    {
        string avdHome = ResolveAvdHome();
        if (!Directory.Exists(avdHome))
            return [];

        var runningByAvd = DiscoverRunningEmulatorsByAvdName();
        var result = new List<AndroidAvdInfo>();

        foreach (string iniFile in Directory.EnumerateFiles(avdHome, "*.ini"))
        {
            string name = Path.GetFileNameWithoutExtension(iniFile);
            if (!IsValidAvdName(name))
                continue;

            var ini = ParseIniFile(iniFile);
            string avdDir = ini.TryGetValue("path", out string? pathVal) && !string.IsNullOrWhiteSpace(pathVal)
                ? pathVal.Trim()
                : Path.Combine(avdHome, name + ".avd");

            string configPath = Path.Combine(avdDir, "config.ini");
            var cfg = File.Exists(configPath) ? ParseIniFile(configPath) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            int apiLevel = 0;
            string tag = "";
            string abi = "";

            if (cfg.TryGetValue("image.sysdir.1", out string? sysDir) && !string.IsNullOrWhiteSpace(sysDir))
                (apiLevel, tag, abi) = ParseSystemImagePath(sysDir);

            if (apiLevel <= 0 && ini.TryGetValue("target", out string? targetVal))
            {
                var tm = ApiDirRegex.Match(targetVal.Trim());
                if (tm.Success)
                    int.TryParse(tm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out apiLevel);
            }
            if (tag.Length == 0 && cfg.TryGetValue("tag.id", out string? tagVal))
                tag = tagVal.Trim();
            if (abi.Length == 0 && cfg.TryGetValue("abi.type", out string? abiVal))
                abi = abiVal.Trim();

            int width = ParseInt(cfg, "hw.lcd.width");
            int height = ParseInt(cfg, "hw.lcd.height");
            int ramMb = ParseRamMb(cfg, "hw.ramSize");
            int cores = ParseInt(cfg, "hw.cpu.ncore");
            string gpuMode = cfg.TryGetValue("hw.gpu.mode", out string? gpuVal) ? gpuVal.Trim() : "";

            runningByAvd.TryGetValue(name, out string? runningSerial);
            result.Add(new AndroidAvdInfo(name, apiLevel, tag, abi, width, height, ramMb, iniFile, avdDir, runningSerial, cores, gpuMode));
        }

        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
    }

    public AndroidAvdInfo CreateAvd(AndroidVmCreateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string name = (options.Name ?? "").Trim();
        if (!IsValidAvdName(name))
            throw CliError.Usage($"invalid AVD name '{options.Name}': must match [A-Za-z0-9_.-]+");
        if (options.Width <= 0 || options.Height <= 0)
            throw CliError.Usage("AVD width and height must be positive");
        if (options.RamMb < 512)
            throw CliError.Usage("AVD RAM must be at least 512 MB");
        if (options.DiskMb < 512)
            throw CliError.Usage("AVD disk size must be at least 512 MB");
        if (options.Cores < 1)
            throw CliError.Usage("AVD CPU cores must be at least 1");

        var image = SelectSystemImage(options.ApiLevel, options.PlayStore);
        string avdHome = ResolveAvdHome();
        string iniPath = Path.Combine(avdHome, name + ".ini");
        string avdDir = Path.Combine(avdHome, name + ".avd");

        if (File.Exists(iniPath) || Directory.Exists(avdDir))
            throw CliError.Conflict("ERR_AVD_EXISTS", $"Android AVD '{name}' already exists at '{avdDir}'");

        Directory.CreateDirectory(avdHome);
        Directory.CreateDirectory(avdDir);

        var utf8NoBom = new UTF8Encoding(false);
        string iniContent = string.Join('\n',
        [
            "avd.ini.encoding=UTF-8",
            $"path={avdDir}",
            $"path.rel=avd/{name}.avd",
            $"target=android-{image.ApiLevel}",
        ]) + "\n";
        File.WriteAllText(iniPath, iniContent, utf8NoBom);

        string cpuArch = image.Abi.Equals("arm64-v8a", StringComparison.OrdinalIgnoreCase) ? "arm64" : image.Abi;
        bool hasPlayStore = image.Tag.Contains("playstore", StringComparison.OrdinalIgnoreCase);
        string tagDisplay = hasPlayStore
            ? "Google Play"
            : image.Tag.Contains("google_apis", StringComparison.OrdinalIgnoreCase) ? "Google APIs" : image.Tag;

        string configContent = string.Join('\n',
        [
            $"AvdId={name}",
            $"avd.ini.displayname={name}",
            "avd.ini.encoding=UTF-8",
            $"abi.type={image.Abi}",
            $"hw.cpu.arch={cpuArch}",
            $"hw.cpu.ncore={options.Cores}",
            $"hw.ramSize={options.RamMb}",
            "vm.heapSize=512",
            $"disk.dataPartition.size={options.DiskMb}M",
            $"hw.lcd.width={options.Width}",
            $"hw.lcd.height={options.Height}",
            "hw.lcd.density=320",
            "hw.gpu.enabled=yes",
            "hw.gpu.mode=auto",
            "hw.keyboard=yes",
            "hw.mainKeys=no",
            "hw.sdCard=yes",
            "hw.audioInput=no",
            "hw.audioOutput=no",
            "fastboot.forceColdBoot=yes",
            "fastboot.forceFastBoot=no",
            $"PlayStore.enabled={(hasPlayStore ? "yes" : "no")}",
            $"image.sysdir.1={image.RelativePath}",
            $"tag.display={tagDisplay}",
            $"tag.id={image.Tag}",
        ]) + "\n";
        File.WriteAllText(Path.Combine(avdDir, "config.ini"), configContent, utf8NoBom);

        return new AndroidAvdInfo(
            name,
            image.ApiLevel,
            image.Tag,
            image.Abi,
            options.Width,
            options.Height,
            options.RamMb,
            iniPath,
            avdDir,
            RunningSerial: null,
            Cores: options.Cores,
            GpuMode: "auto");
    }

    public AndroidAvdInfo UpdateAvdConfig(
        string name,
        int? ramMb = null,
        int? cores = null,
        int? width = null,
        int? height = null,
        string? gpuMode = null)
    {
        string trimmed = (name ?? "").Trim();
        if (!IsValidAvdName(trimmed))
            throw CliError.Usage($"invalid AVD name '{name}': must match [A-Za-z0-9_.-]+");

        if (ramMb is int ram && (ram < 1024 || ram > 32768))
            throw CliError.Usage($"AVD RAM {ram} MB must be between 1024 and 32768");
        if (cores is int cpu && (cpu < 1 || cpu > 16))
            throw CliError.Usage($"AVD CPU cores {cpu} must be between 1 and 16");
        if (width is int w && (w < 320 || w > 4096))
            throw CliError.Usage($"AVD width {w} must be between 320 and 4096");
        if (height is int h && (h < 320 || h > 4096))
            throw CliError.Usage($"AVD height {h} must be between 320 and 4096");
        if (gpuMode is not null && string.IsNullOrWhiteSpace(gpuMode))
            throw CliError.Usage("AVD GPU mode cannot be empty or whitespace");

        var avd = ListAvds().FirstOrDefault(a => a.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (avd is null)
            throw CliError.NotFound("ERR_AVD_NOT_FOUND", $"Android AVD '{trimmed}' not found");
        if (avd.RunningSerial is not null)
            throw CliError.Conflict(
                "ERR_AVD_RUNNING",
                $"Android AVD '{avd.Name}' is running on {avd.RunningSerial}; stop it first",
                $"{Dispatcher.ProgramName} android vm stop {avd.Name}");

        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (ramMb is int r)
            updates["hw.ramSize"] = r.ToString(CultureInfo.InvariantCulture);
        if (cores is int c)
            updates["hw.cpu.ncore"] = c.ToString(CultureInfo.InvariantCulture);
        if (width is int lcdW)
            updates["hw.lcd.width"] = lcdW.ToString(CultureInfo.InvariantCulture);
        if (height is int lcdH)
            updates["hw.lcd.height"] = lcdH.ToString(CultureInfo.InvariantCulture);
        if (gpuMode is not null)
            updates["hw.gpu.mode"] = gpuMode.Trim();

        if (updates.Count > 0)
        {
            Directory.CreateDirectory(avd.AvdDir);
            string configPath = Path.Combine(avd.AvdDir, "config.ini");
            var lines = File.Exists(configPath) ? File.ReadAllLines(configPath).ToList() : new List<string>();
            var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < lines.Count; i++)
            {
                string raw = lines[i];
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line[..eq].Trim();
                if (updates.TryGetValue(key, out string? val) && applied.Add(key))
                    lines[i] = $"{key}={val}";
            }

            foreach (var kv in updates)
            {
                if (!applied.Contains(kv.Key))
                    lines.Add($"{kv.Key}={kv.Value}");
            }

            string content = lines.Count > 0 ? string.Join('\n', lines) + "\n" : "";
            File.WriteAllText(configPath, content, new UTF8Encoding(false));
        }

        return ListAvds().FirstOrDefault(a => a.Name.Equals(avd.Name, StringComparison.OrdinalIgnoreCase))
            ?? throw CliError.NotFound("ERR_AVD_NOT_FOUND", $"Android AVD '{avd.Name}' not found");
    }

    public void RemoveAvd(string name)
    {
        string trimmed = (name ?? "").Trim();
        if (!IsValidAvdName(trimmed))
            throw CliError.Usage($"invalid AVD name '{name}': must match [A-Za-z0-9_.-]+");

        var avd = ListAvds().FirstOrDefault(a => a.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (avd is null)
            throw CliError.NotFound("ERR_AVD_NOT_FOUND", $"Android AVD '{trimmed}' not found");
        if (avd.RunningSerial is not null)
            throw CliError.Conflict("ERR_AVD_RUNNING", $"Android AVD '{avd.Name}' is running on {avd.RunningSerial}; stop it first");

        if (File.Exists(avd.IniPath))
            File.Delete(avd.IniPath);
        if (Directory.Exists(avd.AvdDir))
            Directory.Delete(avd.AvdDir, recursive: true);
    }

    public static int AllocateConsolePort(IEnumerable<AdbDevice> existingDevices)
    {
        var used = new HashSet<int>();
        if (existingDevices is not null)
        {
            foreach (var d in existingDevices)
            {
                if (TryParseEmulatorConsolePort(d.Serial, out int existingPort))
                    used.Add(existingPort);
            }
        }

        for (int port = 5554; port <= 5680; port += 2)
        {
            if (used.Contains(port))
                continue;
            if (IsLoopbackPortFree(port) && IsLoopbackPortFree(port + 1))
                return port;
        }

        throw CliError.Failure("ERR_NO_FREE_PORT", "no free Android emulator console port available in 5554..5680");
    }

    internal static void ValidateRuntimeOverrides(AndroidVmStartOptions options)
    {
        if (options.MemoryMb < 0 || (options.MemoryMb > 0 && (options.MemoryMb < 1024 || options.MemoryMb > 32768)))
            throw CliError.Usage($"memory override {options.MemoryMb} MB must be 0 or between 1024 and 32768");
        if (options.Cores < 0 || (options.Cores > 0 && (options.Cores < 1 || options.Cores > 16)))
            throw CliError.Usage($"cores override {options.Cores} must be 0 or between 1 and 16");
    }

    internal static List<string> BuildEmulatorArgs(
        string avdName,
        int port,
        AndroidVmStartOptions options,
        string? resolvedProxy = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateRuntimeOverrides(options);

        string gpuMode = string.IsNullOrWhiteSpace(options.GpuMode) ? "host" : options.GpuMode.Trim();
        var argList = new List<string>
        {
            "-avd", avdName,
            "-port", port.ToString(CultureInfo.InvariantCulture),
        };
        if (options.Headless)
            argList.Add("-no-window");
        argList.Add("-no-audio");
        argList.Add("-no-boot-anim");
        argList.Add("-no-snapshot");
        argList.Add("-gpu");
        argList.Add(gpuMode);
        if (options.MemoryMb > 0)
        {
            argList.Add("-memory");
            argList.Add(options.MemoryMb.ToString(CultureInfo.InvariantCulture));
        }
        if (options.Cores > 0)
        {
            argList.Add("-cores");
            argList.Add(options.Cores.ToString(CultureInfo.InvariantCulture));
        }
        if (resolvedProxy is not null)
        {
            // Do NOT pass QEMU `-http-proxy`: Android Emulator's slirp `-http-proxy` breaks
            // Cronet/TLS with ERR_SSL_PROTOCOL_ERROR / ERR_CONNECTION_RESET. Instead we apply
            // Android's native `settings put global http_proxy 10.0.2.2:<port>` right after boot
            // (which persists in userdata across boots so GMS & WebView use proper HTTP CONNECT).
            argList.Add("-dns-server");
            argList.Add("8.8.8.8,1.1.1.1");
        }
        if (options.WipeData)
            argList.Add("-wipe-data");

        return argList;
    }

    public AndroidVmStartResult StartAvd(AndroidVmStartOptions options, Action<string>? notice = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        string name = (options.Name ?? "").Trim();
        if (!IsValidAvdName(name))
            throw CliError.Usage($"invalid AVD name '{options.Name}': must match [A-Za-z0-9_.-]+");
        ValidateRuntimeOverrides(options);

        var avd = ListAvds().FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (avd is null)
        {
            var runningByAvd = DiscoverRunningEmulatorsByAvdName();
            if (runningByAvd.TryGetValue(name, out string? externalRunning))
            {
                TryParseEmulatorConsolePort(externalRunning, out int externalPort);
                notice?.Invoke($"reusing running AVD '{name}' on {externalRunning}");
                return new AndroidVmStartResult(name, externalRunning, externalPort, EmulatorPid: 0, Reused: true);
            }
            throw CliError.NotFound("ERR_AVD_NOT_FOUND", $"Android AVD '{name}' not found");
        }

        if (avd.RunningSerial is { Length: > 0 } runningSerial)
        {
            TryParseEmulatorConsolePort(runningSerial, out int runningPort);
            notice?.Invoke($"reusing running AVD '{avd.Name}' on {runningSerial}");
            return new AndroidVmStartResult(avd.Name, runningSerial, runningPort, EmulatorPid: 0, Reused: true);
        }

        string sdk = ResolveSdkPath();
        string emuPath = ResolveEmulatorPath();
        string avdHome = ResolveAvdHome();

        int port;
        if (options.ConsolePort > 0)
        {
            if (options.ConsolePort < 5554 || options.ConsolePort > 5680 || (options.ConsolePort % 2) != 0)
                throw CliError.Usage($"console port {options.ConsolePort} must be an even port in 5554..5680");
            port = options.ConsolePort;
        }
        else
        {
            List<AdbDevice> devices;
            try
            {
                devices = _adb.ListDevices();
            }
            catch (Exception)
            {
                devices = [];
            }
            port = AllocateConsolePort(devices);
        }

        string serial = $"emulator-{port}";
        string? resolvedProxy = ResolveHttpProxy(options.HttpProxy);
        if (resolvedProxy is not null)
            notice?.Invoke($"configuring Android guest global proxy via {resolvedProxy}");

        List<string> argList = BuildEmulatorArgs(avd.Name, port, options, resolvedProxy);

        string arguments = string.Join(' ', argList.Select(QuoteArg));
        Directory.CreateDirectory(Paths.Logs);
        string logPath = Path.Combine(Paths.Logs, $"avd-{avd.Name}-{port}.log");

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANDROID_HOME"] = sdk,
            ["ANDROID_SDK_ROOT"] = sdk,
            ["ANDROID_AVD_HOME"] = avdHome,
        };

        string workDir = Path.GetDirectoryName(emuPath) ?? sdk;
        var (emuPid, process) = StartEmulatorWithLog(emuPath, arguments, workDir, env, logPath);
        notice?.Invoke($"started AVD '{avd.Name}' on {serial} (pid {emuPid}, log {logPath})");

        using (process)
        {
            int timeoutSeconds = options.BootTimeoutSeconds > 0 ? options.BootTimeoutSeconds : 120;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
            DateTime? zeroExitAt = null;
            Win32EmulatorWindowController? windowCloaker =
                !options.Headless && !options.ShowWindow && OperatingSystem.IsWindows()
                    ? new Win32EmulatorWindowController()
                    : null;
            nint cloakedHwnd = 0;

            while (true)
            {
                if (windowCloaker is not null && cloakedHwnd == 0)
                {
                    try
                    {
                        nint foundHwnd = windowCloaker.FindWindow(serial, avd.Name);
                        if (foundHwnd != 0 && windowCloaker.Cloak(foundHwnd))
                            cloakedHwnd = foundHwnd;
                    }
                    catch (Exception)
                    {
                    }
                }

                if (PInvoke.WaitForSingleObject(process, 0) == WAIT_EVENT.WAIT_OBJECT_0)
                {
                    PInvoke.GetExitCodeProcess(process, out uint exitCode);
                    if (exitCode != 0)
                    {
                        string tail = ReadLogTail(logPath, 20);
                        throw CliError.Failure("ERR_AVD_EXITED",
                            $"emulator for '{avd.Name}' (pid {emuPid}) exited with code {exitCode} before booting (log: {logPath})" +
                            (tail.Length > 0 ? "\n" + tail : ""));
                    }
                    zeroExitAt ??= DateTime.UtcNow;
                }

                try
                {
                    if (_adb.GetProp(serial, "sys.boot_completed") == "1")
                        break;
                }
                catch (Exception)
                {
                    // Emulator is still booting or not yet registered with ADB.
                }

                if (zeroExitAt is { } exited && DateTime.UtcNow - exited > TimeSpan.FromSeconds(5))
                {
                    bool present = false;
                    try
                    {
                        present = _adb.ListDevices().Any(d => d.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
                    }
                    catch (Exception)
                    {
                    }
                    if (!present)
                    {
                        string tail = ReadLogTail(logPath, 20);
                        throw CliError.Failure("ERR_AVD_EXITED",
                            $"emulator launcher for '{avd.Name}' (pid {emuPid}) exited before {serial} appeared (log: {logPath})" +
                            (tail.Length > 0 ? "\n" + tail : ""));
                    }
                }

                if (DateTime.UtcNow >= deadline)
                {
                    try
                    {
                        _adb.EmuKill(serial);
                    }
                    catch (Exception)
                    {
                    }
                    try
                    {
                        PInvoke.TerminateProcess(process, 1);
                    }
                    catch (Exception)
                    {
                    }
                    throw CliError.Failure("ERR_TIMEOUT",
                        $"AVD '{avd.Name}' ({serial}) did not finish booting within {timeoutSeconds} s (log: {logPath})");
                }

                Thread.Sleep(1000);
            }
        }

        notice?.Invoke($"AVD '{avd.Name}' ({serial}) boot completed; dismissing lockscreen");
        try
        {
            _adb.Shell(serial, "input keyevent 82", 10000);
        }
        catch (Exception)
        {
        }
        try
        {
            _adb.Shell(serial, "wm dismiss-keyguard", 10000);
        }
        catch (Exception)
        {
        }

        ApplyGuestProxySetting(serial, resolvedProxy);

        return new AndroidVmStartResult(avd.Name, serial, port, emuPid, Reused: false);
    }

    internal static string? ResolveHttpProxy(string? requested)
    {
        string raw = (requested ?? "").Trim();
        if (raw.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("direct", StringComparison.OrdinalIgnoreCase))
            return null;

        if (raw.Length > 0 && !raw.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return NormalizeProxyUrl(raw);

        foreach (string envName in new[] { "BEDD_ANDROID_PROXY", "HTTPS_PROXY", "HTTP_PROXY" })
        {
            string? val = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(val))
            {
                string trimmed = val.Trim();
                if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
                    return null;
                return NormalizeProxyUrl(trimmed);
            }
        }

        try
        {
            object? enabled = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                "ProxyEnable",
                0);
            if (enabled is int flag && flag != 0)
            {
                string? server = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                    "ProxyServer",
                    null) as string;
                string? parsed = ExtractWindowsProxyServer(server);
                if (parsed is not null)
                    return NormalizeProxyUrl(parsed);
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    internal static string? ExtractWindowsProxyServer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string trimmed = raw.Trim();
        if (!trimmed.Contains('='))
            return trimmed;

        string? fallback = null;
        foreach (string part in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0 || eq + 1 >= part.Length)
                continue;
            string scheme = part[..eq].Trim().ToLowerInvariant();
            string endpoint = part[(eq + 1)..].Trim();
            if (scheme is "https" or "http")
                return endpoint;
            fallback ??= endpoint;
        }
        return fallback;
    }

    internal static string NormalizeProxyUrl(string raw)
    {
        string trimmed = raw.Trim().TrimEnd('/');
        if (trimmed.Contains("://", StringComparison.Ordinal))
            return trimmed;
        return "http://" + trimmed;
    }

    private static readonly Regex GuestProxyHostRegex = new(@"^[A-Za-z0-9._:-]+\z", RegexOptions.CultureInvariant);

    private void ApplyGuestProxySetting(string serial, string? resolvedProxy)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(resolvedProxy))
            {
                _adb.Shell(serial, "settings delete global http_proxy", 8000);
                _adb.Shell(serial, "settings delete global global_http_proxy_host", 8000);
                _adb.Shell(serial, "settings delete global global_http_proxy_port", 8000);
                return;
            }

            if (!Uri.TryCreate(resolvedProxy, UriKind.Absolute, out var uri) || uri.Port is < 1 or > 65535)
                return;
            string rawHost = uri.Host.Trim('[', ']');
            string guestHost = rawHost is "127.0.0.1" or "localhost" or "::1" ? "10.0.2.2" : rawHost;
            if (!GuestProxyHostRegex.IsMatch(guestHost))
                return;
            string portText = uri.Port.ToString(CultureInfo.InvariantCulture);
            string hostPort = $"{guestHost}:{portText}";
            _adb.Shell(serial, $"settings put global http_proxy {AdbClient.QuotePosixSingle(hostPort)}", 8000);
            _adb.Shell(serial, $"settings put global global_http_proxy_host {AdbClient.QuotePosixSingle(guestHost)}", 8000);
            _adb.Shell(serial, $"settings put global global_http_proxy_port {AdbClient.QuotePosixSingle(portText)}", 8000);
        }
        catch (Exception)
        {
        }
    }

    public void StopAvd(string serialOrAvdName)
    {
        if (string.IsNullOrWhiteSpace(serialOrAvdName))
            throw CliError.Usage("an emulator serial or AVD name is required");
        string target = serialOrAvdName.Trim();

        string? serial = null;
        if (target.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
        {
            var devices = _adb.ListDevices();
            var match = devices.FirstOrDefault(d => d.Serial.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (match is null)
                throw CliError.NotFound("ERR_AVD_NOT_RUNNING", $"emulator '{target}' is not running");
            serial = match.Serial;
        }
        else
        {
            var running = DiscoverRunningEmulatorsByAvdName();
            if (running.TryGetValue(target, out string? found))
                serial = found;
            else
                throw CliError.NotFound("ERR_AVD_NOT_RUNNING", $"Android AVD '{target}' is not running");
        }

        _adb.EmuKill(serial);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(500);
            try
            {
                var devices = _adb.ListDevices();
                if (!devices.Any(d => d.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase)))
                    return;
            }
            catch (Exception)
            {
                return;
            }
        }

        throw CliError.Failure("ERR_TIMEOUT", $"emulator '{serial}' did not stop within 15 s");
    }

    private Dictionary<string, string> DiscoverRunningEmulatorsByAvdName()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        List<AdbDevice> devices;
        try
        {
            devices = _adb.ListDevices();
        }
        catch (Exception)
        {
            return map;
        }

        foreach (var d in devices)
        {
            if (!d.IsEmulator || !d.State.Equals("device", StringComparison.OrdinalIgnoreCase))
                continue;
            string avdName = GetRunningAvdName(d.Serial);
            if (avdName.Length > 0)
                map[avdName] = d.Serial;
        }
        return map;
    }

    private string GetRunningAvdName(string serial)
    {
        try
        {
            string name = _adb.GetProp(serial, "ro.boot.qemu.avd_name");
            if (name.Length > 0)
                return name;
            name = _adb.GetProp(serial, "ro.kernel.qemu.avd_name");
            if (name.Length > 0)
                return name;
        }
        catch (Exception)
        {
        }

        if (_adb is AdbClient adbClient)
            return adbClient.GetEmuAvdName(serial);

        return "";
    }

    internal static bool IsValidAvdName(string name) =>
        !string.IsNullOrEmpty(name) &&
        name is not ("." or "..") &&
        SafeAvdNameRegex.IsMatch(name);

    internal static bool TryParseEmulatorConsolePort(string serial, out int port)
    {
        if (serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(serial["emulator-".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) &&
            port > 0)
        {
            return true;
        }
        port = 0;
        return false;
    }

    internal static Dictionary<string, string> ParseIniFile(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return map;
        foreach (string rawLine in File.ReadLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                continue;
            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();
            map[key] = val;
        }
        return map;
    }

    internal static (int ApiLevel, string Tag, string Abi) ParseSystemImagePath(string sysDir)
    {
        string normalized = sysDir.Replace('\\', '/').Trim('/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int apiLevel = 0;
        string tag = "";
        string abi = "";

        for (int i = 0; i < parts.Length; i++)
        {
            var m = ApiDirRegex.Match(parts[i]);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int api))
            {
                apiLevel = api;
                if (i + 1 < parts.Length)
                    tag = parts[i + 1];
                if (i + 2 < parts.Length)
                    abi = parts[i + 2];
                break;
            }
        }
        return (apiLevel, tag, abi);
    }

    private static int ParseInt(Dictionary<string, string> map, string key)
    {
        if (map.TryGetValue(key, out string? raw) &&
            int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            return value;
        }
        return 0;
    }

    private static int ParseRamMb(Dictionary<string, string> map, string key)
    {
        if (!map.TryGetValue(key, out string? raw))
            return 0;
        string s = raw.Trim();
        if (s.EndsWith("MB", StringComparison.OrdinalIgnoreCase))
            s = s[..^2].Trim();
        else if (s.EndsWith('M') || s.EndsWith('m'))
            s = s[..^1].Trim();
        else if (s.EndsWith("GB", StringComparison.OrdinalIgnoreCase) &&
                 int.TryParse(s[..^2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int gb))
            return gb * 1024;
        else if ((s.EndsWith('G') || s.EndsWith('g')) &&
                 int.TryParse(s[..^1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int g))
            return g * 1024;

        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mb) ? mb : 0;
    }

    private static int AbiRank(string abi) =>
        abi.Equals("x86_64", StringComparison.OrdinalIgnoreCase) ? 0 :
        abi.Equals("arm64-v8a", StringComparison.OrdinalIgnoreCase) ? 1 : 2;

    private static int TagRank(string tag, bool playStore)
    {
        if (playStore)
        {
            if (tag.Equals("google_apis_playstore", StringComparison.OrdinalIgnoreCase))
                return 0;
            if (tag.Equals("google_apis", StringComparison.OrdinalIgnoreCase))
                return 1;
            return 2;
        }
        if (tag.Equals("google_apis", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (tag.Equals("google_apis_playstore", StringComparison.OrdinalIgnoreCase))
            return 1;
        return 2;
    }

    private static bool TryNormalizeDir(string raw, out string fullPath)
    {
        try
        {
            fullPath = Path.GetFullPath(raw);
            return Directory.Exists(fullPath);
        }
        catch (Exception)
        {
            fullPath = "";
            return false;
        }
    }

    private static bool HasEmulatorOrImages(string sdkDir) =>
        File.Exists(Path.Combine(sdkDir, "emulator", "emulator.exe")) ||
        Directory.Exists(Path.Combine(sdkDir, "system-images"));

    private static bool IsLoopbackPortFree(int port)
    {
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            try
            {
                listener?.Stop();
            }
            catch (SocketException)
            {
            }
        }
    }

    private static unsafe (int Pid, SafeProcessHandle Process) StartEmulatorWithLog(
        string exe,
        string arguments,
        string workDir,
        IReadOnlyDictionary<string, string> env,
        string logPath)
    {
        string commandLine = "\"" + exe + "\" " + arguments;
        char[] cmd = (commandLine + "\0").ToCharArray();
        char[] envBlock = Launcher.EnvironmentBlock(env);

        using SafeFileHandle logHandle = File.OpenHandle(
            logPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);

        var flags = PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT
            | PROCESS_CREATION_FLAGS.CREATE_NEW_PROCESS_GROUP
            | PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW
            | PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT;

        var si = new STARTUPINFOEXW();
        si.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
        si.StartupInfo.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESHOWWINDOW | STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES;
        si.StartupInfo.wShowWindow = SwShowNoActivate;

        void* attrs = null;
        bool addedRef = false;
        nint rawLogHandle = 0;

        try
        {
            logHandle.DangerousAddRef(ref addedRef);
            rawLogHandle = logHandle.DangerousGetHandle();
            if (!PInvoke.SetHandleInformation(new HANDLE(rawLogHandle), (uint)HANDLE_FLAGS.HANDLE_FLAG_INHERIT, HANDLE_FLAGS.HANDLE_FLAG_INHERIT))
                throw new Win32Exception();

            si.StartupInfo.hStdOutput = new HANDLE(rawLogHandle);
            si.StartupInfo.hStdError = new HANDLE(rawLogHandle);

            nuint size = 0;
            PInvoke.InitializeProcThreadAttributeList(default, 1, 0, &size);
            attrs = NativeMemory.Alloc(size);
            if (!PInvoke.InitializeProcThreadAttributeList(new LPPROC_THREAD_ATTRIBUTE_LIST(attrs), 1, 0, &size))
            {
                NativeMemory.Free(attrs);
                attrs = null;
                throw new Win32Exception();
            }
            si.lpAttributeList = new LPPROC_THREAD_ATTRIBUTE_LIST(attrs);

            nint* handles = stackalloc nint[1];
            handles[0] = rawLogHandle;

            fixed (char* pExe = exe)
            fixed (char* pCmd = cmd)
            fixed (char* pDir = workDir)
            fixed (char* pEnv = envBlock)
            {
                if (!PInvoke.UpdateProcThreadAttribute(
                        new LPPROC_THREAD_ATTRIBUTE_LIST(attrs),
                        0,
                        ProcThreadAttributeHandleList,
                        handles,
                        (nuint)sizeof(nint),
                        null,
                        null))
                {
                    throw new Win32Exception();
                }

                PROCESS_INFORMATION pi;
                bool created = PInvoke.CreateProcess(
                    pExe, new PWSTR(pCmd), null, null, true,
                    flags | PROCESS_CREATION_FLAGS.CREATE_BREAKAWAY_FROM_JOB,
                    pEnv, pDir, (STARTUPINFOW*)&si, &pi);
                if (!created && (uint)Marshal.GetLastPInvokeError() == ErrorAccessDenied)
                {
                    created = PInvoke.CreateProcess(
                        pExe, new PWSTR(pCmd), null, null, true,
                        flags,
                        pEnv, pDir, (STARTUPINFOW*)&si, &pi);
                }
                if (!created)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), $"cannot start {exe}");

                PInvoke.CloseHandle(pi.hThread);
                return ((int)pi.dwProcessId, new SafeProcessHandle((nint)pi.hProcess.Value, ownsHandle: true));
            }
        }
        finally
        {
            if (attrs is not null)
            {
                PInvoke.DeleteProcThreadAttributeList(new LPPROC_THREAD_ATTRIBUTE_LIST(attrs));
                NativeMemory.Free(attrs);
            }
            if (addedRef)
            {
                PInvoke.SetHandleInformation(new HANDLE(rawLogHandle), (uint)HANDLE_FLAGS.HANDLE_FLAG_INHERIT, 0);
                logHandle.DangerousRelease();
            }
        }
    }

    private static string ReadLogTail(string logPath, int maxLines)
    {
        try
        {
            if (!File.Exists(logPath))
                return "";
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > 32 * 1024)
                fs.Seek(-32 * 1024, SeekOrigin.End);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var lines = sr.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
            return string.Join('\n', lines.Skip(Math.Max(0, lines.Count - maxLines)));
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static string QuoteArg(string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
            return arg;
        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}
