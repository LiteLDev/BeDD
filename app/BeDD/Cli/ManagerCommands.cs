using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using BeDD.Core;
using BeDD.Gui;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace BeDD.Cli;

// manager open / manager status / manager stop: the manager window seen from the command line.
// The manager itself also starts with `BeDD.exe` and no arguments.
internal static class ManagerCommands
{
    [ModuleInitializer]
    internal static void Register()
    {
        Registry.Register(new Command
        {
            Path = "manager open",
            Summary = "open the manager window (or bring it to the front)",
            Description = "Starts the BeDD manager window detached if it is not already running, or brings the\n" +
                          "existing window to the front. Preview settings apply when starting a new manager.",
            Flags =
            [
                Flag.String("preview-mode", "", "<auto|poll>", "DWM or binary stream (auto), or opt in to legacy screenshot polling (poll)"),
                Flag.String("preview-fps", "", "<float>",
                    $"frame-stream preview FPS ({GameMonitor.MinPreviewFps.ToString("0.0", CultureInfo.InvariantCulture)}-" +
                    $"{GameMonitor.MaxPreviewFps.ToString("0", CultureInfo.InvariantCulture)}; default: {GameMonitor.PreviewFpsEnvVar}, else " +
                    $"{GameMonitor.DefaultStreamFps.ToString("0", CultureInfo.InvariantCulture)} for binary push stream, " +
                    $"{GameMonitor.DefaultPreviewFps.ToString("0", CultureInfo.InvariantCulture)} for legacy polling)"),
                Flag.Int("preview-width", "", "<int>",
                    $"frame-stream preview max width in pixels ({GameMonitor.MinPreviewWidth}..{GameMonitor.MaxPreviewWidth}; " +
                    $"default: {GameMonitor.PreviewWidthEnvVar}, else {GameMonitor.DefaultPreviewWidth})"),
                Flag.Bool("foreground", "", "run the manager window in this process instead of detaching"),
                Flag.Int("timeout", "", "seconds", "how long to wait for the manager to start", 15),
            ],
            Examples =
            [
                "manager open",
                "manager open --preview-fps 8 --preview-width 480",
            ],
            Run = Open,
        });
        Registry.Register(new Command
        {
            Path = "manager status",
            Summary = "tell whether the manager window runs",
            Description = "Exit code 0 either way; the result says whether it runs and its process id.",
            Examples = ["manager status", "manager status --json"],
            Run = Status,
        });
        Registry.Register(new Command
        {
            Path = "manager stop",
            Summary = "close the manager window and every game it shows",
            Description = "Closes every game without asking (each gets {op:\"close\"}, and is killed after 10 s), " +
                          "then waits until the manager has exited.",
            Flags =
            [
                Flag.Bool("yes", "y", "do not ask for confirmation"),
                Flag.Int("timeout", "", "seconds", "how long to wait for the manager to exit", 60),
            ],
            Examples = ["manager stop --yes"],
            Run = Stop,
        });
    }

    private static int Open(Ctx ctx)
    {
        double? previewFps = null;
        if (ctx.String("preview-fps") is { } rawFps)
        {
            if (!double.TryParse(rawFps.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedFps) ||
                !double.IsFinite(parsedFps))
                throw CliError.Usage($"--preview-fps must be a number, not '{rawFps}'");
            previewFps = parsedFps;
        }
        int? previewWidth = ctx.Int("preview-width");
        int timeout = ctx.Int("timeout") ?? 15;
        if (timeout <= 0)
            throw CliError.Usage("--timeout must be at least 1");

        string mode = (ctx.String("preview-mode") ?? Environment.GetEnvironmentVariable(GameMonitor.PreviewModeEnvVar) ?? "auto")
            .Trim().ToLowerInvariant();
        if (mode is not ("auto" or "poll"))
            throw CliError.Usage("--preview-mode must be auto or poll");
        using var settings = new GameMonitor(previewFps: previewFps, previewWidth: previewWidth, polling: mode == "poll");
        double resolvedFps = settings.Polling ? Math.Min(4, GameMonitor.ResolvePreviewFps(previewFps)) : settings.StreamFps;
        int targetPeriodMs = (int)Math.Round(1000 / resolvedFps);
        int maxPreviewWidth = settings.PreviewMaxWidth;

        if (ctx.Bool("foreground"))
        {
            string? saved = Environment.GetEnvironmentVariable(GameMonitor.PreviewModeEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(GameMonitor.PreviewModeEnvVar, mode);
                return ManagerApp.Run(previewFps, previewWidth);
            }
            finally { Environment.SetEnvironmentVariable(GameMonitor.PreviewModeEnvVar, saved); }
        }

        if (ManagerInstance.IsRunning())
        {
            var (hwnd, _, _) = ManagerInstance.FindWindow();
            if (hwnd != 0)
            {
                var h = (HWND)hwnd;
                PInvoke.ShowWindow(h, SHOW_WINDOW_CMD.SW_RESTORE);
                PInvoke.SetForegroundWindow(h);
            }
            if (ctx.Has("preview-mode") || previewFps.HasValue || previewWidth.HasValue)
                ctx.Warn("the manager is already running; preview settings apply when starting a new manager");
            var existing = Describe();
            existing["started"] = false;
            string existingPid = existing["pid"] is JsonValue ep ? ep.ToString() : "";
            return ctx.Render(existing, existingPid.Length > 0 ? [existingPid] : [], w =>
            {
                w.WriteLine(existingPid.Length > 0
                    ? $"the manager is already running (pid {existingPid})"
                    : "the manager is already running");
            });
        }

        string self = Environment.ProcessPath ?? throw CliError.Failure("ERR_MANAGER", "cannot tell where BeDD.exe is");
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GameMonitor.PreviewModeEnvVar] = mode,
            [GameMonitor.PreviewWidthEnvVar] = maxPreviewWidth.ToString(CultureInfo.InvariantCulture),
        };
        if (previewFps.HasValue)
            env[GameMonitor.PreviewFpsEnvVar] = resolvedFps.ToString(CultureInfo.InvariantCulture);

        ctx.Notice("starting the manager window");
        var (pid, process) = Launcher.Start(self, null, Path.GetDirectoryName(self)!, env, [], detached: true);
        using (process)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeout);
            while (!ManagerInstance.IsRunning())
            {
                if (PInvoke.WaitForSingleObject(process, 100) == WAIT_EVENT.WAIT_OBJECT_0 && !ManagerInstance.IsRunning())
                    throw CliError.Failure("ERR_MANAGER",
                        $"the manager window (pid {pid}) exited at once (see {ManagerLog.File})",
                        $"{Dispatcher.ProgramName} manager status");
                if (DateTime.UtcNow >= deadline)
                    throw CliError.Failure("ERR_MANAGER",
                        $"the manager window (pid {pid}) did not start within {timeout} s (see {ManagerLog.File})");
            }
        }

        var o = Describe();
        o["pid"] ??= pid;
        o["started"] = true;
        o["previewMode"] = mode;
        o["previewFps"] = resolvedFps;
        o["previewPeriodMs"] = targetPeriodMs;
        o["previewMaxWidth"] = maxPreviewWidth;
        string pidText = o["pid"] is JsonValue p ? p.ToString() : pid.ToString(CultureInfo.InvariantCulture);
        return ctx.Render(o, [pidText], w =>
            w.WriteLine($"the manager started (pid {pidText}, preview {resolvedFps.ToString("0.##", CultureInfo.InvariantCulture)} fps / {maxPreviewWidth} px)"));
    }

    private static JsonObject Describe()
    {
        var snapshot = ManagerInstance.ReadState();
        bool running = snapshot is not null || ManagerInstance.IsRunning();
        var (_, pid, visible) = running ? ManagerInstance.FindWindow() : (0, 0, false);
        var o = snapshot ?? new JsonObject();
        o.Remove("start");
        o["running"] = running;
        o["state"] ??= !running ? "stopped" : pid == 0 ? "starting" : visible ? "running" : "hidden";
        if (running)
        {
            o["pid"] ??= pid > 0 ? pid : null;
            o["stopping"] = (string?)o["state"] == "stopping";
        }
        o["games"] = ManagerInstance.CountGames();
        o["mutex"] = ManagerInstance.MutexName;
        o["log"] = ManagerLog.File;
        return o;
    }

    private static int Status(Ctx ctx)
    {
        var o = Describe();
        bool running = (bool)o["running"]!;
        string pid = o["pid"] is JsonValue p ? p.ToString() : "";
        return ctx.Render(o, running && pid.Length > 0 ? [pid] : [], w =>
        {
            if (!running)
            {
                w.WriteLine("the manager is not running");
                return;
            }
            string state = (string)o["state"]!;
            w.WriteLine(pid.Length > 0 ? $"the manager is {state} (pid {pid})" : "the manager is starting");
            w.WriteLine("games: " + ((int)o["games"]!).ToString(CultureInfo.InvariantCulture));
            if (o["previews"] is JsonArray previews)
                foreach (var item in previews.OfType<JsonObject>())
                    w.WriteLine($"pid {item["pid"]}: {item["mode"]} " +
                        (item["fps"] is { } fps ? $"{fps} fps" : item["reason"]?.ToString()));
        });
    }

    private static int Stop(Ctx ctx)
    {
        int timeout = ctx.Int("timeout") ?? 60;
        if (timeout <= 0)
            throw CliError.Usage("--timeout must be at least 1");
        if (!ManagerInstance.IsRunning())
        {
            ctx.Notice("the manager is not running");
            return ctx.Render(new JsonObject { ["stopped"] = false, ["running"] = false }, [], null);
        }
        if (!ctx.Bool("yes"))
        {
            int games = ManagerInstance.CountGames();
            string what = games == 1 ? "the game it shows" : $"the {games} games it shows";
            if (Console.IsInputRedirected || ctx.JsonOutput)
                throw new CliError(ExitCode.Declined, "ERR_CONFIRMATION_REQUIRED",
                    $"stopping the manager also closes {what}; confirm with --yes", "BeDD.exe manager stop --yes");
            ctx.Err.Write($"stopping the manager also closes {what}. continue? [y/N] ");
            string? answer = Console.ReadLine();
            if (!string.Equals(answer?.Trim(), "y", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(answer?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                throw new CliError(ExitCode.Declined, "ERR_DECLINED", "not stopped");
        }
        if (!ManagerInstance.SignalStop())
        {
            // It exited in the meantime, or it is still starting and has no stop event yet.
            if (!ManagerInstance.IsRunning())
                return ctx.Render(new JsonObject { ["stopped"] = false, ["running"] = false }, [], null);
            throw CliError.Failure("ERR_MANAGER_STOP", "the manager has no stop event yet; try again in a moment",
                "BeDD.exe manager stop --yes");
        }
        ctx.Notice("waiting for the manager to close its games and exit");
        if (!ManagerInstance.WaitForExit(TimeSpan.FromSeconds(timeout)))
            throw CliError.Failure("ERR_MANAGER_STOP", $"the manager did not exit within {timeout} s",
                "BeDD.exe manager status");
        return ctx.Render(new JsonObject { ["stopped"] = true, ["running"] = false }, [], w => w.WriteLine("the manager stopped"));
    }
}
