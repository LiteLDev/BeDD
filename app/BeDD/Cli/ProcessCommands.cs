using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeDD.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;

namespace BeDD.Cli;

internal static class ProcessCommands
{
    [ModuleInitializer]
    internal static void Register()
    {
        Registry.Register(new Command
        {
            Path = "process list",
            Aliases = ["ls"],
            Summary = "list running BeDD games and servers with their WebSocket endpoints",
            Description =
                "Lists the games and servers whose mod announced its WebSocket endpoint (run\\<pid>.json).\n" +
                "--json prints each endpoint with its token: that is how a test finds the address to connect\n" +
                "to. --all also lists games of BeDD's instances that have not announced one (still loading, or\n" +
                "an older mod).",
            Flags = [Flag.Bool("all", "", "also list games under the instances folder without an endpoint")],
            Examples = ["ps", "ps --json", "process list --all"],
            Run = List,
        });
        Registry.Register(new Command
        {
            Path = "process stop",
            Summary = "stop the games of an instance (alias: stop)",
            Args = "[<instance>]",
            MaxArgs = 1,
            Description =
                "Kills the games of a BeDD instance (a folder name under the instances folder, or its path), the\n" +
                "game with --pid, or a scoped set with --all --label (or --force for all labels). Processes outside the\n" +
                "instances folder are never touched, unless --pid names one that announced a BeDD endpoint.\n" +
                "For an unresponsive Android proxy with incomplete registration, use --pid <pid> --force.\n" +
                "Even --force requires a matching process image and exact process start time.",
            Flags =
            [
                Flag.Int("pid", "", "<pid>", "stop this game"),
                Flag.Bool("all", "", "select games in this BeDD home; requires --label or --force unless previewing"),
                Flag.String("label", "", "<text>", "with --all, match the exact label (case-sensitive)"),
                Flag.Bool("force", "", "allow incomplete proxy registration; with --all, include all labels and unlabelled games"),
                Flag.Bool("include-devices", "", "with --all, also allow physical Android devices"),
                Flag.Bool("dry-run", "", "list matching targets without stopping them"),
                Flag.Bool("yes", "y", "do not ask before stopping every game"),
            ],
            Examples = ["stop 1.26.60.05-2", "stop --pid 12345", "stop --all --dry-run", "stop --all --label smoke --yes"],
            Run = Stop,
        });
    }

    // One running game or server: from its discovery file, or (status "loading") only its process.
    private sealed record Entry(GameEndpoint Endpoint, bool Announced);

    private static List<Entry> Running(bool all)
    {
        var list = Discovery.List(prune: true).Select(e => new Entry(e, true)).ToList();
        if (all)
        {
            var known = list.Select(e => e.Endpoint.Pid).ToHashSet();
            foreach (var g in Launcher.GamesUnder(Paths.Instances))
            {
                if (known.Contains(g.Pid))
                    continue;
                list.Add(new Entry(new GameEndpoint
                {
                    Pid = g.Pid,
                    Kind = "client",
                    Instance = Launcher.InstanceOf(g.Exe),
                    InstanceDir = Path.Combine(Paths.Instances, Launcher.InstanceOf(g.Exe)),
                }, false));
            }
        }
        return list;
    }

    private static int List(Ctx ctx)
    {
        var list = Running(ctx.Bool("all"));
        var json = new JsonArray();
        foreach (var e in list)
        {
            var node = (JsonObject)JsonSerializer.SerializeToNode(e.Endpoint, DiscoveryJson.Default.GameEndpoint)!;
            node["status"] = e.Announced ? "ready" : "loading";
            if (!e.Announced)
            {
                // Only what the process itself tells: no protocol or mod version known yet.
                node.Remove("protocol");
                node.Remove("modVersion");
            }
            json.Add((JsonNode)node);
        }
        return ctx.Render(json, list.Select(e => e.Endpoint.Pid.ToString(CultureInfo.InvariantCulture)), w =>
        {
            if (list.Count == 0)
            {
                ctx.Notice("no BeDD game runs");
                return;
            }
            Ctx.Table(w, ["PID", "INSTANCE", "LABEL", "URL"], list.Select(e => (IReadOnlyList<string>)
            [
                e.Endpoint.Pid.ToString(CultureInfo.InvariantCulture),
                e.Endpoint.Instance + (e.Endpoint.Kind == "server" ? " (server)" : ""),
                e.Endpoint.Label,
                e.Announced ? e.Endpoint.Url : "(loading)",
            ]));
        });
    }

    internal sealed record Target(int Pid, string Instance, string Exe, long? StartTicks, GameEndpoint? Endpoint);

    private static long? StartTicks(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static int Stop(Ctx ctx)
    {
        string? name = ctx.Arg(0);
        int? pid = ctx.Has("pid") ? ctx.Int("pid") : null;
        bool all = ctx.Bool("all");
        if ((name is not null ? 1 : 0) + (pid is not null ? 1 : 0) + (all ? 1 : 0) != 1)
            throw CliError.Usage("name one instance, --pid or --all", $"{Dispatcher.ProgramName} stop --help");

        bool dryRun = ctx.Bool("dry-run");
        string? label = ctx.String("label");
        bool force = ctx.Bool("force");
        bool devices = ctx.Bool("include-devices");
        if (!all && (label is not null || devices))
            throw CliError.Usage("--label and --include-devices require --all");
        if (force && !all && pid is null)
            throw CliError.Usage("--force requires --all or --pid");
        if (label is not null && (string.IsNullOrWhiteSpace(label) || force))
            throw CliError.Usage("use a non-empty --label or --force, never both");
        if (all && !dryRun && label is null && !force)
            throw CliError.Usage("stop --all requires --label <text> or --force; preview with --dry-run");

        var targets = new List<Target>();
        if (pid is int p)
            targets.Add(TargetForPid(p));
        else if (all)
        {
            var discovered = Discovery.List(prune: !dryRun);
            var seenPids = new HashSet<int>();
            foreach (var g in Launcher.GamesOf(Paths.Instances, anyUnder: true))
            {
                var ep = discovered.Find(e => e.Pid == g.Pid && e.InstanceDir.Length > 0);
                if (InScope(ep, label, devices) && seenPids.Add(g.Pid))
                    targets.Add(new Target(g.Pid, Launcher.InstanceOf(g.Exe), g.Exe, StartTicks(g.Pid), ep));
            }
            foreach (var ep in discovered)
            {
                if (ep.InstanceDir.Length == 0 &&
                    IsAndroidEndpoint(ep) && InScope(ep, label, devices) &&
                    Launcher.IsBeDDProcess(ep) && Launcher.ImagePath(ep.Pid) is { } exe &&
                    seenPids.Add(ep.Pid))
                {
                    targets.Add(new Target(ep.Pid, ep.Instance, exe, StartTicks(ep.Pid), ep));
                }
            }
            if (!dryRun && targets.Count > 0 && !ctx.Bool("yes") && !Confirm(ctx, $"stop {targets.Count} game(s): " +
                    string.Join(", ", targets.Select(t => $"{t.Instance} (pid {t.Pid})")) + "?"))
                throw new CliError(ExitCode.Declined, "ERR_DECLINED", "not stopped", $"{Dispatcher.ProgramName} stop --all --dry-run");
        }
        else
            targets.AddRange(TargetsForInstance(name!, dryRun));

        return StopTargets(ctx, targets, StopOne);
    }

    internal static int StopTargets(Ctx ctx, List<Target> targets, Func<Target, bool, string?> stop)
    {
        var json = new JsonArray();
        if (ctx.Bool("dry-run"))
        {
            foreach (var t in targets)
                json.Add((JsonNode)new JsonObject
                {
                    ["pid"] = t.Pid, ["instance"] = t.Instance, ["label"] = t.Endpoint?.Label, ["dryRun"] = true,
                });
            return ctx.Render(json, targets.Select(t => t.Pid.ToString(CultureInfo.InvariantCulture)), w =>
            {
                foreach (var t in targets)
                    w.WriteLine($"would stop {t.Instance} (pid {t.Pid}, label {t.Endpoint?.Label ?? "-"})");
                w.WriteLine($"{targets.Count} target(s), no processes stopped");
            });
        }
        var stopped = new List<string>();
        var failed = new List<string>();
        foreach (var t in targets)
        {
            string? error = stop(t, ctx.Bool("force"));
            bool ok = error is null;
            json.Add((JsonNode)new JsonObject { ["pid"] = t.Pid, ["instance"] = t.Instance, ["stopped"] = ok });
            if (ok)
            {
                stopped.Add(t.Pid.ToString(CultureInfo.InvariantCulture));
                ctx.Notice($"stopped {t.Instance} (pid {t.Pid})");
            }
            else
                failed.Add($"{t.Pid} ({error})");
        }
        if (failed.Count > 0)
            throw CliError.Failure("ERR_STOP_FAILED", $"could not stop pid {string.Join(", ", failed)}" +
                (stopped.Count > 0 ? $" (stopped pid {string.Join(", ", stopped)})" : ""));
        if (targets.Count == 0)
            ctx.Notice(ctx.Arg(0) is { } name ? $"no game of {name} runs" : "no BeDD game runs");
        return ctx.Render(json, stopped, null);
    }

    // The games of an instance: a folder name under the instances folder or a path. Its
    // Minecraft.Windows processes count only inside the instances folder; elsewhere only games that
    // announced a BeDD endpoint for that folder do.
    private static List<Target> TargetsForInstance(string name, bool dryRun)
    {
        bool isPath = name.IndexOfAny(['\\', '/', ':']) >= 0;
        string dir = Path.GetFullPath(isPath ? name : Path.Combine(Paths.Instances, name));
        string instance = Path.GetFileName(dir.TrimEnd('\\', '/'));
        var discovered = Discovery.List(prune: !dryRun);
        var targets = Launcher.GamesOf(dir, byExe: Launcher.IsUnder(dir, Paths.Instances))
            .Select(g => new Target(g.Pid, instance, g.Exe, StartTicks(g.Pid),
                discovered.Find(ep => ep.Pid == g.Pid && ep.InstanceDir.Length > 0))).ToList();
        if (targets.Count == 0 && !isPath && !Directory.Exists(dir))
            throw CliError.NotFound("ERR_INSTANCE_NOT_FOUND", $"no instance {name} in {Paths.Instances}", $"{Dispatcher.ProgramName} ps --all");
        return targets;
    }

    private static Target TargetForPid(int pid)
    {
        string? exe = Launcher.ImagePath(pid);
        if (exe is null)
            throw CliError.NotFound("ERR_NOT_RUNNING", $"no process {pid} (or no access to it)");
        var file = Path.Combine(Paths.Run, pid.ToString(CultureInfo.InvariantCulture) + ".json");
        var ep = Discovery.Read(file);
        if (IsInstanceGame(exe) && (ep is null || ep.InstanceDir.Length > 0))
            return new Target(pid, Launcher.InstanceOf(exe), exe, StartTicks(pid), ep);
        if (ep is not null && ep.Pid == pid && Discovery.MatchesProcess(ep) && Launcher.IsBeDDProcess(ep))
            return new Target(pid, ep.Instance, exe, StartTicks(pid), ep);
        throw CliError.Conflict("ERR_NOT_BEDD", $"pid {pid} ({exe}) is not a BeDD game", $"{Dispatcher.ProgramName} ps --all");
    }

    internal static bool InScope(GameEndpoint? ep, string? label, bool includeDevices) =>
        (label is null || string.Equals(ep?.Label, label, StringComparison.Ordinal)) &&
        (includeDevices || ep is null || !IsAndroidEndpoint(ep) ||
         ep.Instance.StartsWith("android-vm:", StringComparison.OrdinalIgnoreCase));

    private static bool IsAndroidEndpoint(GameEndpoint ep) =>
        ep.Instance.StartsWith("android-vm:", StringComparison.OrdinalIgnoreCase) ||
        ep.Instance.StartsWith("android-device:", StringComparison.OrdinalIgnoreCase) ||
        ep.Instance.StartsWith("android:", StringComparison.OrdinalIgnoreCase);

    private static bool IsInstanceGame(string exe) =>
        string.Equals(Path.GetFileName(exe), Launcher.GameExe, StringComparison.OrdinalIgnoreCase) &&
        Launcher.IsUnder(exe, Paths.Instances);

    private static string? StopOne(Target target, bool force)
    {
        // Keep the Windows process object (and thus its PID) pinned through the final check and
        // Launcher.Kill, which opens its own handle by PID. An exit cannot redirect that open.
        using var process = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_ACCESS_RIGHTS.PROCESS_SYNCHRONIZE,
            false, (uint)target.Pid);
        if (process.IsInvalid)
            return "process exited or is inaccessible";
        if (target.Endpoint is { InstanceDir.Length: 0 } ep && IsAndroidEndpoint(ep))
        {
            if (Recheck(target, force, fallback: false) is { } error)
                return error;
            if (TryGracefulAndroidClose(ep, process))
                return null;
        }
        if (Recheck(target, force, fallback: true) is { } refusal)
            return refusal;
        if (PInvoke.WaitForSingleObject(process, 0) != WAIT_EVENT.WAIT_TIMEOUT)
            return "process exited or is inaccessible";
        return Launcher.Kill(target.Pid, TimeSpan.FromSeconds(10)) ? null : "termination failed";
    }

    private static string? Recheck(Target target, bool force, bool fallback)
    {
        if (target.Endpoint is { InstanceDir.Length: 0 } proxy)
        {
            try
            {
                if (HasReplacement(proxy, Discovery.List()))
                    return "Android proxy superseded";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return "cannot check Android proxy registrations";
            }
        }
        string file = Path.Combine(Paths.Run, target.Pid.ToString(CultureInfo.InvariantCulture) + ".json");
        var current = Discovery.Read(file);
        if (current is null && File.Exists(file))
            return "cannot read endpoint";
        var ep = target.Endpoint ?? current;
        string? exe = Launcher.ImagePath(target.Pid);
        if (ep is not null ? !Launcher.IsBeDDProcess(ep) : exe is null || !IsInstanceGame(exe))
            return "cannot verify BeDD process image";
        return CheckIdentity(target, StartTicks(target.Pid), exe, current, force, fallback);
    }

    // BED-13 publishes a new PID before requesting retirement of the previous proxy. Both
    // discovery files can still exist during a close, even when their labels differ.
    internal static bool HasReplacement(GameEndpoint proxy, IEnumerable<GameEndpoint> endpoints)
    {
        string serial = proxy.Instance[(Math.Max(proxy.Instance.IndexOf(':'), proxy.Instance.LastIndexOf('@')) + 1)..];
        return endpoints.Any(other => other.Pid != proxy.Pid && other.InstanceDir.Length == 0 &&
            AndroidCommands.IsAndroidProxyForSerial(other.Instance, serial) &&
            !(other.StartedAt < proxy.StartedAt));
    }

    internal static string? CheckIdentity(Target target, long? ticks, string? exe, GameEndpoint? current,
        bool force, bool fallback)
    {
        var ep = target.Endpoint;
        if (ticks is null || ticks != target.StartTicks ||
            (ep?.ProcessStartUtcTicks is long announced && announced != ticks) ||
            (current?.ProcessStartUtcTicks is long published && published != ticks))
            return "process exited or start time changed or unavailable";
        if (!string.Equals(exe, target.Exe, StringComparison.OrdinalIgnoreCase))
            return "process image changed";
        if ((current is not null && current.Pid != target.Pid) || (ep is not null && ep.Pid != target.Pid) ||
            (ep is not null && current is not null && current != ep))
            return "endpoint changed";
        if (ep is { InstanceDir.Length: 0, ProcessStartUtcTicks: null, StartedAt: { } started } && started.UtcTicks < ticks.Value)
            return "proxy registration predates process";
        if (ep is null || !fallback)
            return null;
        if (ep.InstanceDir.Length > 0)
            return current is null ? "endpoint disappeared" : null;
        // Force permits a missing *piece* of proxy evidence only. It never overrides a
        // contradiction, missing OS start time, or loss of both registration and announced ticks.
        if (ep.ProcessStartUtcTicks is null && (current is null || ep.StartedAt is null))
            return "cannot verify Android proxy identity";
        if (!force && (current is null || ep.ProcessStartUtcTicks is null))
            return $"unresponsive Android proxy; incomplete registration requires --pid {target.Pid} --force";
        return null;
    }

    private static bool TryGracefulAndroidClose(GameEndpoint ep, SafeHandle process)
    {
        try
        {
            SendCloseAsync(ep).GetAwaiter().GetResult();
            return PInvoke.WaitForSingleObject(process, 8000) == WAIT_EVENT.WAIT_OBJECT_0;
        }
        catch (Exception)
        {
            return PInvoke.WaitForSingleObject(process, 0) == WAIT_EVENT.WAIT_OBJECT_0;
        }
    }

    private static async Task SendCloseAsync(GameEndpoint ep)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var client = await GameClient.ConnectAsync(ep, TimeSpan.FromSeconds(2), cts.Token).ConfigureAwait(false);
        await client.CallAsync("close", TimeSpan.FromSeconds(4), cts.Token).ConfigureAwait(false);
    }

    // Asks on the console; false without one (input redirected to nothing, or no console at all).
    private static bool Confirm(Ctx ctx, string question)
    {
        ctx.Err.Write(question + " [y/N] ");
        ctx.Err.Flush();
        string? answer;
        try
        {
            answer = Console.In.ReadLine();
            if (answer is null && !Console.IsInputRedirected)
            {
                // A GUI-subsystem process attached to its parent's console has no standard input.
                using var conin = new StreamReader(new FileStream("CONIN$", FileMode.Open, FileAccess.Read));
                answer = conin.ReadLine();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            answer = null;
        }
        if (answer is null)
            ctx.Err.WriteLine();
        return answer?.Trim().ToLowerInvariant() is "y" or "yes";
    }
}
