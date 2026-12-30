using BeDD.Core;
using System.Text.Json.Nodes;
using BeDD.Cli;

namespace BeDD.Tests;

public class DispatcherTests
{
    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = Dispatcher.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public void VmStartEmitsOneCompleteJsonLine()
    {
        var output = new StringWriter();
        var command = Registry.Find(["android", "vm", "start"]).Command!;
        var ctx = new Ctx(command, [], [], true, false, false, output, TextWriter.Null);
        Assert.Equal(0, AndroidCommands.RenderVmStart(ctx, new AndroidVmStartResult("vm", "emulator-5554", 5554, 42, true)));
        using var lines = new StringReader(output.ToString());
        var doc = JsonNode.Parse(lines.ReadLine()!)!;
        Assert.Null(lines.ReadLine());
        Assert.Equal("emulator-5554", (string?)doc["serial"]);
        Assert.True((bool)doc["reused"]!);
    }

    [Fact]
    public void VersionPrintsJson()
    {
        var (code, stdout, _) = Run("version", "--json");
        Assert.Equal(0, code);
        Assert.DoesNotContain('\n', stdout.TrimEnd());
        var doc = JsonNode.Parse(stdout)!;
        Assert.Equal(BuildInfo.GameVersion, (string?)doc["gameVersion"]);
        Assert.Equal(BuildInfo.Protocol, (int?)doc["protocol"]);
    }

    [Fact]
    public void DiagnosticsMaskEmailInJsonAndStderr()
    {
        var (_, output, error) = Run("unknown", "alice+phone@sub.example.org", "--json");
        Assert.DoesNotContain("alice", output + error);
        Assert.Contains("[email]", error);
        Assert.Contains("[email]", (string?)JsonNode.Parse(output)!["error"]!["message"]);
        Assert.Equal("vm@emulator-5554", Diagnostics.Redact("vm@emulator-5554"));
    }

    [Fact]
    public void StopAllRequiresScopeAndProtectsPhysicalDevices()
    {
        Assert.Equal((int)ExitCode.Usage, Run("stop", "--all", "--yes").Code);
        Assert.Equal((int)ExitCode.Usage, Run("stop", "--all", "--label", "x", "--force").Code);
        var device = new GameEndpoint { Instance = "android-device:123", Label = "smoke" };
        Assert.False(ProcessCommands.InScope(device, null, false));
        Assert.False(ProcessCommands.InScope(device, "smoke", false));
        Assert.True(ProcessCommands.InScope(device, "smoke", true));
        Assert.False(ProcessCommands.InScope(device, "other", true));
        Assert.False(ProcessCommands.InScope(null, "smoke", true));
        Assert.True(ProcessCommands.InScope(device with { Instance = "android-vm:emulator-5554" }, "smoke", false));
    }

    private static readonly GameEndpoint Proxy = new()
    {
        Pid = 42, Instance = "android-vm:demo@emulator-5554", Label = "smoke", Url = "ws://localhost:1234/v1",
        Token = "original", ProcessStartUtcTicks = 100, StartedAt = DateTimeOffset.UnixEpoch,
    };

    private static readonly ProcessCommands.Target ProxyTarget =
        new(Proxy.Pid, Proxy.Instance, @"C:\test\BeDD.exe", Proxy.ProcessStartUtcTicks, Proxy);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StopRefusesExitedReusedOrReplacedProxyEvenWithForce(bool force)
    {
        string? Check(long? ticks, string? exe, GameEndpoint ep) =>
            ProcessCommands.CheckIdentity(ProxyTarget, ticks, exe, ep, force, fallback: true);

        Assert.NotNull(Check(null, null, Proxy));
        Assert.NotNull(Check(101, ProxyTarget.Exe, Proxy)); // same image, one tick later
        Assert.NotNull(Check(100, @"C:\other\BeDD.exe", Proxy));
        Assert.NotNull(Check(100, ProxyTarget.Exe, Proxy with { Pid = 43 }));
        Assert.NotNull(Check(100, ProxyTarget.Exe, Proxy with { Token = "replacement" }));
        Assert.NotNull(Check(100, ProxyTarget.Exe, Proxy with { ProcessStartUtcTicks = 101 }));
        Assert.Null(Check(100, ProxyTarget.Exe, Proxy with { }));
    }

    [Fact]
    public void StopDetectsNewerProxyOnSameSerialAcrossLabels()
    {
        var newer = Proxy with { Pid = 43, Instance = "android-vm:emulator-5554", Label = "new",
            StartedAt = DateTimeOffset.UnixEpoch.AddSeconds(1) };
        Assert.True(ProcessCommands.HasReplacement(Proxy, [Proxy, newer]));
        Assert.False(ProcessCommands.HasReplacement(newer, [Proxy, newer]));
        Assert.False(ProcessCommands.HasReplacement(Proxy, [newer with { Instance = "android-vm:emulator-5556" }]));
    }

    [Fact]
    public void StopDryRunNeverInvokesCloseOrKillEvenWithForce()
    {
        var output = new StringWriter();
        var cmd = Registry.Find(["process", "stop"]).Command!;
        var (args, flags) = Dispatcher.Parse(cmd, ["--all", "--force", "--dry-run"]);
        var ctx = new Ctx(cmd, args, flags, true, false, false, output, TextWriter.Null);
        Assert.Equal(0, ProcessCommands.StopTargets(ctx, [ProxyTarget],
            (_, _) => throw new InvalidOperationException("preview attempted a stop")));
        var item = JsonNode.Parse(output.ToString())![0]!;
        Assert.True((bool)item["dryRun"]!);
        Assert.Equal(Proxy.Pid, (int)item["pid"]!);
        Assert.Null(item["stopped"]);
    }

    [Fact]
    public void StopUnresponsiveProxyRequiresExplicitForceForIncompleteRegistration()
    {
        var cmd = Registry.Find(["process", "stop"]).Command!;
        int Stop(params string[] options)
        {
            var (args, flags) = Dispatcher.Parse(cmd, [.. options]);
            var ctx = new Ctx(cmd, args, flags, true, false, false, TextWriter.Null, TextWriter.Null);
            return ProcessCommands.StopTargets(ctx, [ProxyTarget], (target, force) =>
                ProcessCommands.CheckIdentity(target, 100, target.Exe, null, force, fallback: true));
        }

        var error = Assert.Throws<CliError>(() => Stop("--pid", "42", "--yes"));
        Assert.Equal("ERR_STOP_FAILED", error.Code);
        Assert.Contains("--force", error.Message);
        Assert.Equal(0, Stop("--pid", "42", "--force"));

        var legacy = Proxy with { ProcessStartUtcTicks = null };
        var target = ProxyTarget with { Endpoint = legacy };
        Assert.NotNull(ProcessCommands.CheckIdentity(target, 100, target.Exe, legacy, force: false, fallback: true));
        Assert.Null(ProcessCommands.CheckIdentity(target, 100, target.Exe, legacy, force: true, fallback: true));
        Assert.NotNull(ProcessCommands.CheckIdentity(target, 101, target.Exe, legacy, force: true, fallback: true));
        Assert.NotNull(ProcessCommands.CheckIdentity(target, 100, target.Exe, null, force: true, fallback: true));
        var stale = legacy with { StartedAt = DateTimeOffset.MinValue };
        Assert.NotNull(ProcessCommands.CheckIdentity(target with { Endpoint = stale }, 100, target.Exe, stale,
            force: true, fallback: true));
    }

    [Fact]
    public void VersionQuietPrintsOnlyTheVersion()
    {
        var (code, stdout, _) = Run("version", "-q");
        Assert.Equal(0, code);
        Assert.Equal(BuildInfo.Version, stdout.Trim());
    }

    [Fact]
    public void UnknownCommandIsAUsageError()
    {
        var (code, _, stderr) = Run("frobnicate", "now");
        Assert.Equal((int)ExitCode.Usage, code);
        Assert.Contains("unknown command", stderr);
        Assert.Contains("hint: BeDD.exe help", stderr);
    }

    [Fact]
    public void UsageErrorWithJsonPrintsAnErrorDocument()
    {
        var (code, stdout, _) = Run("version", "--bogus", "--json");
        Assert.Equal((int)ExitCode.Usage, code);
        var err = JsonNode.Parse(stdout)!["error"]!;
        Assert.Equal("ERR_USAGE", (string?)err["code"]);
    }

    [Fact]
    public void HelpListsTopLevelCommands()
    {
        var (code, stdout, _) = Run("help");
        Assert.Equal(0, code);
        Assert.Contains("version", stdout);
    }

    [Fact]
    public void ParseHandlesValueFormsAndNegation()
    {
        var cmd = new Command
        {
            Path = "test parse",
            Summary = "test",
            MaxArgs = 5,
            Flags =
            [
                Flag.String("name", "n", "<name>", "a name"),
                Flag.Int("slot", "", "<n>", "a slot", 1),
                Flag.Bool("force", "f", "force"),
                Flag.Strings("env", "", "<k=v>", "env"),
            ],
            Run = _ => 0,
        };
        var (pos, flags) = Dispatcher.Parse(cmd,
            ["a", "--name=x", "-n", "y", "--slot", "3", "--no-force", "--env", "A=1", "--env", "B=2", "--", "--literal"]);
        Assert.Equal(["a", "--literal"], pos);
        Assert.Equal("y", flags["name"][^1]);
        Assert.Equal("3", flags["slot"][^1]);
        Assert.Equal("false", flags["force"][^1]);
        Assert.Equal(["A=1", "B=2"], flags["env"]);
    }

    [Fact]
    public void ParseRejectsBadInt()
    {
        var cmd = new Command
        {
            Path = "test int",
            Summary = "test",
            Flags = [Flag.Int("slot", "", "<n>", "a slot")],
            Run = _ => 0,
        };
        var e = Assert.Throws<CliError>(() => Dispatcher.Parse(cmd, ["--slot", "two"]));
        Assert.Equal(ExitCode.Usage, e.Exit);
    }
}
