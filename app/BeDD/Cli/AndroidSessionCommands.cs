using System.Globalization;
using System.Text.Json.Nodes;
using BeDD.Core;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace BeDD.Cli;

internal static partial class AndroidCommands
{
    private static void RegisterSessionCommands()
    {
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

    private static int? ParseRenderDistance(Ctx ctx)
    {
        int rd = ctx.Int("render-distance") ?? 0;
        if (rd == 0)
            return null;
        if (rd < 2 || rd > 128)
            throw CliError.Usage("--render-distance must be 0 (unchanged) or between 2 and 128 chunks");
        return rd;
    }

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

        ReadOnlySpan<char> rest;
        if (instance.StartsWith("android-vm:", StringComparison.OrdinalIgnoreCase))
            rest = instance.AsSpan("android-vm:".Length);
        else if (instance.StartsWith("android-device:", StringComparison.OrdinalIgnoreCase))
            rest = instance.AsSpan("android-device:".Length);
        else
            return false;

        if (rest.Equals(serial.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return true;

        int at = rest.LastIndexOf('@');
        return at > 0
            && !rest[..at].IsWhiteSpace()
            && rest[(at + 1)..].Equals(serial.AsSpan(), StringComparison.OrdinalIgnoreCase);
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
                client.CallAsync(new JsonObject
                {
                    ["op"] = "close",
                    ["proxyOnly"] = true,
                }, TimeSpan.FromSeconds(1.5)).GetAwaiter().GetResult();
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);
                while (DateTime.UtcNow < deadline && Discovery.IsAlive(ep.Pid))
                    Thread.Sleep(50);
            }
            catch (Exception ex) when (ex is GameClientException or OperationCanceledException or IOException)
            {
            }

            if (Discovery.IsAlive(ep.Pid))
                Launcher.Kill(ep.Pid, TimeSpan.FromSeconds(3), runDir);

            if (!string.IsNullOrEmpty(ep.File) && !Discovery.IsAlive(ep.Pid))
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
}
