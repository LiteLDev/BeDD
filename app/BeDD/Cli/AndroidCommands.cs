using System.Runtime.CompilerServices;
using System.Text;
using BeDD.Core;

namespace BeDD.Cli;

internal static partial class AndroidCommands
{
    private const string P = Dispatcher.ProgramName;
    private const string LeviLauncherPackage = "org.levimc.launcher";
    private const string MinecraftPackage = "com.mojang.minecraftpe";

    [ModuleInitializer]
    internal static void Register()
    {
        RegisterDeviceCommands();
        RegisterVmCommands();
        RegisterModCommands();
        RegisterSessionCommands();
    }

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

    private static string ResolveLabel(Ctx ctx) =>
        ctx.String("label") is { Length: > 0 } l ? l
        : Environment.GetEnvironmentVariable("BEDD_LABEL") is { Length: > 0 } e ? e
        : Launcher.CallerLabel(Environment.CurrentDirectory);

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

    private static string QuotePosixSingle(string s) => AdbClient.QuotePosixSingle(s);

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
