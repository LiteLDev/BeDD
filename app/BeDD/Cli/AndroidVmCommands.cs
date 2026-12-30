using System.Globalization;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Cli;

internal static partial class AndroidCommands
{
    private static void RegisterVmCommands()
    {
        Registry.Register(new Command
        {
            Path = "android vm setup",
            Summary = "download Android platform-tools, emulator, and a system image (no Android Studio or Java required)",
            Description =
                "Downloads Android platform-tools, the Android emulator, and an emulator system image\n" +
                "directly from Google's SDK repository into <BEDD_HOME>\\sdk (or --sdk-dir) with SHA-1\n" +
                "verification. No Android Studio or Java installation is required.",
            Flags =
            [
                Flag.Int("api", "", "<int>", "Android API level (0 = latest stable API <= 36)", 0),
                Flag.Bool("playstore", "", "download Google Play Store image (default; required for genuine Play Store license check)"),
                Flag.Bool("no-playstore", "", "download Google APIs image without Google Play Store"),
                Flag.Bool("skip-image", "", "only install platform-tools and emulator"),
                Flag.String("sdk-dir", "", "<path>", "optional override for SDK root (default <BEDD_HOME>\\sdk)"),
                Flag.Bool("force", "", "re-download and overwrite existing components"),
            ],
            Examples =
            [
                "android vm setup",
                "android vm setup --api 35 --json",
                "android vm setup --playstore",
            ],
            Run = VmSetup,
        });

        Registry.Register(new Command
        {
            Path = "android vm images",
            Summary = "list installed Android emulator system images",
            Description = "Scans the local Android SDK's system-images directory and lists available emulator images.",
            Examples = ["android vm images", "android vm images --json"],
            Run = VmImages,
        });

        Registry.Register(new Command
        {
            Path = "android vm list",
            Aliases = ["ls"],
            Summary = "list BeDD-managed Android virtual devices (AVDs)",
            Description = "Lists AVDs under BEDD_ANDROID_AVD_HOME (or <BeDD>\\avd) and shows which ones are currently running.",
            Examples = ["android vm list", "android vm ls --json"],
            Run = VmList,
        });

        Registry.Register(new Command
        {
            Path = "android vm create",
            Summary = "create a BeDD-managed Android virtual device (AVD)",
            Args = "<name>",
            MinArgs = 1,
            MaxArgs = 1,
            Description = "Creates a new AVD directory and config.ini using an installed Android SDK system image.",
            Flags =
            [
                Flag.Int("api", "", "<int>", "Android API level (0 = highest installed)", 0),
                Flag.Bool("playstore", "", "prefer a Google Play Store system image (default; required for genuine Play Store license check)"),
                Flag.Bool("no-playstore", "", "prefer a Google APIs image without Google Play Store"),
                Flag.Int("width", "", "<int>", "screen width in pixels", 1280),
                Flag.Int("height", "", "<int>", "screen height in pixels", 720),
                Flag.Int("ram", "", "<int>", "RAM size in MB", 3072),
                Flag.Int("disk", "", "<int>", "data partition size in MB", 8192),
                Flag.Int("cores", "", "<int>", "virtual CPU core count", 3),
                Flag.Bool("auto-setup", "", "download Android platform-tools, emulator, and system image if missing"),
            ],
            Examples =
            [
                "android vm create mc-test",
                "android vm create mc-play --api 35 --playstore --ram 4096 --json",
            ],
            Run = VmCreate,
        });

        Registry.Register(new Command
        {
            Path = "android vm config",
            Summary = "update hardware configuration of a stopped Android AVD",
            Args = "<name>",
            MinArgs = 1,
            MaxArgs = 1,
            Description = "Updates config.ini for a stopped BeDD-managed AVD while preserving unrelated settings.",
            Flags =
            [
                Flag.Int("ram", "", "<int>", "RAM size in MB (1024..32768, 0 = unchanged)", 0),
                Flag.Int("cores", "", "<int>", "virtual CPU core count (1..16, 0 = unchanged)", 0),
                Flag.Int("width", "", "<int>", "screen width in pixels (320..4096, 0 = unchanged)", 0),
                Flag.Int("height", "", "<int>", "screen height in pixels (320..4096, 0 = unchanged)", 0),
                Flag.String("gpu", "", "<mode>", "emulator GPU mode in config.ini (empty = unchanged)", ""),
            ],
            Examples =
            [
                "android vm config mc-test --ram 4096 --cores 4",
                "android vm config mc-test --width 1280 --height 720 --gpu host --json",
            ],
            Run = VmConfig,
        });

        Registry.Register(new Command
        {
            Path = "android vm start",
            Summary = "start an Android virtual device (AVD) and wait for boot",
            Args = "<name>",
            MinArgs = 1,
            MaxArgs = 1,
            Description =
                "Starts an AVD with -no-window or reuses a running windowless AVD. Waits for boot and\n" +
                "checks Google sign-in. Use android vm auth for interactive sign-in and android launch\n" +
                "for a BeDD Manager preview.",
            Flags =
            [
                Flag.Bool("headless", "", "accepted for compatibility; vm start always uses -no-window and starts no Manager"),
                Flag.Int("port", "", "<int>", "even emulator console port in 5554..5680 (0 = auto)", 0),
                Flag.String("gpu", "", "<mode>", "emulator GPU acceleration mode", "host"),
                Flag.Int("memory", "", "<int>", "runtime RAM override in MB (1024..32768, 0 = AVD default)", 0),
                Flag.Int("cores", "", "<int>", "runtime vCPU core count override (1..16, 0 = AVD default)", 0),
                Flag.Bool("wipe-data", "", "wipe userdata before booting"),
                Flag.Int("timeout", "", "<sec>", "boot timeout in seconds", 120),
                Flag.String("proxy", "", "<url|auto|none>", "HTTP proxy for the emulator (auto inherits BEDD_ANDROID_PROXY/HTTPS_PROXY/Windows proxy)", "auto"),
            ],
            Examples =
            [
                "android vm start mc-test --json",
                "android vm start mc-test --gpu host",
            ],
            Run = VmStart,
        });

        Registry.Register(new Command
        {
            Path = "android vm stop",
            Summary = "shut down a running Android emulator by serial or AVD name",
            Args = "<serial-or-avd>",
            MinArgs = 1,
            MaxArgs = 1,
            Description = "Sends `adb -s <serial> emu kill` and waits up to 15 s for the emulator to disappear.",
            Examples = ["android vm stop emulator-5554", "android vm stop mc-test"],
            Run = VmStop,
        });

        Registry.Register(new Command
        {
            Path = "android vm remove",
            Aliases = ["rm"],
            Summary = "delete a stopped BeDD-managed Android virtual device (AVD)",
            Args = "<name>",
            MinArgs = 1,
            MaxArgs = 1,
            Description = "Deletes the AVD's .ini file and .avd folder. Refuses to delete an AVD that is running.",
            Examples = ["android vm remove mc-test", "android vm rm mc-test"],
            Run = VmRemove,
        });

        Registry.Register(new Command
        {
            Path = "android vm auth",
            Summary = "check Google account authentication on an Android VM and temporarily reveal its window to sign in if needed",
            Args = "[<name>]",
            MaxArgs = 1,
            Description =
                "Checks whether a Google account (type=com.google) is signed in on the target Android VM\n" +
                "(without ever printing account emails). If none is signed in, temporarily reveals the\n" +
                "emulator window, opens Play Store or Google sign-in, waits for completion, and re-cloaks\n" +
                "the window. Pass --auto-window to temporarily restart a windowless VM with a window.",
            Flags =
            [
                Flag.String("serial", "s", "<id>", "running emulator serial (optional when AVD name is given or only one emulator is online)"),
                Flag.Int("timeout", "", "<sec>", "seconds to wait for interactive Google sign-in", 300),
                Flag.Bool("check-only", "", "only check authentication status without revealing the window or opening sign-in"),
                Flag.Bool("auto-window", "", "temporarily restart a windowless VM for sign-in and switch back to -no-window after success"),
                Flag.String("gpu", "", "<mode>", "GPU mode if starting/restarting the VM", "host"),
                Flag.Int("memory", "", "<int>", "runtime RAM override in MB if starting/restarting the VM", 0),
                Flag.Int("cores", "", "<int>", "runtime vCPU override if starting/restarting the VM", 0),
                Flag.String("proxy", "", "<url|auto|none>", "HTTP proxy if starting/restarting the VM", "auto"),
            ],
            Examples =
            [
                "android vm auth mc-test --json",
                "android vm auth --check-only --json",
                "android vm auth mc-test --auto-window",
            ],
            Run = VmAuth,
        });
    }

    private static int VmSetup(Ctx ctx)
    {
        int api = ctx.Int("api") ?? 0;
        if (api < 0)
            throw CliError.Usage("--api must be 0 or a positive API level");
        bool noPlaystore = ctx.Bool("no-playstore");
        if (noPlaystore && ctx.Bool("playstore"))
            throw CliError.Usage("pass either --playstore or --no-playstore, not both");
        bool playstore = !noPlaystore;
        bool skipImage = ctx.Bool("skip-image");
        string? rawSdkDir = ctx.String("sdk-dir")?.Trim();
        string? sdkDir = string.IsNullOrWhiteSpace(rawSdkDir) ? null : rawSdkDir;
        bool force = ctx.Bool("force");

        var result = AndroidSdkInstaller.SetupVmEnvironment(
            new AndroidVmSetupOptions(sdkDir, api, playstore, skipImage, force),
            ctx.Notice);

        if (!result.Virtualization.WhpxAvailable && result.Virtualization.Hint is not null)
            ctx.Warn(result.Virtualization.Hint);

        var installedJson = new JsonArray();
        foreach (string c in result.InstalledComponents)
            installedJson.Add((JsonNode)c);

        var skippedJson = new JsonArray();
        foreach (string c in result.SkippedComponents)
            skippedJson.Add((JsonNode)c);

        var json = new JsonObject
        {
            ["sdkRoot"] = result.SdkRoot,
            ["adbPath"] = result.AdbPath,
            ["emulatorPath"] = result.EmulatorPath,
            ["systemImagePath"] = result.SystemImagePath,
            ["systemImageApi"] = result.SystemImageApi,
            ["systemImageTag"] = result.SystemImageTag,
            ["installed"] = installedJson,
            ["skipped"] = skippedJson,
            ["virtualization"] = new JsonObject
            {
                ["whpxAvailable"] = result.Virtualization.WhpxAvailable,
                ["summary"] = result.Virtualization.Summary,
                ["hint"] = result.Virtualization.Hint,
            },
        };

        return ctx.Render(json, [result.SdkRoot], w =>
        {
            w.WriteLine($"sdkRoot        {result.SdkRoot}");
            w.WriteLine($"adbPath        {result.AdbPath}");
            w.WriteLine($"emulatorPath   {result.EmulatorPath}");
            if (!string.IsNullOrWhiteSpace(result.SystemImagePath))
            {
                string apiText = result.SystemImageApi is int a ? a.ToString(CultureInfo.InvariantCulture) : "-";
                string tagText = result.SystemImageTag ?? "-";
                w.WriteLine($"systemImage    {result.SystemImagePath} (API {apiText}, {tagText})");
            }
            w.WriteLine($"virtualization {result.Virtualization.Summary}");

            var rows = new List<IReadOnlyList<string>>(result.InstalledComponents.Count + result.SkippedComponents.Count);
            foreach (string c in result.InstalledComponents)
                rows.Add([c, "installed"]);
            foreach (string c in result.SkippedComponents)
                rows.Add([c, "skipped"]);
            if (rows.Count > 0)
                Ctx.Table(w, ["COMPONENT", "STATUS"], rows);
        });
    }

    private static int VmImages(Ctx ctx)
    {
        var vm = new AndroidVmManager();
        var images = vm.ListSystemImages();
        var json = new JsonArray();
        foreach (var img in images)
        {
            json.Add((JsonNode)new JsonObject
            {
                ["api"] = img.ApiLevel,
                ["tag"] = img.Tag,
                ["abi"] = img.Abi,
                ["path"] = img.RelativePath,
                ["fullPath"] = img.FullPath,
            });
        }
        return ctx.Render(json, images.Select(i => i.RelativePath), w =>
        {
            if (images.Count == 0)
            {
                ctx.Notice("no Android system images found");
                return;
            }
            Ctx.Table(w, ["API", "TAG", "ABI", "PATH"], images.Select(i => (IReadOnlyList<string>)
            [
                i.ApiLevel.ToString(CultureInfo.InvariantCulture),
                i.Tag,
                i.Abi,
                i.RelativePath,
            ]));
        });
    }

    private static int VmList(Ctx ctx)
    {
        var vm = new AndroidVmManager();
        var avds = vm.ListAvds();
        var json = new JsonArray();
        foreach (var a in avds)
            json.Add((JsonNode)AvdToJson(a));

        return ctx.Render(json, avds.Select(a => a.Name), w =>
        {
            if (avds.Count == 0)
            {
                ctx.Notice("no Android AVDs found");
                return;
            }
            Ctx.Table(w, ["NAME", "API", "TAG", "ABI", "SIZE", "RAM_MB", "RUNNING"], avds.Select(a => (IReadOnlyList<string>)
            [
                a.Name,
                a.ApiLevel > 0 ? a.ApiLevel.ToString(CultureInfo.InvariantCulture) : "-",
                a.Tag.Length > 0 ? a.Tag : "-",
                a.Abi.Length > 0 ? a.Abi : "-",
                a.Width > 0 && a.Height > 0 ? $"{a.Width}x{a.Height}" : "-",
                a.RamMb > 0 ? a.RamMb.ToString(CultureInfo.InvariantCulture) : "-",
                a.RunningSerial ?? "-",
            ]));
        });
    }

    private static int VmCreate(Ctx ctx)
    {
        string name = ctx.Arg(0)!.Trim();
        int api = ctx.Int("api") ?? 0;
        if (api < 0)
            throw CliError.Usage("--api must be 0 or a positive API level");
        bool noPlayStore = ctx.Bool("no-playstore");
        if (noPlayStore && ctx.Bool("playstore"))
            throw CliError.Usage("pass either --playstore or --no-playstore, not both");
        bool playStore = !noPlayStore;
        int width = ctx.Int("width") ?? 1280;
        int height = ctx.Int("height") ?? 720;
        int ram = ctx.Int("ram") ?? 3072;
        int disk = ctx.Int("disk") ?? 8192;
        int cores = ctx.Int("cores") ?? 3;
        bool autoSetup = ctx.Bool("auto-setup");

        var vm = new AndroidVmManager();
        if (autoSetup && (AndroidVmManager.FindAndroidSdkPath() is null || vm.ListSystemImages().Count == 0))
        {
            var setup = AndroidSdkInstaller.SetupVmEnvironment(
                new AndroidVmSetupOptions(ApiLevel: api, PlayStore: playStore),
                ctx.Notice);
            if (!setup.Virtualization.WhpxAvailable && setup.Virtualization.Hint is not null)
                ctx.Warn(setup.Virtualization.Hint);
            vm = new AndroidVmManager(sdkPath: setup.SdkRoot);
        }
        var created = vm.CreateAvd(new AndroidVmCreateOptions(name, api, playStore, width, height, ram, disk, cores));
        var json = AvdToJson(created);
        return ctx.Render(json, [created.Name], w =>
        {
            w.WriteLine($"name    {created.Name}");
            w.WriteLine($"api     {created.ApiLevel}");
            w.WriteLine($"tag     {created.Tag}");
            w.WriteLine($"abi     {created.Abi}");
            w.WriteLine($"size    {created.Width}x{created.Height}");
            w.WriteLine($"ramMb   {created.RamMb}");
            w.WriteLine($"cores   {created.Cores}");
            w.WriteLine($"dir     {created.AvdDir}");
        });
    }

    private static int VmConfig(Ctx ctx)
    {
        string name = ctx.Arg(0)!.Trim();
        int ram = ctx.Int("ram") ?? 0;
        if (ram < 0)
            throw CliError.Usage("--ram must be 0 (unchanged) or between 1024 and 32768");
        int cores = ctx.Int("cores") ?? 0;
        if (cores < 0)
            throw CliError.Usage("--cores must be 0 (unchanged) or between 1 and 16");
        int width = ctx.Int("width") ?? 0;
        if (width < 0)
            throw CliError.Usage("--width must be 0 (unchanged) or between 320 and 4096");
        int height = ctx.Int("height") ?? 0;
        if (height < 0)
            throw CliError.Usage("--height must be 0 (unchanged) or between 320 and 4096");
        string gpu = ctx.String("gpu") ?? "";

        var vm = new AndroidVmManager();
        var updated = vm.UpdateAvdConfig(
            name,
            ramMb: ram > 0 ? ram : null,
            cores: cores > 0 ? cores : null,
            width: width > 0 ? width : null,
            height: height > 0 ? height : null,
            gpuMode: gpu.Length > 0 ? gpu : null);

        string configPath = Path.Combine(updated.AvdDir, "config.ini");
        var json = new JsonObject
        {
            ["name"] = updated.Name,
            ["ramMb"] = updated.RamMb,
            ["cores"] = updated.Cores,
            ["width"] = updated.Width,
            ["height"] = updated.Height,
            ["gpuMode"] = updated.GpuMode,
            ["configPath"] = configPath,
        };
        return ctx.Render(json, [updated.Name], w =>
        {
            w.WriteLine($"name        {updated.Name}");
            w.WriteLine($"ramMb       {updated.RamMb}");
            w.WriteLine($"cores       {updated.Cores}");
            w.WriteLine($"width       {updated.Width}");
            w.WriteLine($"height      {updated.Height}");
            w.WriteLine($"gpuMode     {updated.GpuMode}");
            w.WriteLine($"configPath  {configPath}");
        });
    }

    private static int VmStart(Ctx ctx)
    {
        string name = ctx.Arg(0)!.Trim();
        var (headless, showWindow) = ResolveHeadless();
        int port = ctx.Int("port") ?? 0;
        if (port < 0)
            throw CliError.Usage("--port must be 0 (auto) or an even port in 5554..5680");
        string gpu = ctx.String("gpu") ?? "host";
        var (memory, cores) = ParseStartOverrides(ctx);
        bool wipeData = ctx.Bool("wipe-data");
        int timeout = ctx.Int("timeout") ?? 120;
        if (timeout <= 0)
            throw CliError.Usage("--timeout must be a positive number of seconds");
        string? proxy = ctx.String("proxy");

        var adb = new AdbClient();
        var vm = new AndroidVmManager(adb);
        var started = vm.StartAvd(new AndroidVmStartOptions(name, headless, port, gpu, wipeData, timeout, proxy, memory, cores, ShowWindow: showWindow), ctx.Notice);
        CheckVmForLaunch(adb, started.Serial, started.AvdName);
        return RenderVmStart(ctx, started);
    }

    internal static int RenderVmStart(Ctx ctx, AndroidVmStartResult started)
    {
        var json = new JsonObject
        {
            ["avd"] = started.AvdName,
            ["serial"] = started.Serial,
            ["consolePort"] = started.ConsolePort,
            ["emulatorPid"] = started.EmulatorPid,
            ["reused"] = started.Reused,
        };
        return ctx.Render(json, [started.Serial], w =>
        {
            w.WriteLine($"avd       {started.AvdName}");
            w.WriteLine($"serial    {started.Serial}");
            w.WriteLine($"port      {started.ConsolePort}");
            w.WriteLine($"pid       {started.EmulatorPid}");
            w.WriteLine($"reused    {(started.Reused ? "true" : "false")}");
        });
    }

    private static int VmStop(Ctx ctx)
    {
        string target = ctx.Arg(0)!.Trim();
        var vm = new AndroidVmManager();
        vm.StopAvd(target);
        var json = new JsonObject
        {
            ["target"] = target,
            ["stopped"] = true,
        };
        return ctx.Render(json, [target], w => w.WriteLine($"stopped {target}"));
    }

    private static int VmRemove(Ctx ctx)
    {
        string name = ctx.Arg(0)!.Trim();
        var vm = new AndroidVmManager();
        vm.RemoveAvd(name);
        var json = new JsonObject
        {
            ["name"] = name,
            ["removed"] = true,
        };
        return ctx.Render(json, [name], w => w.WriteLine($"removed {name}"));
    }

    private static int VmAuth(Ctx ctx)
    {
        string avdArg = ctx.Arg(0)?.Trim() ?? "";
        string serial = ctx.String("serial")?.Trim() ?? "";
        int timeout = ctx.Int("timeout") ?? 300;
        if (timeout <= 0)
            throw CliError.Usage("--timeout must be a positive number of seconds");
        bool checkOnly = ctx.Bool("check-only");
        bool autoWindow = ctx.Bool("auto-window");
        string gpu = ctx.String("gpu") ?? "host";
        var (memory, cores) = ParseStartOverrides(ctx);
        string? proxy = ctx.String("proxy");

        var adb = new AdbClient();
        var vm = new AndroidVmManager(adb);
        var (resolvedSerial, avdName) = ResolveVmAuthTarget(ctx, adb, vm, avdArg, serial, checkOnly, gpu, proxy, memory, cores);
        serial = resolvedSerial;

        if (checkOnly)
        {
            var status = AndroidGoogleAuth.CheckStatus(adb, serial);
            var versionsJson = new JsonArray();
            foreach (string ver in status.LeviVersions)
                versionsJson.Add((JsonNode)ver);
            var checkJson = new JsonObject
            {
                ["serial"] = status.Serial,
                ["avd"] = avdName,
                ["authenticated"] = status.HasGoogleAccount,
                ["googleAccountCount"] = status.GoogleAccountCount,
                ["hasPlayStore"] = status.HasPlayStore,
                ["hasLeviLauncher"] = status.HasLeviLauncher,
                ["hasInstalledMinecraft"] = status.HasInstalledMinecraft,
                ["leviVersions"] = versionsJson,
            };
            return ctx.Render(checkJson, [status.Serial], w =>
            {
                Ctx.Table(w, ["SERIAL", "AVD", "AUTHENTICATED", "ACCOUNTS", "PLAY_STORE", "LEVI", "MINECRAFT", "LEVI_VERSIONS"],
                [
                    [
                        status.Serial,
                        avdName.Length > 0 ? avdName : "-",
                        status.HasGoogleAccount ? "true" : "false",
                        status.GoogleAccountCount.ToString(CultureInfo.InvariantCulture),
                        status.HasPlayStore ? "true" : "false",
                        status.HasLeviLauncher ? "true" : "false",
                        status.HasInstalledMinecraft ? "true" : "false",
                        status.LeviVersions.Count > 0 ? string.Join(",", status.LeviVersions) : "-",
                    ],
                ]);
            });
        }

        (serial, avdName, var result) = EnsureVmGoogleAuthenticated(
            ctx, adb, vm, serial, avdName, timeout, autoWindow, 0, gpu, proxy, memory, cores);

        var authJson = new JsonObject
        {
            ["serial"] = result.Serial,
            ["avd"] = avdName,
            ["authenticated"] = result.Authenticated,
            ["alreadyAuthenticated"] = result.AlreadyAuthenticated,
            ["windowWasRevealed"] = result.WindowWasRevealed,
            ["googleAccountCount"] = result.GoogleAccountCount,
            ["summary"] = result.Summary,
        };
        return ctx.Render(authJson, [result.Serial], w =>
        {
            w.WriteLine($"serial               {result.Serial}");
            w.WriteLine($"avd                  {(avdName.Length > 0 ? avdName : "-")}");
            w.WriteLine($"authenticated        {(result.Authenticated ? "true" : "false")}");
            w.WriteLine($"alreadyAuthenticated {(result.AlreadyAuthenticated ? "true" : "false")}");
            w.WriteLine($"windowWasRevealed    {(result.WindowWasRevealed ? "true" : "false")}");
            w.WriteLine($"googleAccountCount   {result.GoogleAccountCount}");
            w.WriteLine($"summary              {result.Summary}");
        });
    }

    private static (string Serial, string AvdName) ResolveVmAuthTarget(
        Ctx ctx,
        AdbClient adb,
        AndroidVmManager vm,
        string avdArg,
        string serial,
        bool checkOnly,
        string gpu,
        string? proxy,
        int memory,
        int cores)
    {
        if (serial.Length > 0)
            ValidateSerialMatchesMode(serial, AndroidTargetMode.Vm);

        if (avdArg.Length == 0)
        {
            var dev = ResolveOnlineDevice(adb, serial.Length > 0 ? serial : null, AndroidTargetMode.Vm);
            return (dev.Serial, QueryRunningAvdName(adb, dev.Serial));
        }

        var avd = vm.ListAvds().FirstOrDefault(a => a.Name.Equals(avdArg, StringComparison.OrdinalIgnoreCase));
        string? runningSerial = avd?.RunningSerial;
        if (string.IsNullOrEmpty(runningSerial))
        {
            foreach (var d in adb.ListDevices().Where(d => d.IsEmulator && d.State.Equals("device", StringComparison.OrdinalIgnoreCase)))
            {
                if (QueryRunningAvdName(adb, d.Serial).Equals(avdArg, StringComparison.OrdinalIgnoreCase))
                {
                    runningSerial = d.Serial;
                    break;
                }
            }
        }

        if (!string.IsNullOrEmpty(runningSerial))
        {
            if (serial.Length > 0 && !serial.Equals(runningSerial, StringComparison.OrdinalIgnoreCase))
                throw CliError.Conflict("ERR_SERIAL_MISMATCH",
                    $"AVD '{avdArg}' is running on {runningSerial}, which does not match --serial {serial}");
            return (runningSerial, avd?.Name ?? avdArg);
        }

        if (checkOnly)
            throw CliError.NotFound("ERR_DEVICE_NOT_FOUND", $"Android AVD '{avdArg}' is not running", $"{P} android vm auth {avdArg}");

        var started = vm.StartAvd(
            new AndroidVmStartOptions(avdArg, Headless: false, GpuMode: gpu, HttpProxy: proxy, MemoryMb: memory, Cores: cores, ShowWindow: true),
            ctx.Notice);
        if (serial.Length > 0 && !serial.Equals(started.Serial, StringComparison.OrdinalIgnoreCase))
            throw CliError.Conflict("ERR_SERIAL_MISMATCH",
                $"AVD '{started.AvdName}' is running on {started.Serial}, which does not match --serial {serial}");
        return (started.Serial, started.AvdName);
    }

    private static (string Serial, string AvdName, AndroidAuthResult Result) EnsureVmGoogleAuthenticated(
        Ctx ctx,
        IAdbClient adb,
        AndroidVmManager vm,
        string serial,
        string avdName,
        int timeoutSeconds,
        bool allowHeadlessRestart,
        int port,
        string gpu,
        string? proxy,
        int memory,
        int cores)
    {
        var result = AndroidGoogleAuth.EnsureAuthenticated(
            adb,
            new AndroidAuthOptions(serial, avdName, TimeoutSeconds: timeoutSeconds, Interactive: true),
            notice: ctx.Notice);

        if (!result.Authenticated &&
            !result.WindowWasRevealed &&
            result.Summary.Contains("headless", StringComparison.OrdinalIgnoreCase))
        {
            if (allowHeadlessRestart && avdName.Length > 0)
            {
                ctx.Notice($"restarting '{avdName}' with a desktop window for Google sign-in");
                vm.StopAvd(serial);
                var windowed = vm.StartAvd(
                    new AndroidVmStartOptions(avdName, Headless: false, ConsolePort: port, GpuMode: gpu, HttpProxy: proxy, MemoryMb: memory, Cores: cores, ShowWindow: true),
                    ctx.Notice);
                serial = windowed.Serial;
                avdName = windowed.AvdName;

                result = AndroidGoogleAuth.EnsureAuthenticated(
                    adb,
                    new AndroidAuthOptions(serial, avdName, TimeoutSeconds: timeoutSeconds, Interactive: true),
                    notice: ctx.Notice);

                if (result.Authenticated)
                {
                    ctx.Notice($"Google account verified on '{avdName}'; restarting with -no-window");
                    vm.StopAvd(serial);
                    var headless = vm.StartAvd(
                        new AndroidVmStartOptions(avdName, Headless: true, ConsolePort: port, GpuMode: gpu, HttpProxy: proxy, MemoryMb: memory, Cores: cores, ShowWindow: false),
                        ctx.Notice);
                    serial = headless.Serial;
                    avdName = headless.AvdName;
                    result = result with { Serial = serial, AvdName = avdName };
                }
            }
            else
            {
                throw CliError.Failure(
                    "ERR_GOOGLE_AUTH_HEADLESS",
                    result.Summary,
                    $"{P} android vm auth {(avdName.Length > 0 ? avdName : "<name>")} --auto-window");
            }
        }

        if (!result.Authenticated)
        {
            throw CliError.Failure(
                "ERR_GOOGLE_AUTH_REQUIRED",
                result.Summary,
                $"{P} android vm auth {(avdName.Length > 0 ? avdName : "--serial " + serial)}");
        }

        return (serial, avdName, result);
    }

    private static JsonObject AvdToJson(AndroidAvdInfo a) => new()
    {
        ["name"] = a.Name,
        ["api"] = a.ApiLevel,
        ["tag"] = a.Tag,
        ["abi"] = a.Abi,
        ["size"] = a.Width > 0 && a.Height > 0 ? $"{a.Width}x{a.Height}" : "",
        ["width"] = a.Width,
        ["height"] = a.Height,
        ["ramMb"] = a.RamMb,
        ["cores"] = a.Cores,
        ["gpuMode"] = a.GpuMode,
        ["iniPath"] = a.IniPath,
        ["avdDir"] = a.AvdDir,
        ["runningSerial"] = a.RunningSerial,
    };

    private static (int MemoryMb, int Cores) ParseStartOverrides(Ctx ctx)
    {
        int memory = ctx.Int("memory") ?? 0;
        if (memory < 0 || (memory > 0 && (memory < 1024 || memory > 32768)))
            throw CliError.Usage("--memory must be 0 (AVD default) or between 1024 and 32768 MB");
        int cores = ctx.Int("cores") ?? 0;
        if (cores < 0 || (cores > 0 && (cores < 1 || cores > 16)))
            throw CliError.Usage("--cores must be 0 (AVD default) or between 1 and 16");
        return (memory, cores);
    }

    private static (bool Headless, bool ShowWindow) ResolveHeadless() => (Headless: true, ShowWindow: false);

    internal static void CheckVmForLaunch(IAdbClient adb, string serial, string avdName, IEmulatorWindowController? window = null)
    {
        window ??= OperatingSystem.IsWindows() ? new Win32EmulatorWindowController() : NullEmulatorWindowController.Instance;
        if (window.FindWindow(serial, avdName) != 0)
            throw CliError.Conflict("ERR_AVD_WINDOWED",
                $"{serial} is already running with a GUI window. It cannot switch to -no-window without a restart.",
                "Stop the AVD when safe, then retry. BeDD has left it running.");

        if (AndroidGoogleAuth.ShouldGateLaunch(AndroidGoogleAuth.CheckStatus(adb, serial)))
            throw CliError.Failure("ERR_GOOGLE_AUTH_HEADLESS",
                $"No Google account is signed in on {serial}. Use android vm auth for interactive sign-in.",
                $"{P} android vm auth {(avdName.Length > 0 ? avdName : "--serial " + serial)} --auto-window");
    }

    private static string QueryRunningAvdName(AdbClient adb, string serial)
    {
        string name = SafeGetProp(adb, serial, "ro.boot.qemu.avd_name");
        if (name.Length > 0)
            return name;
        name = SafeGetProp(adb, serial, "ro.kernel.qemu.avd_name");
        if (name.Length > 0)
            return name;
        return adb.GetEmuAvdName(serial);
    }
}
