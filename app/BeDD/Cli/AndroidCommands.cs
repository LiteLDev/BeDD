using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using BeDD.Core;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace BeDD.Cli;

internal static class AndroidCommands
{
    private const string P = Dispatcher.ProgramName;
    private const string LeviLauncherPackage = "org.levimc.launcher";
    private const string MinecraftPackage = "com.mojang.minecraftpe";

    [ModuleInitializer]
    internal static void Register()
    {
        Registry.Register(new Command
        {
            Path = "android devices",
            Aliases = ["ls"],
            Summary = "list Android VMs (emulators) and physical devices connected via ADB",
            Description =
                "Runs `adb devices -l` and prints each attached Android target with its mode (vm/device),\n" +
                "transport (emulator/usb/tcpip), state, and model. Pass --probe to also query Android\n" +
                "version, ABI, installed Minecraft/LeviLauncher packages, and any running native BeDD mod.",
            Flags =
            [
                Flag.String("mode", "", "<auto|vm|device>", "filter by target mode: auto (all), vm (emulators), or device (physical)", "auto"),
                Flag.Bool("probe", "", "query Android version, ABI, installed MC/LeviLauncher packages, and native BeDD endpoint"),
            ],
            Examples =
            [
                "android devices",
                "android devices --mode vm --json",
                "android devices --mode device --probe --json",
            ],
            Run = Devices,
        });

        Registry.Register(new Command
        {
            Path = "android connect",
            Summary = "connect to a wireless physical Android device over ADB TCP/IP",
            Args = "<host:port>",
            MinArgs = 1,
            MaxArgs = 1,
            Description = "Runs `adb connect <host:port>` for a wireless debugging or TCP/IP Android device.",
            Examples = ["android connect 192.168.1.50:5555", "android connect 192.168.1.50:41234 --json"],
            Run = Connect,
        });

        Registry.Register(new Command
        {
            Path = "android pair",
            Summary = "pair with an Android 11+ wireless debugging device",
            Args = "<host:port> <code>",
            MinArgs = 2,
            MaxArgs = 2,
            Description = "Runs `adb pair <host:port> <code>` to pair with an Android 11+ wireless debugging target.",
            Examples = ["android pair 192.168.1.50:37000 123456"],
            Run = Pair,
        });

        Registry.Register(new Command
        {
            Path = "android disconnect",
            Summary = "disconnect one or all wireless ADB TCP/IP devices",
            Args = "[<host:port>]",
            MinArgs = 0,
            MaxArgs = 1,
            Description = "Runs `adb disconnect [<host:port>]` to disconnect a wireless ADB device (or all TCP/IP devices when omitted).",
            Examples = ["android disconnect 192.168.1.50:5555", "android disconnect"],
            Run = Disconnect,
        });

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
                "Starts a BeDD-managed AVD with the Android emulator (off-screen DWM-ready window by default\n" +
                "for 60 FPS Manager thumbnails; pass --headless for -no-window or --window to show on desktop)\n" +
                "and waits until sys.boot_completed=1. Reuses the emulator if it is already running.",
            Flags =
            [
                Flag.Bool("headless", "", "run without a GUI window (-no-window; uses binary JPEG stream in Manager)"),
                Flag.Bool("window", "", "show the emulator GUI window on the desktop on start"),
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
                "android vm start mc-test --window --gpu host",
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
                "the window. Pass --auto-window to temporarily restart a --headless VM with a window.",
            Flags =
            [
                Flag.String("serial", "s", "<id>", "running emulator serial (optional when AVD name is given or only one emulator is online)"),
                Flag.Int("timeout", "", "<sec>", "seconds to wait for interactive Google sign-in", 300),
                Flag.Bool("check-only", "", "only check authentication status without revealing the window or opening sign-in"),
                Flag.Bool("auto-window", "", "if the VM is running in --headless mode without a GUI window, temporarily restart it windowed to sign in and switch back to --headless"),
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

        Registry.Register(new Command
        {
            Path = "android mod install",
            Summary = "deploy or update the Android BeDD mod in LeviLauncher (or push a .levipack)",
            Description =
                "Deploys libbedd_android.so and manifest.json directly into LeviLauncher's per-version mods\n" +
                "directories and enables 'BeDD Android' in mods_config.json (auto-discovering from --from,\n" +
                "BEDD_ANDROID_MOD_DIR, mod\\android\\, bin\\android\\, or android\\build\\). With --download,\n" +
                "falls back to downloading the latest .levipack from GitHub Releases. Pass --levipack (or\n" +
                "--dest / --open-installer) for legacy .levipack push to /sdcard/Download.",
            Flags =
            [
                Flag.String("serial", "s", "<id>", "ADB device serial (default: the only online matching device)"),
                Flag.String("mode", "", "<auto|vm|device>", "filter target selection by mode: auto, vm, or device", "auto"),
                Flag.String("from", "", "<path>", "path to mod folder (libbedd_android.so + manifest.json) or .levipack (default: auto-discover)"),
                Flag.String("version", "", "<ver>", "install/update only a specific Minecraft version under LeviLauncher (default: all installed versions)"),
                Flag.Bool("force", "", "overwrite mod even if LeviLauncher is currently running"),
                Flag.Bool("download", "", "download latest .levipack from GitHub Releases if no local mod build is found"),
                Flag.String("repo", "", "<owner/repo>", "GitHub repository for --download", AndroidModDeploy.DefaultReleaseRepo),
                Flag.Bool("levipack", "", "legacy mode: push .levipack to /sdcard/Download instead of direct LeviLauncher mods deployment"),
                Flag.String("dest", "", "<remotePath>", "destination path on device for --levipack mode (default: /sdcard/Download/<filename>)"),
                Flag.Bool("open-installer", "", "open the pushed .levipack via android.intent.action.VIEW for LeviLauncher import"),
            ],
            Examples =
            [
                "android mod install --json",
                "android mod install --download --json",
                "android mod install --version 1.26.60.05 --force --json",
                "android mod install --levipack --mode vm --open-installer --json",
                "android mod install --serial R5CR123456A --from path\\to\\bedd_android-0.1.0-arm64-v8a.levipack",
            ],
            Run = ModInstall,
        });

        Registry.Register(new Command
        {
            Path = "android launch",
            Summary = "start/attach an Android VM or physical device target and print its BeDD endpoint",
            Description =
                "Unified one-shot entry point for both Android VM (emulator) and physical device targets.\n" +
                "In VM mode, starts or reuses an AVD; optionally syncs the Android BeDD mod and launches\n" +
                "LeviLauncher or Minecraft, auto-discovers a native Android BeDD mod endpoint for hybrid\n" +
                "mode, spawns a detached `BeDD.exe android proxy`, and prints its standard GameEndpoint.",
            Flags =
            [
                Flag.String("mode", "", "<auto|vm|device>", "target mode: auto, vm (emulator), or device (physical)", "auto"),
                Flag.String("avd", "", "<name>", "AVD name to start or reuse (implies --mode vm)"),
                Flag.String("serial", "s", "<id>", "explicit ADB device serial"),
                Flag.Bool("headless", "", "run emulator without a GUI window (-no-window; uses binary JPEG stream in Manager, VM mode)"),
                Flag.Bool("window", "", "show the emulator GUI window on the desktop on start (VM mode)"),
                Flag.Int("port", "", "<int>", "even emulator console port in 5554..5680 (0 = auto, VM mode)", 0),
                Flag.String("gpu", "", "<mode>", "emulator GPU acceleration mode (VM mode)", "host"),
                Flag.Int("memory", "", "<int>", "runtime RAM override in MB (1024..32768, 0 = AVD default, VM mode)", 0),
                Flag.Int("cores", "", "<int>", "runtime vCPU core count override (1..16, 0 = AVD default, VM mode)", 0),
                Flag.String("proxy", "", "<url|auto|none>", "HTTP proxy for the emulator (auto inherits BEDD_ANDROID_PROXY/HTTPS_PROXY/Windows proxy)", "auto"),
                Flag.String("app", "", "<auto|levilauncher|minecraft|none>", "app to launch before attaching", "none"),
                Flag.String("version", "", "<ver>", "LeviLauncher Minecraft version directory to launch directly via native shortcut (e.g. 1.26.66.1; implies --app levilauncher)"),
                Flag.Bool("no-mod-sync", "", "skip automatic Android mod deployment/update before launching LeviLauncher"),
                Flag.String("mc-version", "", "<ver>", "optional Minecraft version filter for automatic mod sync"),
                Flag.Bool("auto-auth", "", "if a --headless VM requires Google sign-in, temporarily restart windowed to authenticate then restart --headless"),
                Flag.Int("auth-timeout", "", "<sec>", "seconds to wait if interactive Google sign-in is triggered", 300),
                Flag.Bool("auto-discover", "", "auto-discover native BeDD Android mod endpoint via logcat or bedd_run.json"),
                Flag.Int("discover-timeout", "", "<sec>", "seconds to wait for native mod discovery (default 25 with LeviLauncher, 10 with Minecraft, else 0)"),
                Flag.Int("remote-port", "", "<port>", "device TCP port of a native Android BeDD WS server (explicit hybrid mode)"),
                Flag.String("remote-token", "", "<token>", "auth token for the native Android BeDD WS server"),
                Flag.Int("render-distance", "", "<chunks>", "initial Minecraft render distance to apply when native mod connects (2..128, 0 = unchanged)", 0),
                Flag.Bool("stop-vm-on-close", "", "shut down the emulator when the proxy closes or is stopped"),
                Flag.Bool("stop-app-on-close", "", "force-stop the launched app when the proxy closes or is stopped"),
                Flag.Bool("auto-setup", "", "download Android platform-tools, emulator, and system image if missing (VM mode)"),
                Flag.Bool("no-manager", "", "do not start the BeDD manager window automatically"),
                Flag.String("label", "", "<text>", "label recorded in the endpoint (default: BEDD_LABEL, else caller folder)"),
            ],
            Examples =
            [
                "android launch --mode vm --avd mc-test --app auto --auto-discover --stop-vm-on-close --json",
                "android launch --mode device --app levilauncher --auto-discover --json",
                "android launch --serial emulator-5554 --label smoke --json",
            ],
            Run = Launch,
        });

        Registry.Register(new Command
        {
            Path = "android attach",
            Summary = "start a detached Android ADB bridge proxy and print its endpoint",
            Description =
                "Spawns a detached `BeDD.exe android proxy` process for an Android VM or physical device,\n" +
                "waits up to 15 s for its discovery file (run\\<pid>.json), and prints its WebSocket\n" +
                "endpoint and token. With --remote-port or --auto-discover, runs in hybrid mode forwarding\n" +
                "mod ops over `adb forward` while serving ADB-native screenshot, UI, and input ops locally.",
            Flags =
            [
                Flag.String("serial", "s", "<id>", "ADB device serial (default: the only online matching device)"),
                Flag.String("mode", "", "<auto|vm|device>", "target mode filter: auto, vm (emulator), or device (physical)", "auto"),
                Flag.String("avd", "", "<name>", "AVD name recorded in the endpoint instance identifier"),
                Flag.Bool("auto-discover", "", "auto-discover native BeDD Android mod endpoint via logcat or bedd_run.json"),
                Flag.Int("remote-port", "", "<port>", "device TCP port of a native Android BeDD WS server (hybrid mode)"),
                Flag.String("remote-token", "", "<token>", "auth token for the native Android BeDD WS server"),
                Flag.Int("render-distance", "", "<chunks>", "initial Minecraft render distance to apply when native mod connects (2..128, 0 = unchanged)", 0),
                Flag.Bool("stop-vm-on-close", "", "shut down the emulator when the proxy closes or is stopped"),
                Flag.String("stop-app-on-close", "", "<pkg>", "Android package name to force-stop when the proxy closes"),
                Flag.String("label", "", "<text>", "label recorded in the endpoint (default: BEDD_LABEL, else caller folder)"),
            ],
            Examples =
            [
                "android attach --json",
                "android attach --mode device --auto-discover --label smoke --json",
                "android attach --mode vm --serial emulator-5554 --avd mc-test --stop-vm-on-close --json",
            ],
            Run = Attach,
        });

        Registry.Register(new Command
        {
            Path = "android proxy",
            Summary = "run an Android ADB bridge WebSocket server in the foreground",
            Description =
                "Hosts a local BeDD v2 WebSocket server on 127.0.0.1 backed by ADB (and optionally an\n" +
                "Android native BeDD WS server via --remote-port or --auto-discover). Registers\n" +
                "run\\<pid>.json and exits cleanly on `close` or Ctrl+C.",
            Flags =
            [
                Flag.String("serial", "s", "<id>", "ADB device serial (required)"),
                Flag.String("mode", "", "<auto|vm|device>", "target mode: auto, vm (emulator), or device (physical)", "auto"),
                Flag.String("avd", "", "<name>", "AVD name recorded in the endpoint instance identifier"),
                Flag.Bool("auto-discover", "", "auto-discover native BeDD Android mod endpoint via logcat or bedd_run.json"),
                Flag.Int("remote-port", "", "<port>", "device TCP port of a native Android BeDD WS server (hybrid mode)"),
                Flag.String("remote-token", "", "<token>", "auth token for the native Android BeDD WS server"),
                Flag.Int("render-distance", "", "<chunks>", "initial Minecraft render distance to apply when native mod connects (2..128, 0 = unchanged)", 0),
                Flag.Bool("stop-vm-on-close", "", "shut down the emulator when the proxy closes"),
                Flag.String("stop-app-on-close", "", "<pkg>", "Android package name to force-stop when the proxy closes"),
                Flag.String("label", "", "<text>", "label recorded in the endpoint"),
            ],
            Examples =
            [
                "android proxy --serial emulator-5554 --mode vm --avd mc-test",
                "android proxy --serial R5CR123456A --mode device --auto-discover",
            ],
            Run = Proxy,
        });
    }

    // --- device discovery & wireless ADB --------------------------------------------------------

    private static int Devices(Ctx ctx)
    {
        var mode = ParseTargetMode(ctx.String("mode"));
        bool probe = ctx.Bool("probe");
        var adb = new AdbClient();
        var devices = FilterByMode(adb.ListDevices(), mode);

        var rows = new List<(AdbDevice Device, string AndroidVersion, string Abi, bool HasMc, bool HasLevi, NativeModEndpoint? Native)>(devices.Count);
        var json = new JsonArray();
        foreach (var d in devices)
        {
            var obj = new JsonObject
            {
                ["serial"] = d.Serial,
                ["mode"] = d.TargetMode,
                ["transport"] = d.Transport,
                ["state"] = d.State,
                ["model"] = d.Model,
                ["product"] = d.Product,
                ["device"] = d.Device,
            };

            string androidVer = "";
            string abi = "";
            bool hasMc = false;
            bool hasLevi = false;
            NativeModEndpoint? native = null;

            if (probe)
            {
                if (d.State.Equals("device", StringComparison.OrdinalIgnoreCase))
                {
                    androidVer = SafeGetProp(adb, d.Serial, "ro.build.version.release");
                    abi = SafeGetProp(adb, d.Serial, "ro.product.cpu.abi");
                    hasMc = SafeHasPackage(adb, d.Serial, MinecraftPackage);
                    hasLevi = SafeHasPackage(adb, d.Serial, LeviLauncherPackage);
                    native = SafeDiscoverNativeEndpoint(adb, d.Serial);
                }
                obj["androidVersion"] = androidVer;
                obj["abi"] = abi;
                obj["packages"] = new JsonObject
                {
                    ["minecraft"] = hasMc,
                    ["leviLauncher"] = hasLevi,
                };
                obj["nativeEndpoint"] = native is null
                    ? null
                    : new JsonObject
                    {
                        ["port"] = native.Port,
                        ["token"] = native.Token,
                        ["pid"] = native.Pid,
                        ["source"] = native.Source,
                        ["runtime"] = native.Runtime,
                    };
            }

            rows.Add((d, androidVer, abi, hasMc, hasLevi, native));
            json.Add((JsonNode)obj);
        }

        return ctx.Render(json, devices.Select(d => d.Serial), w =>
        {
            if (devices.Count == 0)
            {
                ctx.Notice(mode == AndroidTargetMode.Auto
                    ? "no android devices attached"
                    : $"no android {ModeLabel(mode)} targets attached");
                return;
            }
            if (!probe)
            {
                Ctx.Table(w, ["SERIAL", "MODE", "TRANSPORT", "STATE", "MODEL", "PRODUCT", "DEVICE"],
                    rows.Select(r => (IReadOnlyList<string>)
                    [
                        r.Device.Serial,
                        r.Device.TargetMode,
                        r.Device.Transport,
                        r.Device.State,
                        r.Device.Model,
                        r.Device.Product,
                        r.Device.Device,
                    ]));
            }
            else
            {
                Ctx.Table(w, ["SERIAL", "MODE", "TRANSPORT", "STATE", "ANDROID", "ABI", "APPS", "NATIVE"],
                    rows.Select(r =>
                    {
                        var apps = new List<string>(2);
                        if (r.HasLevi) apps.Add("levilauncher");
                        if (r.HasMc) apps.Add("minecraft");
                        string appsStr = apps.Count > 0 ? string.Join(",", apps) : "-";
                        string nativeStr = r.Native is not null
                            ? $"tcp:{r.Native.Port} ({r.Native.Source})"
                            : "-";
                        return (IReadOnlyList<string>)
                        [
                            r.Device.Serial,
                            r.Device.TargetMode,
                            r.Device.Transport,
                            r.Device.State,
                            r.AndroidVersion.Length > 0 ? r.AndroidVersion : "-",
                            r.Abi.Length > 0 ? r.Abi : "-",
                            appsStr,
                            nativeStr,
                        ];
                    }));
            }
        });
    }

    private static int Connect(Ctx ctx)
    {
        string hostPort = ctx.Arg(0)!.Trim();
        var adb = new AdbClient();
        string output = adb.Connect(hostPort);
        var json = new JsonObject
        {
            ["ok"] = true,
            ["target"] = hostPort,
            ["output"] = output,
        };
        return ctx.Render(json, [hostPort], w => w.WriteLine(output.Length > 0 ? output : $"connected {hostPort}"));
    }

    private static int Pair(Ctx ctx)
    {
        string hostPort = ctx.Arg(0)!.Trim();
        string code = ctx.Arg(1)!.Trim();
        var adb = new AdbClient();
        string output = adb.Pair(hostPort, code);
        var json = new JsonObject
        {
            ["ok"] = true,
            ["target"] = hostPort,
            ["output"] = output,
        };
        return ctx.Render(json, [hostPort], w => w.WriteLine(output.Length > 0 ? output : $"paired {hostPort}"));
    }

    private static int Disconnect(Ctx ctx)
    {
        string hostPort = ctx.Arg(0)?.Trim() ?? "";
        var adb = new AdbClient();
        string output = adb.Disconnect(hostPort);
        var json = new JsonObject
        {
            ["ok"] = true,
            ["target"] = hostPort,
            ["output"] = output,
        };
        string[] ids = hostPort.Length > 0 ? [hostPort] : [];
        return ctx.Render(json, ids, w => w.WriteLine(
            output.Length > 0 ? output : (hostPort.Length > 0 ? $"disconnected {hostPort}" : "disconnected all")));
    }

    // --- Android VM (AVD / emulator) management -------------------------------------------------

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
        var (headless, showWindow) = ResolveHeadless(ctx);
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

        var vm = new AndroidVmManager();
        var started = vm.StartAvd(new AndroidVmStartOptions(name, headless, port, gpu, wipeData, timeout, proxy, memory, cores, ShowWindow: showWindow), ctx.Notice);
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
                    ctx.Notice($"Google account verified on '{avdName}'; restarting in --headless mode");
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

    // --- Android mod deployment -----------------------------------------------------------------

    private static int ModInstall(Ctx ctx)
    {
        var mode = ParseTargetMode(ctx.String("mode"));
        string? serial = ctx.String("serial");
        string? from = ctx.String("from");
        string dest = ctx.String("dest")?.Trim() ?? "";
        bool openInstaller = ctx.Bool("open-installer");
        bool levipackMode = ctx.Bool("levipack") || dest.Length > 0 || openInstaller;

        var adb = new AdbClient();
        var target = ResolveOnlineDevice(adb, serial, mode);

        if (levipackMode)
        {
            string sourcePath = FindAndroidModPackage(from);
            string remotePath = dest.Length > 0 ? dest : "/sdcard/Download/" + Path.GetFileName(sourcePath);

            ctx.Notice($"pushing {Path.GetFileName(sourcePath)} to {target.Serial}:{remotePath}");
            adb.Push(target.Serial, sourcePath, remotePath);

            bool opened = false;
            if (openInstaller)
            {
                string uri = "file://" + remotePath;
                var (exit, stdout, stderr) = adb.Shell(
                    target.Serial,
                    $"am start -a android.intent.action.VIEW -d {QuotePosixSingle(uri)}",
                    15000);
                opened = exit == 0 &&
                         !stderr.Contains("Error:", StringComparison.OrdinalIgnoreCase) &&
                         !stdout.Contains("Error:", StringComparison.OrdinalIgnoreCase);
                if (!opened)
                {
                    string detail = stderr.Trim().Length > 0 ? stderr.Trim() : stdout.Trim();
                    ctx.Warn($"failed to open installer intent on {target.Serial} (exit {exit}): {detail}");
                }
            }

            var legacyJson = new JsonObject
            {
                ["serial"] = target.Serial,
                ["mode"] = target.TargetMode,
                ["source"] = sourcePath,
                ["remotePath"] = remotePath,
                ["opened"] = opened,
            };
            return ctx.Render(legacyJson, [remotePath], w =>
            {
                w.WriteLine($"serial      {target.Serial}");
                w.WriteLine($"mode        {target.TargetMode}");
                w.WriteLine($"source      {sourcePath}");
                w.WriteLine($"remotePath  {remotePath}");
                w.WriteLine($"opened      {(opened ? "true" : "false")}");
            });
        }

        string? versionFilter = ctx.String("version")?.Trim();
        bool force = ctx.Bool("force");
        bool allowDownload = ctx.Bool("download");
        string? repo = ctx.String("repo")?.Trim();

        var report = AndroidModDeploy.EnsureCurrentOrThrow(
            adb,
            target.Serial,
            from: from,
            versionFilter: string.IsNullOrEmpty(versionFilter) ? null : versionFilter,
            force: force,
            allowDownload: allowDownload,
            repo: string.IsNullOrEmpty(repo) ? null : repo,
            notice: ctx.Notice);

        var versionsJson = new JsonArray();
        foreach (var v in report.Versions)
        {
            if (v.Action == "running")
                ctx.Warn($"LeviLauncher is running on {target.Serial}; skipped updating {v.GameVersion} (pass --force to overwrite)");
            versionsJson.Add((JsonNode)new JsonObject
            {
                ["gameVersion"] = v.GameVersion,
                ["action"] = v.Action,
                ["fromVersion"] = v.FromVersion,
                ["toVersion"] = v.ToVersion,
                ["remoteModDir"] = v.RemoteModDir,
            });
        }

        var json = new JsonObject
        {
            ["serial"] = target.Serial,
            ["mode"] = target.TargetMode,
            ["source"] = report.SourcePath,
            ["version"] = report.SourceVersion,
            ["downloaded"] = report.Downloaded,
            ["versions"] = versionsJson,
        };
        return ctx.Render(json, report.Versions.Select(v => v.GameVersion), w =>
        {
            w.WriteLine($"serial   {target.Serial}");
            w.WriteLine($"mode     {target.TargetMode}");
            w.WriteLine($"source   {report.SourcePath}");
            if (!string.IsNullOrWhiteSpace(report.SourceVersion))
                w.WriteLine($"version  {report.SourceVersion}");
            Ctx.Table(w, ["GAME_VERSION", "ACTION", "FROM", "TO", "REMOTE_DIR"],
                report.Versions.Select(v => (IReadOnlyList<string>)
                [
                    v.GameVersion,
                    v.Action,
                    v.FromVersion ?? "-",
                    v.ToVersion ?? "-",
                    v.RemoteModDir,
                ]));
        });
    }

    // --- Unified launch, attach, and proxy ------------------------------------------------------

    private static int Launch(Ctx ctx)
    {
        var mode = ParseTargetMode(ctx.String("mode"));
        string avdName = ctx.String("avd")?.Trim() ?? "";
        string serial = ctx.String("serial")?.Trim() ?? "";
        var (headless, showWindow) = ResolveHeadless(ctx);
        int port = ctx.Int("port") ?? 0;
        if (port < 0)
            throw CliError.Usage("--port must be 0 (auto) or an even port in 5554..5680");
        string gpu = ctx.String("gpu") ?? "host";
        var (memory, cores) = ParseStartOverrides(ctx);
        string? proxy = ctx.String("proxy");

        string appChoice = (ctx.String("app") ?? "none").Trim().ToLowerInvariant();
        if (appChoice is not ("none" or "auto" or "levilauncher" or "minecraft"))
            throw CliError.Usage($"--app must be auto, levilauncher, minecraft, or none, not '{appChoice}'");

        string? versionFlag = ctx.String("version")?.Trim();
        bool noModSync = ctx.Bool("no-mod-sync");
        string? mcVersion = ctx.String("mc-version")?.Trim();
        string? targetVersion = !string.IsNullOrWhiteSpace(versionFlag)
            ? versionFlag
            : (!string.IsNullOrWhiteSpace(mcVersion) ? mcVersion : null);
        bool hasVersionFlag = !string.IsNullOrWhiteSpace(versionFlag);
        if (hasVersionFlag && appChoice == "none")
            appChoice = "levilauncher";

        bool autoAuth = ctx.Bool("auto-auth");
        int authTimeout = ctx.Int("auth-timeout") ?? 300;
        if (authTimeout <= 0)
            throw CliError.Usage("--auth-timeout must be a positive number of seconds");
        bool noManager = ctx.Bool("no-manager");

        bool autoDiscover = ctx.Has("auto-discover") ? ctx.Bool("auto-discover") : hasVersionFlag;
        int? explicitDiscoverTimeout = ctx.Has("discover-timeout") ? ctx.Int("discover-timeout") : null;
        if (explicitDiscoverTimeout is < 0)
            throw CliError.Usage("--discover-timeout must be 0 or greater");

        int? remotePort = ctx.Int("remote-port");
        if (remotePort is <= 0)
            throw CliError.Usage("--remote-port must be a positive port number");
        string? remoteToken = ctx.String("remote-token");
        int? renderDistance = ParseRenderDistance(ctx);
        bool stopVmOnClose = ctx.Bool("stop-vm-on-close");
        bool stopAppOnClose = ctx.Bool("stop-app-on-close");

        if (avdName.Length > 0)
        {
            if (mode == AndroidTargetMode.Device)
                throw CliError.Usage("--avd cannot be used with --mode device");
            mode = AndroidTargetMode.Vm;
        }

        var adb = new AdbClient();
        var vm = new AndroidVmManager(adb);
        string effectiveMode;

        if (mode == AndroidTargetMode.Vm)
        {
            effectiveMode = "vm";
            if (ctx.Bool("auto-setup") && (AndroidVmManager.FindAndroidSdkPath() is null || vm.ListSystemImages().Count == 0))
            {
                var setup = AndroidSdkInstaller.SetupVmEnvironment(new AndroidVmSetupOptions(), ctx.Notice);
                if (!setup.Virtualization.WhpxAvailable && setup.Virtualization.Hint is not null)
                    ctx.Warn(setup.Virtualization.Hint);
                adb = new AdbClient(setup.AdbPath);
                vm = new AndroidVmManager(adb, sdkPath: setup.SdkRoot);
            }
            if (avdName.Length > 0)
            {
                if (serial.Length > 0 && !serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
                    throw CliError.Usage($"--mode vm requires an emulator-* serial, not '{serial}'");
                var started = vm.StartAvd(new AndroidVmStartOptions(avdName, headless, port, gpu, HttpProxy: proxy, MemoryMb: memory, Cores: cores, ShowWindow: showWindow), ctx.Notice);
                if (serial.Length > 0 && !serial.Equals(started.Serial, StringComparison.OrdinalIgnoreCase))
                    throw CliError.Conflict("ERR_SERIAL_MISMATCH",
                        $"AVD '{started.AvdName}' is running on {started.Serial}, which does not match --serial {serial}");
                serial = started.Serial;
                avdName = started.AvdName;
            }
            else if (serial.Length > 0)
            {
                var dev = ResolveOnlineDevice(adb, serial, AndroidTargetMode.Vm);
                serial = dev.Serial;
                avdName = QueryRunningAvdName(adb, serial);
            }
            else
            {
                var onlineEmus = adb.ListDevices()
                    .Where(d => d.IsEmulator && d.State.Equals("device", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (onlineEmus.Count == 1)
                {
                    serial = onlineEmus[0].Serial;
                    avdName = QueryRunningAvdName(adb, serial);
                    ctx.Notice($"reusing running emulator {serial}" + (avdName.Length > 0 ? $" ({avdName})" : ""));
                }
                else if (onlineEmus.Count > 1)
                {
                    throw CliError.Usage(
                        $"multiple Android emulators online ({string.Join(", ", onlineEmus.Select(d => d.Serial))}); pass --avd <name> or --serial <id>",
                        $"{P} android devices --mode vm");
                }
                else
                {
                    var avds = vm.ListAvds();
                    if (avds.Count == 0)
                        throw CliError.NotFound("ERR_NO_AVD", "no Android emulator is running and no AVD exists", $"{P} android vm create <name>");
                    if (avds.Count > 1)
                        throw CliError.Usage(
                            $"multiple Android AVDs exist ({string.Join(", ", avds.Select(a => a.Name))}); pass --avd <name>",
                            $"{P} android vm list");
                    var started = vm.StartAvd(new AndroidVmStartOptions(avds[0].Name, headless, port, gpu, HttpProxy: proxy, MemoryMb: memory, Cores: cores, ShowWindow: showWindow), ctx.Notice);
                    serial = started.Serial;
                    avdName = started.AvdName;
                }
            }
        }
        else
        {
            var dev = ResolveOnlineDevice(adb, serial.Length > 0 ? serial : null, mode);
            serial = dev.Serial;
            effectiveMode = dev.TargetMode;
            if (effectiveMode == "vm" && avdName.Length == 0)
                avdName = QueryRunningAvdName(adb, serial);
        }

        if (effectiveMode == "vm")
        {
            var authStatus = AndroidGoogleAuth.CheckStatus(adb, serial);
            if (AndroidGoogleAuth.ShouldGateLaunch(authStatus))
            {
                ctx.Notice("Google account not signed in on VM; starting interactive sign-in flow");
                (serial, avdName, _) = EnsureVmGoogleAuthenticated(
                    ctx, adb, vm, serial, avdName, authTimeout, autoAuth, port, gpu, proxy, memory, cores);
            }
        }

        string? launchedPkg = null;
        if (appChoice != "none")
        {
            launchedPkg = appChoice switch
            {
                "levilauncher" => LeviLauncherPackage,
                "minecraft" => MinecraftPackage,
                "auto" => adb.HasPackage(serial, LeviLauncherPackage)
                    ? LeviLauncherPackage
                    : adb.HasPackage(serial, MinecraftPackage)
                        ? MinecraftPackage
                        : throw CliError.NotFound("ERR_APP_NOT_FOUND",
                            $"neither {LeviLauncherPackage} nor {MinecraftPackage} is installed on {serial}"),
                _ => throw CliError.Usage($"unsupported --app value '{appChoice}'"),
            };
            if (string.Equals(launchedPkg, LeviLauncherPackage, StringComparison.Ordinal))
            {
                if (!noModSync)
                    SyncAndroidModBestEffort(ctx, adb, serial, targetVersion);
                var (launchKind, launchTarget) = AndroidGoogleAuth.LaunchLeviInstance(adb, serial, targetVersion, ctx.Notice);
                ctx.Notice($"launched {launchTarget} on {serial} via {launchKind}");
            }
            else
            {
                ctx.Notice($"starting {launchedPkg} on {serial}");
                adb.StartApp(serial, launchedPkg);
            }
        }

        int discoverTimeout = explicitDiscoverTimeout
            ?? (string.Equals(launchedPkg, LeviLauncherPackage, StringComparison.Ordinal)
                ? 25
                : (launchedPkg is not null ? 10 : 0));

        if (autoDiscover && remotePort is null)
        {
            var discovered = WaitForNativeEndpoint(adb, serial, discoverTimeout);
            if (discovered is { Port: > 0 })
            {
                remotePort = discovered.Port;
                if (string.IsNullOrEmpty(remoteToken) && !string.IsNullOrEmpty(discovered.Token))
                    remoteToken = discovered.Token;
                ctx.Notice($"discovered native BeDD endpoint on tcp:{discovered.Port} ({discovered.Source})");
            }
            else
            {
                ctx.Notice("no native BeDD mod endpoint discovered; launching in adb mode");
            }
        }

        string label = ResolveLabel(ctx);
        var childArgs = BuildProxyChildArgs(
            serial: serial,
            mode: effectiveMode,
            avdName: avdName,
            autoDiscover: autoDiscover,
            remotePort: remotePort,
            remoteToken: remoteToken,
            stopVmOnClose: stopVmOnClose && effectiveMode == "vm",
            stopAppOnClose: stopAppOnClose ? launchedPkg : null,
            label: label,
            renderDistance: renderDistance);

        if (!noManager && OperatingSystem.IsWindows())
            Launcher.EnsureManager(TimeSpan.FromSeconds(10), ctx.Notice);

        return SpawnDetachedProxyAndRender(ctx, serial, childArgs);
    }

    private static int Attach(Ctx ctx)
    {
        var mode = ParseTargetMode(ctx.String("mode"));
        string? serial = ctx.String("serial");
        string avdName = ctx.String("avd")?.Trim() ?? "";
        bool autoDiscover = ctx.Bool("auto-discover");
        int? remotePort = ctx.Int("remote-port");
        string? remoteToken = ctx.String("remote-token");
        int? renderDistance = ParseRenderDistance(ctx);
        bool stopVmOnClose = ctx.Bool("stop-vm-on-close");
        string? stopAppOnClose = ctx.String("stop-app-on-close")?.Trim();
        if (remotePort is <= 0)
            throw CliError.Usage("--remote-port must be a positive port number");

        var adb = new AdbClient();
        var target = ResolveOnlineDevice(adb, serial, mode);
        string effectiveMode = mode switch
        {
            AndroidTargetMode.Vm => "vm",
            AndroidTargetMode.Device => "device",
            _ => target.TargetMode,
        };

        string label = ResolveLabel(ctx);
        var childArgs = BuildProxyChildArgs(
            serial: target.Serial,
            mode: effectiveMode,
            avdName: avdName,
            autoDiscover: autoDiscover,
            remotePort: remotePort,
            remoteToken: remoteToken,
            stopVmOnClose: stopVmOnClose,
            stopAppOnClose: stopAppOnClose,
            label: label,
            renderDistance: renderDistance);

        return SpawnDetachedProxyAndRender(ctx, target.Serial, childArgs);
    }

    private static int Proxy(Ctx ctx)
    {
        string? serial = ctx.String("serial")?.Trim();
        if (string.IsNullOrWhiteSpace(serial))
            throw CliError.Usage("--serial <id> is required", $"{P} android proxy --help");

        var mode = ParseTargetMode(ctx.String("mode"));
        ValidateSerialMatchesMode(serial, mode);

        int? remotePort = ctx.Int("remote-port");
        if (remotePort is <= 0)
            throw CliError.Usage("--remote-port must be a positive port number");
        string? remoteToken = ctx.String("remote-token");
        int? renderDistance = ParseRenderDistance(ctx);
        string avdName = ctx.String("avd")?.Trim() ?? "";
        bool autoDiscover = ctx.Bool("auto-discover");
        bool stopVmOnClose = ctx.Bool("stop-vm-on-close");
        string? stopAppOnClose = ctx.String("stop-app-on-close")?.Trim();
        string label = ctx.String("label") ?? "";

        string targetMode = mode switch
        {
            AndroidTargetMode.Vm => "vm",
            AndroidTargetMode.Device => "device",
            _ => "",
        };

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        EventHandler exitHandler = (_, _) =>
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };

        Console.CancelKeyPress += cancelHandler;
        AppDomain.CurrentDomain.ProcessExit += exitHandler;
        try
        {
            if (!string.IsNullOrWhiteSpace(serial))
                StopExistingProxiesForSerial(serial, msg => ctx.Notice(msg), excludePid: Environment.ProcessId);

            RunProxyAsync(new AndroidProxyOptions
            {
                Serial = serial,
                TargetMode = targetMode,
                AvdName = avdName,
                AutoDiscover = autoDiscover,
                RemotePort = remotePort,
                RemoteToken = remoteToken,
                StopVmOnClose = stopVmOnClose,
                StopAppOnClose = string.IsNullOrEmpty(stopAppOnClose) ? null : stopAppOnClose,
                Label = label,
                Log = ctx.Verbose,
                InitialRenderDistance = renderDistance,
            }, cts.Token).GetAwaiter().GetResult();
            return (int)ExitCode.Ok;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            AppDomain.CurrentDomain.ProcessExit -= exitHandler;
        }
    }

    // --- helpers --------------------------------------------------------------------------------

    internal static AndroidTargetMode ParseTargetMode(string? raw)
    {
        string v = (raw ?? "auto").Trim().ToLowerInvariant();
        return v switch
        {
            "" or "auto" => AndroidTargetMode.Auto,
            "vm" or "emulator" => AndroidTargetMode.Vm,
            "device" or "physical" => AndroidTargetMode.Device,
            _ => throw CliError.Usage($"--mode must be auto, vm, or device, not '{raw}'"),
        };
    }

    internal static List<AdbDevice> FilterByMode(IEnumerable<AdbDevice> devices, AndroidTargetMode mode) =>
        mode switch
        {
            AndroidTargetMode.Vm => devices.Where(d => d.IsEmulator).ToList(),
            AndroidTargetMode.Device => devices.Where(d => !d.IsEmulator).ToList(),
            _ => devices.ToList(),
        };

    internal static void ValidateSerialMatchesMode(string serial, AndroidTargetMode mode)
    {
        bool isEmu = serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase);
        if (mode == AndroidTargetMode.Vm && !isEmu)
            throw CliError.Usage($"serial '{serial}' is not an emulator (emulator-*); pass --mode device or omit --mode");
        if (mode == AndroidTargetMode.Device && isEmu)
            throw CliError.Usage($"serial '{serial}' is an emulator; pass --mode vm or omit --mode");
    }

    internal static AdbDevice ResolveOnlineDevice(IAdbClient adb, string? serial, AndroidTargetMode mode)
    {
        string trimmed = (serial ?? "").Trim();
        if (trimmed.Length > 0)
        {
            ValidateSerialMatchesMode(trimmed, mode);
            var devices = adb.ListDevices();
            var match = devices.FirstOrDefault(d => d.Serial.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                if (!match.State.Equals("device", StringComparison.OrdinalIgnoreCase))
                    throw CliError.Failure("ERR_DEVICE_NOT_READY", $"Android device '{trimmed}' is in state '{match.State}' (expected 'device')");
                return match;
            }
            // If explicitly specified but not in list, reject clearly.
            throw CliError.NotFound("ERR_DEVICE_NOT_FOUND", $"Android device '{trimmed}' not found via adb", $"{P} android devices");
        }

        var online = FilterByMode(
            adb.ListDevices().Where(d => d.State.Equals("device", StringComparison.OrdinalIgnoreCase)),
            mode);

        if (online.Count == 0)
        {
            string kind = mode == AndroidTargetMode.Auto ? "Android device" : $"Android {ModeLabel(mode)} target";
            throw CliError.NotFound("ERR_NO_DEVICE", $"no online {kind} found via adb", $"{P} android devices");
        }
        if (online.Count > 1)
        {
            string kind = mode == AndroidTargetMode.Auto ? "Android devices" : $"Android {ModeLabel(mode)} targets";
            throw CliError.Usage(
                $"multiple {kind} online ({string.Join(", ", online.Select(d => d.Serial))}); pass --serial <id>",
                $"{P} android devices");
        }
        return online[0];
    }

    private static string ModeLabel(AndroidTargetMode mode) => mode switch
    {
        AndroidTargetMode.Vm => "vm",
        AndroidTargetMode.Device => "device",
        _ => "auto",
    };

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

    private static int? ParseRenderDistance(Ctx ctx)
    {
        int rd = ctx.Int("render-distance") ?? 0;
        if (rd == 0)
            return null;
        if (rd < 2 || rd > 128)
            throw CliError.Usage("--render-distance must be 0 (unchanged) or between 2 and 128 chunks");
        return rd;
    }

    private static (bool Headless, bool ShowWindow) ResolveHeadless(Ctx ctx)
    {
        bool window = ctx.Bool("window");
        bool headlessFlag = ctx.Bool("headless");
        if (window && headlessFlag)
            throw CliError.Usage("pass either --headless or --window, not both");
        return (headlessFlag, window);
    }

    private static string ResolveLabel(Ctx ctx) =>
        ctx.String("label") is { Length: > 0 } l ? l
        : Environment.GetEnvironmentVariable("BEDD_LABEL") is { Length: > 0 } e ? e
        : Launcher.CallerLabel(Environment.CurrentDirectory);

    private static List<string> BuildProxyChildArgs(
        string serial,
        string mode,
        string avdName,
        bool autoDiscover,
        int? remotePort,
        string? remoteToken,
        bool stopVmOnClose,
        string? stopAppOnClose,
        string label,
        int? renderDistance = null)
    {
        var childArgs = new List<string> { "android", "proxy", "--serial", serial };
        if (!string.IsNullOrWhiteSpace(mode))
            childArgs.AddRange(["--mode", mode]);
        if (!string.IsNullOrWhiteSpace(avdName))
            childArgs.AddRange(["--avd", avdName]);
        if (autoDiscover)
            childArgs.Add("--auto-discover");
        if (remotePort is int rp)
            childArgs.AddRange(["--remote-port", rp.ToString(CultureInfo.InvariantCulture)]);
        if (!string.IsNullOrEmpty(remoteToken))
            childArgs.AddRange(["--remote-token", remoteToken]);
        if (renderDistance is int rd && rd > 0)
            childArgs.AddRange(["--render-distance", rd.ToString(CultureInfo.InvariantCulture)]);
        if (stopVmOnClose)
            childArgs.Add("--stop-vm-on-close");
        if (!string.IsNullOrWhiteSpace(stopAppOnClose))
            childArgs.AddRange(["--stop-app-on-close", stopAppOnClose]);
        if (!string.IsNullOrEmpty(label))
            childArgs.AddRange(["--label", label]);
        return childArgs;
    }

    internal static bool IsAndroidProxyForSerial(string? instance, string serial)
    {
        if (string.IsNullOrWhiteSpace(instance) || string.IsNullOrWhiteSpace(serial))
            return false;
        return string.Equals(instance, "android-vm:" + serial, StringComparison.OrdinalIgnoreCase)
            || string.Equals(instance, "android-device:" + serial, StringComparison.OrdinalIgnoreCase);
    }

    internal static int StopExistingProxiesForSerial(
        string serial,
        Action<string>? notice = null,
        string? runDir = null,
        int? excludePid = null)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return 0;

        int stopped = 0;
        foreach (var ep in Discovery.List(prune: true, runDir: runDir))
        {
            if (ep.Pid == excludePid || !IsAndroidProxyForSerial(ep.Instance, serial))
                continue;

            try
            {
                using var client = GameClient.ConnectAsync(ep, TimeSpan.FromSeconds(1.5)).GetAwaiter().GetResult();
                client.CallAsync("close", TimeSpan.FromSeconds(1.5)).GetAwaiter().GetResult();
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);
                while (DateTime.UtcNow < deadline && Discovery.IsAlive(ep.Pid))
                    Thread.Sleep(50);
            }
            catch (Exception ex) when (ex is GameClientException or OperationCanceledException or IOException)
            {
            }

            if (Discovery.IsAlive(ep.Pid))
                Launcher.Kill(ep.Pid, TimeSpan.FromSeconds(3), runDir);

            if (!string.IsNullOrEmpty(ep.File))
            {
                try
                {
                    File.Delete(ep.File);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            notice?.Invoke($"replaced existing Android proxy for {serial} (pid {ep.Pid})");
            stopped++;
        }

        return stopped;
    }

    private static int SpawnDetachedProxyAndRender(Ctx ctx, string serial, List<string> childArgs)
    {
        StopExistingProxiesForSerial(serial, msg => ctx.Notice(msg));

        string self = Environment.ProcessPath ?? throw CliError.Failure("ERR_ATTACH", "cannot tell where BeDD.exe is");
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Environment.GetEnvironmentVariable("BEDD_HOME") is { Length: > 0 } beddHome)
            env["BEDD_HOME"] = beddHome;

        string argString = string.Join(' ', childArgs.Select(QuoteArg));
        string workDir = Path.GetDirectoryName(self) ?? Environment.CurrentDirectory;
        var (childPid, process) = Launcher.Start(self, argString, workDir, env, [], detached: true);

        GameEndpoint ep;
        using (process)
        {
            string runFile = Path.Combine(Paths.Run, childPid.ToString(CultureInfo.InvariantCulture) + ".json");
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            GameEndpoint? found = null;
            while (true)
            {
                if (Discovery.Read(runFile) is { } read && read.Pid == childPid)
                {
                    found = read;
                    break;
                }
                if (PInvoke.WaitForSingleObject(process, 0) == WAIT_EVENT.WAIT_OBJECT_0)
                {
                    PInvoke.GetExitCodeProcess(process, out uint code);
                    throw CliError.Failure("ERR_PROXY_EXITED",
                        $"android proxy (pid {childPid}) exited with code {code} before announcing its endpoint");
                }
                if (DateTime.UtcNow >= deadline)
                {
                    Launcher.Kill(childPid, TimeSpan.FromSeconds(3));
                    throw CliError.Failure("ERR_TIMEOUT",
                        $"android proxy (pid {childPid}) did not announce its endpoint within 15 s");
                }
                Thread.Sleep(100);
            }
            ep = found;
        }

        return ctx.Render(ep, DiscoveryJson.Default.GameEndpoint, [ep.Pid.ToString(CultureInfo.InvariantCulture)], w =>
        {
            w.WriteLine($"pid       {ep.Pid}");
            w.WriteLine($"instance  {ep.Instance}");
            w.WriteLine($"label     {ep.Label}");
            w.WriteLine($"url       {ep.Url}");
            w.WriteLine($"token     {ep.Token}");
        });
    }

    private static NativeModEndpoint? WaitForNativeEndpoint(IAdbClient adb, string serial, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(0, timeoutSeconds));
        while (true)
        {
            try
            {
                var found = adb.DiscoverNativeEndpoint(serial);
                if (found is { Port: > 0 })
                    return found;
            }
            catch (Exception)
            {
            }
            if (DateTime.UtcNow >= deadline)
                return null;
            Thread.Sleep(500);
        }
    }

    private static string FindAndroidModPackage(string? from)
    {
        if (!string.IsNullOrWhiteSpace(from))
        {
            string explicitPath = Path.GetFullPath(from.Trim());
            if (!File.Exists(explicitPath))
                throw CliError.NotFound("ERR_FILE_NOT_FOUND", $"Android mod package not found: '{explicitPath}'");
            return explicitPath;
        }

        var searchDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(exeDir))
                searchDirs.Add(Path.Combine(exeDir, "mod", "android"));
        }
        string baseDir = Path.Combine(AppContext.BaseDirectory, "mod", "android");
        if (!searchDirs.Contains(baseDir, StringComparer.OrdinalIgnoreCase))
            searchDirs.Add(baseDir);

        foreach (string dir in searchDirs)
        {
            if (!Directory.Exists(dir))
                continue;
            var match = Directory.EnumerateFiles(dir, "bedd_android-*.levipack")
                .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (match is not null)
                return Path.GetFullPath(match);
        }

        throw CliError.NotFound(
            "ERR_MOD_SOURCE",
            "found no bedd_android-*.levipack under mod\\android\\ next to BeDD.exe",
            $"{P} android mod install --from <path-to-levipack>");
    }

    private static void SyncAndroidModBestEffort(Ctx ctx, IAdbClient adb, string serial, string? mcVersion)
    {
        try
        {
            var report = AndroidModDeploy.EnsureCurrent(
                adb,
                serial,
                versionFilter: string.IsNullOrWhiteSpace(mcVersion) ? null : mcVersion,
                notice: ctx.Notice);

            if (report.SourcePath is null)
            {
                ctx.Warn("no local Android BeDD mod build found; skipping mod sync before launching LeviLauncher");
                return;
            }
            if (report.Versions.Count == 0)
            {
                ctx.Warn($"no LeviLauncher Minecraft versions found under {AndroidModDeploy.LeviMinecraftBaseDir} on {serial}; skipping mod sync");
                return;
            }
            foreach (var v in report.Versions)
            {
                switch (v.Action)
                {
                    case "installed":
                        ctx.Notice($"installed BeDD Android {v.ToVersion ?? "?"} for Minecraft {v.GameVersion}");
                        break;
                    case "updated":
                        ctx.Notice($"updated BeDD Android for Minecraft {v.GameVersion} ({v.FromVersion ?? "?"} -> {v.ToVersion ?? "?"})");
                        break;
                    case "enabled":
                        ctx.Notice($"enabled BeDD Android in mods_config.json for Minecraft {v.GameVersion}");
                        break;
                    case "running":
                        ctx.Warn($"LeviLauncher is running on {serial}; kept existing BeDD Android for Minecraft {v.GameVersion}");
                        break;
                    case "current":
                        ctx.Verbose($"BeDD Android {v.ToVersion ?? "?"} is current for Minecraft {v.GameVersion}");
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            ctx.Warn($"Android mod sync failed (continuing launch): {ex.Message}");
        }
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

    private static string SafeGetProp(IAdbClient adb, string serial, string prop)
    {
        try
        {
            return adb.GetProp(serial, prop);
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static bool SafeHasPackage(IAdbClient adb, string serial, string pkg)
    {
        try
        {
            return adb.HasPackage(serial, pkg);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static NativeModEndpoint? SafeDiscoverNativeEndpoint(IAdbClient adb, string serial)
    {
        try
        {
            return adb.DiscoverNativeEndpoint(serial);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string QuotePosixSingle(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static async Task RunProxyAsync(AndroidProxyOptions options, CancellationToken cancel)
    {
        await using var server = new AndroidProxyServer(options);
        await server.StartAsync(cancel).ConfigureAwait(false);
        try
        {
            await server.WaitForShutdownAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        await server.StopAsync().ConfigureAwait(false);
    }

    internal static string QuoteArg(string arg)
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
