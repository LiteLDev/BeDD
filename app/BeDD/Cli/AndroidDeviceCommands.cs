using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Cli;

internal static partial class AndroidCommands
{
    private static void RegisterDeviceCommands()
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
    }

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
}
