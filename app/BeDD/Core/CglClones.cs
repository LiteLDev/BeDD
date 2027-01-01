using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BeDD.Cli;

namespace BeDD.Core;

// Keep CGL policy separate from Cloner: no Levi metadata/junctions, login
// caches, shared file handles or persisted source instance ID in a test copy.
internal sealed class CglClones(ICglClient client, string? runtime = null)
{
    private static string Field(JsonObject o, string name) => (string?)o[name] ?? throw CglClient.Error("invalid_response");
    private static string Key(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    internal static string Name(CloneRecord r) => $"cgl-{r.BaseGameVersion}-{r.Slot}-" +
        Key($"{r.ProfileKey}|{r.SourceId}|{r.IdentityKey}")[..16];

    internal static void Plain(string path)
    {
        for (string? p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
            if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw CglClient.Error("unsafe_path");
    }

    internal const string Preloader = "mods/PreLoader/PreLoader.dll";
    internal static string PreloaderAt(string root) => Path.Combine(root,
        File.Exists(Path.Combine(root, Preloader)) ? Preloader : "PreLoader.dll");

    private string LoaderRoot(string from) =>
        File.Exists(PreloaderAt(from)) && File.Exists(Path.Combine(from, "bedrock_runtime_data")) && File.Exists(Path.Combine(from, "mods", "LeviLamina", "LeviLamina.dll"))
            ? from : runtime ?? Environment.GetEnvironmentVariable("BEDD_CGL_RUNTIME") ?? from;

    internal static string RuntimeDigest(string root)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in new[] { "PreLoader.dll", "bedrock_runtime_data", "mods/LeviLamina/LeviLamina.dll", "mods/LeviLamina/manifest.json" })
        {
            var path = file == "PreLoader.dll" ? PreloaderAt(root) : Path.Combine(root, file);
            Plain(path);
            using var data = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
            digest.AppendData(SHA256.HashData(data));
        }
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    private string? Problem(JsonObject item, string? version)
    {
        if (item["reason"] is not null) return (string?)item["reason"];
        string game = Field(item, "gameVersion");
        if (game.Any(c => !char.IsAsciiDigit(c) && c != '.') || !Version.TryParse(game, out _) ||
            BuildInfo.FindTarget(game) is not { } target || (version != null && !BaseSelection.MatchesGame(game, version)))
            return "unsupported_version";
        if (!string.Equals((string?)item["type"], "gdk", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals((string?)item["channel"], "release", StringComparison.OrdinalIgnoreCase) ||
            (string?)item["mode"] == "client" || (bool?)item["locked"] == true) return "unsupported_base";
        var dir = Field(item, "path");
        if (!Path.IsPathFullyQualified(dir) || !File.Exists(Path.Combine(dir, Launcher.GameExe))) return "game_missing";
        var loader = LoaderRoot(dir);
        var ll = Path.Combine(loader, "mods", "LeviLamina");
        if (!File.Exists(Path.Combine(loader, "bedrock_runtime_data")) || !File.Exists(PreloaderAt(loader)) || !File.Exists(Path.Combine(ll, "LeviLamina.dll")))
            return "runtime_required";
        var actual = Cloner.ModVersion(ll);
        item["loaderVersion"] = actual;
        if (!target.MatchesLoader(actual)) return "loader_mismatch";
        return null;
    }

    internal JsonArray Bases(string? version, bool all)
    {
        var inventory = client.Request(new() { ["action"] = "bases.list" });
        var rows = new JsonArray();
        foreach (var node in inventory["bases"]!.AsArray())
        {
            var row = node!.DeepClone().AsObject();
            string? problem = Problem(row, version);
            if (problem != null && !all) continue;
            row["reason"] = problem;
            row["usable"] = problem == null;
            row["profileKey"] = Field(inventory, "profileKey");
            rows.Add((JsonNode)row);
        }
        return rows;
    }

    // Under the launch and setup locks, the current directory wins once the swap completed.
    internal static void ReconcilePrevious(string dir, CloneRecord expected)
    {
        string previous = dir + ".previous";
        try { Plain(previous); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return; }

        if (Cloner.ReadRecord(previous) is not { Source: "cgl" } backup || Name(backup) != Name(expected))
            throw CglClient.Error("recovery_required");
        if (!Directory.Exists(dir))
        {
            Directory.Move(previous, dir);
            return;
        }
        Plain(dir);
        if (Cloner.ReadRecord(dir) is not { Source: "cgl" } current || Name(current) != Name(expected))
            throw CglClient.Error("clone_mismatch");
        FileLinks.DeleteTree(previous, last: Cloner.MetaDir);
    }

    internal (InstanceInfo, CloneDiff) Ensure(CloneOptions options, string? account, InstanceInfo? existing = null)
    {
        var old = existing?.Cgl;
        var rows = Bases(BuildInfo.ResolveTarget(options.GameVersion)?.GameVersion, true).Select(n => n!.AsObject()).ToList();
        var id = old?.SourceId ?? options.Base;
        var matches = id == null ? rows.Where(i => (bool)i["usable"]!).ToList() :
            rows.Where(i => (string?)i["id"] == id).ToList();
        if (matches.Count == 0 && id != null && old == null) matches = rows.Where(i => (string?)i["name"] == id).ToList();
        if (matches.Count != 1) throw CglClient.Error(matches.Count == 0 ? "base_not_found" : "ambiguous_base");
        var row = matches.Single();
        if ((string?)row["reason"] is string reason) throw CglClient.Error(reason);
        if (old != null && (old.ProfileKey != Field(row, "profileKey") || old.BaseGameVersion != Field(row, "gameVersion") ||
            options.Base != null && options.Base != old.SourceId)) throw CglClient.Error("source_changed");
        var selection = account ?? old?.IdentityKey ?? "default";
        var plan = client.Request(new()
        {
            ["action"] = "launch.plan",
            ["sourceId"] = Field(row, "id"),
            ["revision"] = Field(row, "revision"),
            ["profileKey"] = Field(row, "profileKey"),
            ["account"] = selection
        });
        if (old != null && old.IdentityKey != Field(plan, "identityKey")) throw CliError.Conflict("ERR_CGL_IDENTITY",
            "this clone belongs to a different identity", $"launch --source cgl --base {old.SourceId} --slot {old.Slot} --account <id>");
        var rec = new CloneRecord
        {
            Source = "cgl",
            ProfileKey = Field(row, "profileKey"),
            SourceId = Field(row, "id"),
            IdentityKey = Field(plan, "identityKey"),
            Base = Field(row, "name"),
            BaseDir = Path.GetFullPath(Field(row, "path")),
            BaseGameVersion = Field(row, "gameVersion"),
            Slot = old?.Slot ?? options.Slot,
            CreatedAt = DateTimeOffset.UtcNow,
            RuntimeDigest = RuntimeDigest(LoaderRoot(Field(row, "path"))),
            SourceRevision = Field(row, "revision")
        };
        if (rec.Slot < 1) throw CliError.Usage("--slot must be 1 or more");
        string root = Path.GetFullPath(options.Root ?? Paths.Instances);
        var dir = Path.Combine(root, Name(rec));
        if (existing != null && !Launcher.SamePath(dir, existing.Dir)) throw CglClient.Error("clone_mismatch");
        using var launching = Launcher.LaunchLock(dir, Name(rec));
        using var setup = SetupLock.Acquire(waiting: options.Progress);
        if (Launcher.SamePath(root, rec.BaseDir) || Launcher.IsUnder(root, rec.BaseDir) || Launcher.IsUnder(rec.BaseDir, dir)
            || Launcher.SamePath(dir, rec.BaseDir)) throw CglClient.Error("unsafe_path");
        Directory.CreateDirectory(root);
        Plain(root);
        Plain(rec.BaseDir);
        ReconcilePrevious(dir, rec);
        var before = Cloner.ReadRecord(dir);
        var diff = new CloneDiff();
        if (Directory.Exists(dir))
        {
            Plain(dir);
            if (before is not { Source: "cgl" } || before.IdentityKey != rec.IdentityKey || before.SourceId != rec.SourceId ||
                before.ProfileKey != rec.ProfileKey || Name(before) != Name(rec)) throw CglClient.Error("clone_mismatch");
            if (FileLinks.ProcessesIn(dir).Count != 0) throw CglClient.Error("clone_busy");
            if (!options.Force && before.RuntimeDigest == rec.RuntimeDigest && before.SourceRevision == rec.SourceRevision && Launcher.SamePath(before.BaseDir, rec.BaseDir)
                && File.Exists(Path.Combine(dir, "bedrock_runtime_data")) && File.Exists(Path.Combine(dir, Launcher.GameExe)) && File.Exists(Path.Combine(dir, Preloader))
                && Cloner.ModVersion(Path.Combine(dir, "mods", "LeviLamina")) == (string?)row["loaderVersion"]
                && File.Exists(Path.Combine(dir, "mods", "LeviLamina", "LeviLamina.dll"))
                && RuntimeDigest(dir) == rec.RuntimeDigest)
                return (InstanceStore.Inspect(dir)!, diff);
            if (!options.Force) rec = rec with { CreatedAt = before.CreatedAt };
        }
        string previous = dir + ".previous";
        string stage = dir + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            options.Progress?.Invoke($"preparing {Name(rec)}");
            Materialize(rec, stage, before != null && !options.Force ? dir : null, LoaderRoot(rec.BaseDir));
            var check = Bases(null, true).FirstOrDefault(r => (string?)r!["id"] == rec.SourceId);
            if ((string?)check?["revision"] != rec.SourceRevision || (string?)check?["profileKey"] != rec.ProfileKey ||
                (bool?)check?["usable"] != true) throw CglClient.Error("source_changed");
            if (RuntimeDigest(stage) != rec.RuntimeDigest || RuntimeDigest(LoaderRoot(rec.BaseDir)) != rec.RuntimeDigest)
                throw CglClient.Error("source_changed");
            Cloner.WriteRecord(stage, rec);
            if (before != null) Directory.Move(dir, previous);
            try { Directory.Move(stage, dir); }
            catch { if (before != null) Directory.Move(previous, dir); throw; }
            if (before != null) FileLinks.DeleteTree(previous, last: Cloner.MetaDir);
            diff.Metadata.Add("version.json");
            return (InstanceStore.Inspect(dir)!, diff);
        }
        finally { if (Directory.Exists(stage)) FileLinks.DeleteTree(stage); }
    }

    private static void Copy(string path, string to)
    {
        // Parent was checked before descent. Reject both file and directory reparse points.
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReparsePoint) != 0) throw CglClient.Error("unsafe_path");
        if ((attrs & FileAttributes.Directory) == 0) { File.Copy(path, to); return; }
        Directory.CreateDirectory(to);
        foreach (var p in Directory.EnumerateFileSystemEntries(path)) Copy(p, Path.Combine(to, Path.GetFileName(p)));
    }

    private static void Materialize(CloneRecord r, string dest, string? keep, string loader)
    {
        Directory.CreateDirectory(dest);
        string src = r.BaseDir;
        Plain(loader);
        Plain(Path.Combine(loader, "mods"));
        foreach (string file in Directory.EnumerateFiles(src))
        {
            string name = Path.GetFileName(file);
            if (new[] { "LeviLauncher.dll", "PreLoader.dll", "CopperCoreHook.dll", "BLoader.dll" }.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (name.Equals(Launcher.GameExe, StringComparison.OrdinalIgnoreCase) ||
                new[] { ".dll", ".pri", ".png", ".ico", ".config", ".xml" }.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
                Copy(file, Path.Combine(dest, name));
        }
        foreach (var name in new[] { "data", "Installers" })
        {
            string from = Path.Combine(src, name);
            if (!Path.Exists(from)) continue;
            Plain(from);
            string to = Path.Combine(dest, name);
            Directory.CreateDirectory(to);
            // Directory creation and copying thousands of small pack files is
            // I/O bound. Keep the number of outstanding writes bounded.
            var work = new List<(string Src, string Dst)>();
            void Scan(string current, string target)
            {
                foreach (var item in new DirectoryInfo(current).EnumerateFileSystemInfos())
                {
                    if (FileLinks.IsLink(item)) throw CglClient.Error("unsafe_path");
                    string dst = Path.Combine(target, item.Name);
                    if (item is DirectoryInfo) { Directory.CreateDirectory(dst); Scan(item.FullName, dst); }
                    else work.Add((item.FullName, dst));
                }
            }
            Scan(from, to);
            try { Parallel.ForEach(work, new ParallelOptions { MaxDegreeOfParallelism = 8 }, f => Copy(f.Src, f.Dst)); }
            catch (AggregateException e) { throw CliError.Failure("ERR_CGL_COPY", e.GetBaseException().Message); }
        }
        Directory.CreateDirectory(Path.Combine(dest, "mods/PreLoader"));
        Copy(PreloaderAt(loader), Path.Combine(dest, Preloader));
        Copy(Path.Combine(loader, "bedrock_runtime_data"), Path.Combine(dest, "bedrock_runtime_data"));
        string mods = Path.Combine(dest, "mods");
        Directory.CreateDirectory(mods);
        foreach (var m in Cloner.LoaderMods)
            if (Directory.Exists(Path.Combine(loader, "mods", m))) Copy(Path.Combine(loader, "mods", m), Path.Combine(mods, m));
        foreach (var name in new[] { "Minecraft Bedrock", "logs" })
        {
            string target = Path.Combine(dest, name);
            if (keep != null && Directory.Exists(Path.Combine(keep, name))) Copy(Path.Combine(keep, name), target);
            else Directory.CreateDirectory(target);
        }
        if (keep != null && Directory.Exists(Path.Combine(keep, "mods"))) Plain(Path.Combine(keep, "mods"));
        if (keep != null && Directory.Exists(Path.Combine(keep, "mods")))
            foreach (var mod in Directory.EnumerateFileSystemEntries(Path.Combine(keep, "mods")))
                if (!Path.GetFileName(mod).Equals("PreLoader", StringComparison.OrdinalIgnoreCase) && !Cloner.LoaderMods.Contains(Path.GetFileName(mod), StringComparer.OrdinalIgnoreCase))
                    Copy(mod, Path.Combine(mods, Path.GetFileName(mod)));
        if (keep == null)
            foreach (var kind in new[] { "resource_packs", "behavior_packs", "world_templates", "minecraftWorlds" })
            {
                var rel = Path.Combine("Minecraft Bedrock", "Users", "Shared", "games", "com.mojang", kind);
                if (Directory.Exists(Path.Combine(src, rel)))
                {
                    Plain(Path.Combine(src, rel));
                    Copy(Path.Combine(src, rel), Path.Combine(dest, rel));
                }
            }
        var meta = new JsonObject
        {
            ["name"] = Name(r),
            ["gameVersion"] = r.BaseGameVersion,
            ["type"] = "release",
            ["packageType"] = "gdk",
            ["enableIsolation"] = true,
            ["mode"] = "levi",
            ["loader"] = Cloner.ModVersion(Path.Combine(mods, "LeviLamina"))
        };
        FileLinks.ReplaceFile(Path.Combine(dest, "version.json"), JsonText.Indented(meta));
        ModDeploy.SwitchCrashLogger(mods, null);
        BLoaderLayout.WritePolicy(dest);
    }
}
