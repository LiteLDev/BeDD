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
