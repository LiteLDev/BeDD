using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Cli;

internal static class LaunchCommands
{
    [ModuleInitializer]
    internal static void Register() => Registry.Register(new Command
    {
        Path = "launch",
        Aliases = ["play"],
        Summary = "start a game of an instance in the background",
        Args = "[<instance>]",
        MaxArgs = 1,
        Description =
            "Starts Minecraft.Windows.exe of a BeDD instance without taking the foreground and waits until\n" +
            "the mod's WebSocket server listens; prints its address and token. The instance is cloned from\n" +
            "its launcher instance first when needed (by name, or the clone for --slot), and gets the\n" +
            "BeDD mod that comes with this BeDD.exe: installed when missing, updated (config kept) when it\n" +
            "differs. The game shows up in the manager window (started unless it runs) and holds the\n" +
            "signaling lock for its whole life: shared, or with --exclusive-signaling the PC to itself\n" +
            "(for runs that join online).",
        Flags =
        [
            .. CglCommands.Flags,
            Flag.Int("slot", "", "<n>", "the clone of the base instance for this slot when no instance is named", 1),
            Flag.String("mc-version", "", "<ver>", "Minecraft version line to launch (e.g. 1.26.40 or 26.40)"),
            Flag.String("base", "", "<name>", "base instance name or CGL ID when no clone is named"),
            Flag.String("dir", "", "<folder>", "start the instance in this folder instead (any folder with Minecraft.Windows.exe)"),
            Flag.String("label", "", "<text>", "the game's name in the manager window (default: BEDD_LABEL, else the calling repository)"),
            Flag.Bool("exclusive-signaling", "", "have the PC to itself: wait for every other game to close, keep new ones waiting"),
            Flag.Bool("no-manager", "", "do not start the manager window"),
            Flag.Bool("keep-mod", "", "keep the BeDD mod the clone has, even when it differs from this BeDD.exe's"),
            Flag.Bool("detach", "", "return once the process is created; do not wait for the endpoint"),
            Flag.String("timeout", "", "<duration>", "how long to wait for the endpoint", "3m"),
            Flag.String("lock-timeout", "", "<duration>", "how long to wait for the signaling lock", "2h"),
        ],
        Examples =
        [
            "launch 1.26.60.05-2",
            "launch --slot 3 --json",
            "launch --dir D:\\games\\mc-test --label smoke --detach -q",
            "launch 1.26.60.05-1 --exclusive-signaling",
        ],
        Run = Run,
    });

    private static int Run(Ctx ctx)
    {
        string? name = ctx.Arg(0);
        string? dirFlag = ctx.String("dir");
        int slot = ctx.Int("slot") ?? 1;
        if (slot < 1)
            throw CliError.Usage("--slot must be 1 or more");
        var timeout = Launcher.ParseDuration(ctx.String("timeout") ?? "3m");
        var lockTimeout = Launcher.ParseDuration(ctx.String("lock-timeout") ?? "2h");

        IGameRuntime runtime = WindowsGdkRuntime.Shared;
        string dir, instance;
        var existing = name == null ? null : InstanceStore.Resolve(name);
        if (dirFlag != null) existing = InstanceStore.Inspect(Path.GetFullPath(dirFlag));
        var cgl = CglCommands.Open(ctx, existing);
        CglStarter? starter = null;
        if (dirFlag is not null)
        {
            if (name is not null)
                throw CliError.Usage("name an instance or pass --dir, not both");
            if (ctx.String("mc-version") is not null || ctx.String("base") is not null)
                throw CliError.Usage("--mc-version and --base cannot be used with --dir");
            dir = Path.GetFullPath(dirFlag);
            if (!Directory.Exists(dir))
                throw CliError.NotFound("ERR_INSTANCE_NOT_FOUND", $"no folder {dir}");
            if (cgl != null)
            {
                if (existing?.Cgl == null || !Launcher.SamePath(dir, Path.Combine(Paths.Instances, existing.Name)))
                    throw CliError.Usage("CGL --dir requires a registered BeDD clone");
                starter = new CglStarter(cgl, existing.Cgl, ctx.String("account"));
            }
            else if (File.Exists(Path.Combine(dir,".copper-instance-source-id"))) throw CglClient.Error("source_read_only");
            instance = Path.GetFileName(dir.TrimEnd('\\', '/'));
        }
        else
        {
            var options = new CloneOptions
            {
                Name = name,
                Slot = slot,
                Base = ctx.String("base"),
                GameVersion = ctx.String("mc-version"),
                Progress = ctx.Notice,
                Warn = ctx.Warn,
            };
            if (cgl != null && name != null && existing?.Cgl == null) throw CglClient.Error("clone_mismatch");
            InstanceInfo info = cgl == null ? runtime.EnsureInstance(options)
                : new CglClones(cgl, ctx.String("runtime")).Ensure(options, ctx.String("account"), existing).Item1;
            if (cgl != null) starter = new CglStarter(cgl, info.Cgl!, ctx.String("account") ?? (existing == null ? "default" : null));
            if (!ctx.Bool("keep-mod"))
            {
                var mod = runtime.EnsureMod(info, ctx.Warn);
                switch (mod.Action)
                {
                    case "installed":
                        ctx.Notice($"installed the BeDD mod {mod.To} into {info.Name}");
                        break;
                    case "updated":
                        ctx.Notice($"updated the BeDD mod of {info.Name} from {mod.From ?? "?"} to {mod.To ?? "?"}");
                        break;
                    case "pinned-missing":
                        ctx.Warn($"{info.Name} has the BeDD mod from {mod.From}, which has no build any more: the mod was left as it is ({Dispatcher.ProgramName} mod install {info.Name} to take the default build)");
                        break;
                    case "no-source":
                        if (!File.Exists(Path.Combine(ModDeploy.ModDir(info), "BeDD.dll")))
                            throw mod.Error ?? CliError.NotFound("ERR_MOD_SOURCE", $"found no build of the BeDD mod for {info.Name}");
                        ctx.Warn($"found no newer BeDD mod source for {info.Name}: keeping the installed BeDD.dll");
                        break;
                    case "running":
                        ctx.Warn($"{info.Name} has a game running: its BeDD mod was left as it is");
                        break;
                }
            }
            dir = info.Dir;
            instance = info.Name;
        }

        string label = ctx.String("label") is { Length: > 0 } l ? l
            : Environment.GetEnvironmentVariable("BEDD_LABEL") is { Length: > 0 } e ? e
            : Launcher.CallerLabel(Environment.CurrentDirectory);

        var result = runtime.Launch(new LaunchOptions
        {
            Cgl = starter,
            Dir = dir,
            Instance = instance,
            Label = label,
            ExclusiveSignaling = ctx.Bool("exclusive-signaling"),
            Manager = !ctx.Bool("no-manager"),
            Detach = ctx.Bool("detach"),
            Timeout = timeout,
            LockTimeout = lockTimeout,
        }, ctx.Notice);

        var ep = result.Endpoint;
        var json = new JsonObject
        {
            ["pid"] = result.Pid,
            ["instance"] = result.Instance,
            ["instanceDir"] = result.InstanceDir,
            ["url"] = ep?.Url,
            ["token"] = ep?.Token,
            ["label"] = result.Label,
        };
        if (starter != null) json["cgl"] = starter.Result;
        return ctx.Render(json, [result.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)], w =>
        {
            w.WriteLine($"pid       {result.Pid}");
            w.WriteLine($"instance  {result.Instance}");
            w.WriteLine($"folder    {result.InstanceDir}");
            w.WriteLine($"label     {result.Label}");
            if (ep is not null)
            {
                w.WriteLine($"url       {ep.Url}");
                w.WriteLine($"token     {ep.Token}");
            }
        });
    }
}
