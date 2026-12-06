using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Cli;

internal static partial class AndroidCommands
{
    private static void RegisterModCommands()
    {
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
    }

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
}
