using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeDD.Cli;

namespace BeDD.Core;

public sealed record AndroidModSource(
    string SoPath,
    string ManifestPath,
    string? LevipackPath,
    string? Version,
    string SourceKind);

public sealed record AndroidModVersionResult(
    string GameVersion,
    string Action,
    string? FromVersion,
    string? ToVersion,
    string RemoteModDir);

public sealed record AndroidModEnsureReport(
    string Serial,
    string? SourcePath,
    string? SourceVersion,
    bool Downloaded,
    IReadOnlyList<AndroidModVersionResult> Versions);

// Deploys and keeps the native BeDD Android mod (libbedd_android.so + manifest.json) current
// inside LeviLauncher's per-version mods directories over ADB, matching PC ModDeploy semantics.
public static class AndroidModDeploy
{
    public const string ModName = "BeDD Android";
    public const string EntryFile = "libbedd_android.so";
    public const string ManifestFile = "manifest.json";
    public const string LeviLauncherPackage = "org.levimc.launcher";
    public const string LeviMinecraftBaseDir = "/storage/emulated/0/Android/media/org.levimc.launcher/minecraft";
    public const string DefaultReleaseRepo = "LiteLDev/BeDD";

    private static readonly Lazy<HttpClient> SharedHttp = new(CreateHttpClient);
    private static readonly JsonWriterOptions CompactJsonOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static AndroidModSource? FindSource(
        string? from,
        string? cwd = null,
        string? appDir = null,
        string? cacheRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(from))
        {
            string explicitPath = Path.GetFullPath(from.Trim());
            return ResolveExplicitPath(explicitPath, "--from", cacheRoot)
                ?? throw CliError.NotFound(
                    "ERR_MOD_SOURCE",
                    $"{explicitPath} (--from) has no {EntryFile} and {ManifestFile} (or valid .levipack)");
        }

        string? env = Environment.GetEnvironmentVariable("BEDD_ANDROID_MOD_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string envPath = Path.GetFullPath(env.Trim());
            return ResolveDirectoryOrLevipack(envPath, cacheRoot, allowLevipackInDir: true)
                ?? throw CliError.NotFound(
                    "ERR_MOD_SOURCE",
                    $"{envPath} (BEDD_ANDROID_MOD_DIR) has no {EntryFile} and {ManifestFile} (or valid .levipack)");
        }

        foreach (string dir in GetAppModDirs(appDir))
        {
            var found = ResolveDirectoryOrLevipack(dir, cacheRoot, allowLevipackInDir: true);
            if (found is not null)
                return found;
        }

        string startDir = string.IsNullOrWhiteSpace(cwd) ? Environment.CurrentDirectory : Path.GetFullPath(cwd);
        for (var d = new DirectoryInfo(startDir); d is not null; d = d.Parent)
        {
            foreach (string rel in new[]
            {
                Path.Combine("mod", "android"),
                Path.Combine("bin", "android"),
                Path.Combine("android", "build"),
            })
            {
                string candidate = Path.Combine(d.FullName, rel);
                var found = ResolveDirectoryOrLevipack(candidate, cacheRoot, allowLevipackInDir: true);
                if (found is not null)
                    return found;
            }
        }

        return null;
    }

    public static AndroidModSource? TryDownloadFromRelease(
        string? repo = null,
        string? cacheRoot = null,
        Action<string>? notice = null,
        Func<string, string?>? fetchJson = null,
        Action<string, string>? downloadFile = null)
    {
        string resolvedRepo = ResolveRepo(repo);
        string apiUrl = $"https://api.github.com/repos/{resolvedRepo}/releases/latest";

        try
        {
            string? jsonText = (fetchJson ?? DefaultFetchJson)(apiUrl);
            if (string.IsNullOrWhiteSpace(jsonText))
            {
                notice?.Invoke($"no release metadata returned from {apiUrl}");
                return null;
            }

            var release = JsonNode.Parse(jsonText) as JsonObject;
            if (release is null)
            {
                notice?.Invoke($"invalid release JSON from {apiUrl}");
                return null;
            }

            string releaseTag = (string?)release["tag_name"] ?? "?";
            var assets = release["assets"] as JsonArray;
            if (assets is null || assets.Count == 0)
            {
                notice?.Invoke($"no release assets found in {resolvedRepo} {releaseTag}");
                return null;
            }

            JsonObject? chosen = null;
            foreach (var node in assets)
            {
                if (node is not JsonObject obj)
                    continue;
                string? name = (string?)obj["name"];
                if (!string.IsNullOrWhiteSpace(name) &&
                    name.StartsWith("bedd_android-", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith("-arm64-v8a.levipack", StringComparison.OrdinalIgnoreCase))
                {
                    chosen = obj;
                    break;
                }
            }

            if (chosen is null)
            {
                foreach (var node in assets)
                {
                    if (node is not JsonObject obj)
                        continue;
                    string? name = (string?)obj["name"];
                    if (!string.IsNullOrWhiteSpace(name) &&
                        name.EndsWith(".levipack", StringComparison.OrdinalIgnoreCase))
                    {
                        chosen = obj;
                        break;
                    }
                }
            }

            if (chosen is null)
            {
                notice?.Invoke($"no .levipack asset found in {resolvedRepo} {releaseTag}");
                return null;
            }

            string rawName = ((string?)chosen["name"] ?? "").Trim();
            string assetName = Path.GetFileName(rawName);
            if (assetName.Length == 0 || !string.Equals(assetName, rawName, StringComparison.Ordinal))
            {
                notice?.Invoke($"invalid asset name '{rawName}' in {resolvedRepo} {releaseTag}");
                return null;
            }

            string? downloadUrl = (string?)chosen["browser_download_url"];
            if (string.IsNullOrWhiteSpace(downloadUrl))
            {
                notice?.Invoke($"release asset {assetName} has no browser_download_url");
                return null;
            }
            AndroidSdkInstaller.ValidateDownloadUrl(downloadUrl);

            string? expectedSha256 = null;
            string? digestField = (string?)chosen["digest"];
            if (!string.IsNullOrWhiteSpace(digestField))
            {
                if (!TryParseSha256Digest(digestField, out expectedSha256))
                {
                    notice?.Invoke($"invalid digest '{digestField}' for release asset {assetName}");
                    return null;
                }
            }
            else
            {
                string shaAssetName = assetName + ".sha256";
                JsonObject? shaAsset = null;
                foreach (var node in assets)
                {
                    if (node is JsonObject obj &&
                        string.Equals(((string?)obj["name"])?.Trim(), shaAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        shaAsset = obj;
                        break;
                    }
                }
                if (shaAsset is not null)
                {
                    string? shaUrl = (string?)shaAsset["browser_download_url"];
                    if (string.IsNullOrWhiteSpace(shaUrl))
                    {
                        notice?.Invoke($"checksum asset {shaAssetName} has no browser_download_url");
                        return null;
                    }
                    AndroidSdkInstaller.ValidateDownloadUrl(shaUrl);
                    string? shaText = (fetchJson ?? DefaultFetchJson)(shaUrl);
                    if (!TryParseSha256FileText(shaText, out expectedSha256))
                    {
                        notice?.Invoke($"invalid SHA-256 checksum content from {shaAssetName}");
                        return null;
                    }
                }
            }

            string root = cacheRoot ?? Paths.Root;
            string releasesDir = Path.Combine(root, "cache", "android-mod", "releases");
            Directory.CreateDirectory(releasesDir);
            string destPath = Path.Combine(releasesDir, assetName);

            notice?.Invoke($"downloading {assetName} ({resolvedRepo} {releaseTag})");
            (downloadFile ?? DefaultDownloadFile)(downloadUrl, destPath);
            if (!File.Exists(destPath))
            {
                notice?.Invoke($"downloaded asset missing at {destPath}");
                return null;
            }

            if (expectedSha256 is not null)
            {
                try
                {
                    VerifySha256(destPath, expectedSha256);
                }
                catch (InvalidDataException)
                {
                    try { File.Delete(destPath); } catch (IOException) { }
                    throw;
                }
            }

            return ExtractLevipack(destPath, cacheRoot, sourceKind: "release");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or JsonException or InvalidOperationException or CliError)
        {
            notice?.Invoke($"failed to download Android mod release from {resolvedRepo}: {ex.Message}");
            return null;
        }
    }

    public static List<string> ListInstalledVersions(IAdbClient adb, string serial)
    {
        var (exit, stdout, _) = adb.Shell(serial, $"ls -1 {QuotePosixSingle(LeviMinecraftBaseDir)} 2>/dev/null", 10000);
        if (exit != 0 && string.IsNullOrWhiteSpace(stdout))
            return [];

        var versions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in stdout.Split('\n'))
        {
            string name = rawLine.Trim().TrimEnd('/');
            if (name.Length == 0)
                continue;
            if (name.StartsWith('.'))
                continue;
            if (string.Equals(name, "_shared", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(name, "com.mojang.minecraftpe", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!char.IsDigit(name[0]) || !name.Contains('.', StringComparison.Ordinal))
                continue;
            if (seen.Add(name))
                versions.Add(name);
        }

        versions.Sort(CompareVersionDesc);
        return versions;
    }

    // LeviLauncher stores per-version mod enablement/ordering in mods_config.json as a JSON array:
    // [{"name":"BeDD Android","enabled":true,"order":0}].
    public static string MergeModsConfigJson(string? existingJson, string modName = ModName)
    {
        JsonArray arr;
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            arr = new JsonArray();
        }
        else
        {
            try
            {
                arr = JsonNode.Parse(existingJson) as JsonArray ?? new JsonArray();
            }
            catch (JsonException)
            {
                arr = new JsonArray();
            }
        }

        int maxOrder = -1;
        bool found = false;
        foreach (var node in arr)
        {
            if (node is not JsonObject obj)
                continue;
            if (obj["order"] is JsonValue ov && ov.TryGetValue(out int ord) && ord > maxOrder)
                maxOrder = ord;
            if (obj["name"] is JsonValue nv &&
                nv.TryGetValue(out string? name) &&
                string.Equals(name, modName, StringComparison.Ordinal))
            {
                obj["enabled"] = true;
                found = true;
            }
        }

        if (!found)
        {
            arr.Add((JsonNode)new JsonObject
            {
                ["name"] = modName,
                ["enabled"] = true,
                ["order"] = maxOrder + 1,
            });
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, CompactJsonOptions))
            arr.WriteTo(writer);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static AndroidModEnsureReport EnsureCurrent(
        IAdbClient adb,
        string serial,
        string? from = null,
        string? versionFilter = null,
        bool force = false,
        bool allowDownload = false,
        string? repo = null,
        Action<string>? notice = null,
        string? cwd = null,
        string? appDir = null,
        string? cacheRoot = null,
        Func<string, string?>? fetchJson = null,
        Action<string, string>? downloadFile = null)
    {
        bool downloaded = false;
        AndroidModSource? source = FindSource(from, cwd, appDir, cacheRoot);
        if (source is null && allowDownload && string.IsNullOrWhiteSpace(from))
        {
            source = TryDownloadFromRelease(repo, cacheRoot, notice, fetchJson, downloadFile);
            if (source is not null)
                downloaded = true;
        }

        if (source is null)
            return new AndroidModEnsureReport(serial, null, null, false, []);

        var installed = ListInstalledVersions(adb, serial);
        List<string> targetVersions;
        if (!string.IsNullOrWhiteSpace(versionFilter))
        {
            string filter = versionFilter.Trim();
            targetVersions = installed
                .Where(v => string.Equals(v, filter, StringComparison.OrdinalIgnoreCase) ||
                            v.StartsWith(filter + ".", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (targetVersions.Count == 0)
            {
                throw CliError.NotFound(
                    "ERR_VERSION_NOT_FOUND",
                    $"Minecraft version '{filter}' not found under {LeviMinecraftBaseDir} on {serial}",
                    $"{Dispatcher.ProgramName} android mod install");
            }
        }
        else
        {
            targetVersions = installed;
        }

        if (targetVersions.Count == 0)
            return new AndroidModEnsureReport(serial, source.SoPath, source.Version, downloaded, []);

        var (pidExit, pidStdout, _) = adb.Shell(serial, $"pidof {LeviLauncherPackage}", 5000);
        bool isRunning = pidExit == 0 && pidStdout.Trim().Any(char.IsDigit);

        string localSoHash = ComputeFileSha256Hex(source.SoPath);
        string localManifestHash = ComputeFileSha256Hex(source.ManifestPath);

        var results = new List<AndroidModVersionResult>(targetVersions.Count);
        foreach (string ver in targetVersions)
        {
            string modsRoot = $"{LeviMinecraftBaseDir}/{ver}/mods";
            string remoteModDir = $"{modsRoot}/{ModName}";
            string remoteSo = $"{remoteModDir}/{EntryFile}";
            string remoteManifest = $"{remoteModDir}/{ManifestFile}";
            string remoteConfig = $"{modsRoot}/mods_config.json";

            var (remoteSoHash, remoteManifestHash) = QueryRemoteHashes(adb, serial, remoteSo, remoteManifest);
            string? existingConfig = ReadRemoteTextFile(adb, serial, remoteConfig);

            if (remoteSoHash is null)
            {
                EnsureRemoteDirectory(adb, serial, remoteModDir);
                adb.Push(serial, source.SoPath, remoteSo);
                adb.Push(serial, source.ManifestPath, remoteManifest);
                PushMergedModsConfig(adb, serial, remoteConfig, existingConfig);
                results.Add(new AndroidModVersionResult(ver, "installed", null, source.Version, remoteModDir));
                continue;
            }

            bool differs =
                !string.Equals(remoteSoHash, localSoHash, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(remoteManifestHash, localManifestHash, StringComparison.OrdinalIgnoreCase);

            if (differs)
            {
                string? remoteManifestText = ReadRemoteTextFile(adb, serial, remoteManifest);
                string? fromVersion = ParseManifestVersionFromText(remoteManifestText);

                if (isRunning && !force)
                {
                    results.Add(new AndroidModVersionResult(ver, "running", fromVersion, source.Version, remoteModDir));
                    continue;
                }

                EnsureRemoteDirectory(adb, serial, remoteModDir);
                adb.Push(serial, source.SoPath, remoteSo);
                adb.Push(serial, source.ManifestPath, remoteManifest);
                if (!IsModEnabled(existingConfig, ModName))
                    PushMergedModsConfig(adb, serial, remoteConfig, existingConfig);
                results.Add(new AndroidModVersionResult(ver, "updated", fromVersion, source.Version, remoteModDir));
                continue;
            }

            if (!IsModEnabled(existingConfig, ModName))
            {
                PushMergedModsConfig(adb, serial, remoteConfig, existingConfig);
                results.Add(new AndroidModVersionResult(ver, "enabled", source.Version, source.Version, remoteModDir));
            }
            else
            {
                results.Add(new AndroidModVersionResult(ver, "current", source.Version, source.Version, remoteModDir));
            }
        }

        return new AndroidModEnsureReport(serial, source.SoPath, source.Version, downloaded, results);
    }

    public static AndroidModEnsureReport EnsureCurrentOrThrow(
        IAdbClient adb,
        string serial,
        string? from = null,
        string? versionFilter = null,
        bool force = false,
        bool allowDownload = false,
        string? repo = null,
        Action<string>? notice = null,
        string? cwd = null,
        string? appDir = null,
        string? cacheRoot = null,
        Func<string, string?>? fetchJson = null,
        Action<string, string>? downloadFile = null)
    {
        var report = EnsureCurrent(
            adb,
            serial,
            from: from,
            versionFilter: versionFilter,
            force: force,
            allowDownload: allowDownload,
            repo: repo,
            notice: notice,
            cwd: cwd,
            appDir: appDir,
            cacheRoot: cacheRoot,
            fetchJson: fetchJson,
            downloadFile: downloadFile);

        if (report.SourcePath is null)
        {
            throw CliError.NotFound(
                "ERR_MOD_SOURCE",
                $"found no Android BeDD mod build ({EntryFile} + {ManifestFile} or bedd_android-*.levipack)",
                $"{Dispatcher.ProgramName} android mod install --from <dir-or-levipack> (or --download)");
        }

        if (report.Versions.Count == 0)
        {
            throw CliError.NotFound(
                "ERR_LEVI_MC_NOT_FOUND",
                $"no LeviLauncher Minecraft versions found under {LeviMinecraftBaseDir} on {serial}",
                $"open LeviLauncher to install a Minecraft version first, or pass --levipack");
        }

        return report;
    }

    internal static AndroidModSource ExtractLevipack(string levipackPath, string? cacheRoot = null, string sourceKind = "levipack")
    {
        string fullPath = Path.GetFullPath(levipackPath);
        if (!File.Exists(fullPath))
            throw CliError.NotFound("ERR_FILE_NOT_FOUND", $"Android mod package not found: '{fullPath}'");

        byte[] fileHash;
        using (var fs = File.OpenRead(fullPath))
            fileHash = SHA256.HashData(fs);
        string hash16 = Convert.ToHexString(fileHash)[..16].ToLowerInvariant();

        string root = cacheRoot ?? Paths.Root;
        string extractDir = Path.Combine(root, "cache", "android-mod", "extract", hash16);
        string soOut = Path.Combine(extractDir, EntryFile);
        string manifestOut = Path.Combine(extractDir, ManifestFile);

        if (!File.Exists(soOut) || !File.Exists(manifestOut))
        {
            using var archive = ZipFile.OpenRead(fullPath);
            ZipArchiveEntry? manifestEntry = null;
            var soCandidates = new List<ZipArchiveEntry>();

            foreach (var entry in archive.Entries)
            {
                string normalized = entry.FullName.Replace('\\', '/');
                if (normalized.EndsWith('/'))
                    continue;
                string fileName = Path.GetFileName(normalized);
                if (manifestEntry is null && string.Equals(fileName, ManifestFile, StringComparison.OrdinalIgnoreCase))
                    manifestEntry = entry;
                else if (string.Equals(fileName, EntryFile, StringComparison.OrdinalIgnoreCase))
                    soCandidates.Add(entry);
            }

            ZipArchiveEntry? soEntry = SelectBestSoEntry(soCandidates, manifestEntry);
            if (manifestEntry is null || soEntry is null)
            {
                throw CliError.Failure(
                    "ERR_MOD_SOURCE",
                    $"invalid .levipack '{fullPath}': missing {ManifestFile} or {EntryFile}");
            }

            Directory.CreateDirectory(extractDir);
            ExtractEntryAtomic(soEntry, soOut);
            ExtractEntryAtomic(manifestEntry, manifestOut);
        }

        string? version = ParseManifestVersionFromFile(manifestOut);
        return new AndroidModSource(soOut, manifestOut, fullPath, version, sourceKind);
    }

    private static ZipArchiveEntry? SelectBestSoEntry(List<ZipArchiveEntry> candidates, ZipArchiveEntry? manifestEntry)
    {
        if (candidates.Count == 0)
            return null;
        if (candidates.Count == 1)
            return candidates[0];

        if (manifestEntry is not null)
        {
            string manifestDir = Path.GetDirectoryName(manifestEntry.FullName.Replace('\\', '/'))?.Replace('\\', '/') ?? "";
            var sameDir = candidates.FirstOrDefault(c =>
                string.Equals(
                    Path.GetDirectoryName(c.FullName.Replace('\\', '/'))?.Replace('\\', '/') ?? "",
                    manifestDir,
                    StringComparison.OrdinalIgnoreCase));
            if (sameDir is not null)
                return sameDir;
        }

        return candidates.FirstOrDefault(c => c.FullName.Contains("arm64-v8a", StringComparison.OrdinalIgnoreCase))
               ?? candidates[0];
    }

    private static void ExtractEntryAtomic(ZipArchiveEntry entry, string destPath)
    {
        string tmp = destPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var src = entry.Open())
            using (var dst = File.Create(tmp))
                src.CopyTo(dst);
            File.Move(tmp, destPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch (IOException)
            {
            }
        }
    }

    private static AndroidModSource? ResolveExplicitPath(string fullPath, string label, string? cacheRoot)
    {
        if (Directory.Exists(fullPath))
            return ResolveLooseDir(fullPath, sourceKind: "dir");
        if (File.Exists(fullPath) && fullPath.EndsWith(".levipack", StringComparison.OrdinalIgnoreCase))
            return ExtractLevipack(fullPath, cacheRoot, sourceKind: "levipack");
        if (File.Exists(fullPath))
        {
            try
            {
                return ExtractLevipack(fullPath, cacheRoot, sourceKind: "levipack");
            }
            catch (InvalidDataException ex)
            {
                throw CliError.Failure("ERR_MOD_SOURCE", $"{fullPath} ({label}) is not a valid .levipack archive: {ex.Message}");
            }
        }
        return null;
    }

    private static AndroidModSource? ResolveDirectoryOrLevipack(string path, string? cacheRoot, bool allowLevipackInDir)
    {
        if (File.Exists(path) && path.EndsWith(".levipack", StringComparison.OrdinalIgnoreCase))
            return ExtractLevipack(path, cacheRoot, sourceKind: "levipack");

        if (!Directory.Exists(path))
            return null;

        var loose = ResolveLooseDir(path, sourceKind: "dir");
        if (loose is not null)
            return loose;

        if (!allowLevipackInDir)
            return null;

        string? pack = Directory.EnumerateFiles(path, "bedd_android-*.levipack")
            .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        pack ??= Directory.EnumerateFiles(path, "*.levipack")
            .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        return pack is not null ? ExtractLevipack(pack, cacheRoot, sourceKind: "levipack") : null;
    }

    private static AndroidModSource? ResolveLooseDir(string dir, string sourceKind)
    {
        string soPath = Path.Combine(dir, EntryFile);
        string manifestPath = Path.Combine(dir, ManifestFile);
        if (!File.Exists(soPath) || !File.Exists(manifestPath))
            return null;
        string? version = ParseManifestVersionFromFile(manifestPath);
        return new AndroidModSource(Path.GetFullPath(soPath), Path.GetFullPath(manifestPath), null, version, sourceKind);
    }

    private static IEnumerable<string> GetAppModDirs(string? appDir)
    {
        if (!string.IsNullOrWhiteSpace(appDir))
        {
            yield return Path.Combine(Path.GetFullPath(appDir.Trim()), "mod", "android");
            yield break;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                string d = Path.Combine(exeDir, "mod", "android");
                if (seen.Add(d))
                    yield return d;
            }
        }
        string baseModDir = Path.Combine(AppContext.BaseDirectory, "mod", "android");
        if (seen.Add(baseModDir))
            yield return baseModDir;
    }

    private static readonly Regex RepoRegex = new(@"^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant);

    internal static string ResolveRepo(string? repo)
    {
        string candidate;
        if (!string.IsNullOrWhiteSpace(repo))
            candidate = repo.Trim();
        else if (Environment.GetEnvironmentVariable("BEDD_ANDROID_MOD_REPO") is { } envRepo && !string.IsNullOrWhiteSpace(envRepo))
            candidate = envRepo.Trim();
        else
            candidate = DefaultReleaseRepo;

        if (!RepoRegex.IsMatch(candidate) ||
            candidate.Contains("..", StringComparison.Ordinal) ||
            candidate.Split('/').Any(s => s is "." or ".."))
        {
            throw CliError.Usage($"invalid GitHub repository '{candidate}'; expected 'owner/repo'");
        }
        return candidate;
    }

    internal static bool TryParseSha256Digest(string? digest, out string? hex)
    {
        hex = null;
        if (string.IsNullOrWhiteSpace(digest))
            return false;
        string trimmed = digest.Trim();
        if (!trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            return false;
        string candidate = trimmed["sha256:".Length..].Trim();
        if (!IsHex64(candidate))
            return false;
        hex = candidate.ToLowerInvariant();
        return true;
    }

    internal static bool TryParseSha256FileText(string? content, out string? hex)
    {
        hex = null;
        if (string.IsNullOrWhiteSpace(content))
            return false;
        foreach (string rawLine in content.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length < 64)
                continue;
            int sep = line.IndexOfAny([' ', '\t']);
            string token = sep >= 0 ? line[..sep] : line;
            if (IsHex64(token))
            {
                hex = token.ToLowerInvariant();
                return true;
            }
        }
        return false;
    }

    internal static void VerifySha256(string filePath, string expectedSha256Hex)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex) || !IsHex64(expectedSha256Hex.Trim()))
            throw new InvalidDataException($"invalid expected SHA-256 digest '{expectedSha256Hex}'");
        string expected = expectedSha256Hex.Trim();
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        string actual = Convert.ToHexString(hash).ToLowerInvariant();
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SHA-256 mismatch for '{Path.GetFileName(filePath)}': expected {expected}, got {actual}");
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("BeDD");
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    private static string? DefaultFetchJson(string url)
    {
        AndroidSdkInstaller.ValidateDownloadUrl(url);
        return SharedHttp.Value.GetStringAsync(url).GetAwaiter().GetResult();
    }

    private static void DefaultDownloadFile(string url, string destPath)
    {
        AndroidSdkInstaller.ValidateDownloadUrl(url);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destPath))!);
        string tmp = destPath + ".download";
        try
        {
            using (var resp = SharedHttp.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                resp.EnsureSuccessStatusCode();
                using var src = resp.Content.ReadAsStream();
                using var dst = File.Create(tmp);
                src.CopyTo(dst);
            }
            File.Move(tmp, destPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch (IOException)
            {
            }
        }
    }

    private static (string? SoHash, string? ManifestHash) QueryRemoteHashes(
        IAdbClient adb,
        string serial,
        string remoteSo,
        string remoteManifest)
    {
        var (_, stdout, _) = adb.Shell(
            serial,
            $"sha256sum {QuotePosixSingle(remoteSo)} {QuotePosixSingle(remoteManifest)} 2>/dev/null",
            10000);

        string? soHash = null;
        string? manifestHash = null;
        foreach (string rawLine in stdout.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length < 66)
                continue;
            int spaceIdx = line.IndexOfAny([' ', '\t']);
            if (spaceIdx != 64)
                continue;
            string hex = line[..64];
            if (!IsHex64(hex))
                continue;
            string path = line[(spaceIdx + 1)..].Trim();
            if (string.Equals(path, remoteSo, StringComparison.Ordinal) ||
                path.EndsWith("/" + EntryFile, StringComparison.Ordinal))
            {
                soHash = hex.ToLowerInvariant();
            }
            else if (string.Equals(path, remoteManifest, StringComparison.Ordinal) ||
                     path.EndsWith("/" + ManifestFile, StringComparison.Ordinal))
            {
                manifestHash = hex.ToLowerInvariant();
            }
        }
        return (soHash, manifestHash);
    }

    private static string? ReadRemoteTextFile(IAdbClient adb, string serial, string remotePath)
    {
        var (exit, stdout, _) = adb.Shell(serial, $"cat {QuotePosixSingle(remotePath)} 2>/dev/null", 10000);
        return exit == 0 ? stdout : null;
    }

    private static void EnsureRemoteDirectory(IAdbClient adb, string serial, string remoteDir)
    {
        var (exit, stdout, stderr) = adb.Shell(serial, $"mkdir -p {QuotePosixSingle(remoteDir)}", 10000);
        if (exit != 0)
        {
            string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            throw CliError.Failure("ERR_ADB_SHELL", $"failed to create directory '{remoteDir}' on {serial} (exit {exit}): {detail}");
        }
    }

    private static void PushMergedModsConfig(IAdbClient adb, string serial, string remoteConfig, string? existingJson)
    {
        string merged = MergeModsConfigJson(existingJson, ModName);
        string tmpFile = Path.Combine(Path.GetTempPath(), $"bedd-mods-config-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmpFile, merged, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            adb.Push(serial, tmpFile, remoteConfig);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpFile))
                    File.Delete(tmpFile);
            }
            catch (IOException)
            {
            }
        }
    }

    internal static bool IsModEnabled(string? existingJson, string modName = ModName)
    {
        if (string.IsNullOrWhiteSpace(existingJson))
            return false;
        try
        {
            if (JsonNode.Parse(existingJson) is not JsonArray arr)
                return false;
            foreach (var node in arr)
            {
                if (node is not JsonObject obj)
                    continue;
                if (obj["name"] is JsonValue nv &&
                    nv.TryGetValue(out string? name) &&
                    string.Equals(name, modName, StringComparison.Ordinal))
                {
                    return obj["enabled"] is JsonValue ev && ev.TryGetValue(out bool en) && en;
                }
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ParseManifestVersionFromFile(string path)
    {
        try
        {
            return ParseManifestVersionFromText(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ParseManifestVersionFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            return (string?)JsonNode.Parse(text)?["version"];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string ComputeFileSha256Hex(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static bool IsHex64(string s)
    {
        if (s.Length != 64)
            return false;
        foreach (char c in s)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok)
                return false;
        }
        return true;
    }

    private static int CompareVersionDesc(string a, string b)
    {
        string[] pa = a.Split('.');
        string[] pb = b.Split('.');
        int count = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < count; i++)
        {
            string sa = i < pa.Length ? pa[i] : "0";
            string sb = i < pb.Length ? pb[i] : "0";
            bool naOk = int.TryParse(sa, NumberStyles.Integer, CultureInfo.InvariantCulture, out int na);
            bool nbOk = int.TryParse(sb, NumberStyles.Integer, CultureInfo.InvariantCulture, out int nb);
            if (naOk && nbOk)
            {
                if (na != nb)
                    return nb.CompareTo(na);
            }
            else
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(sb, sa);
                if (cmp != 0)
                    return cmp;
            }
        }
        return StringComparer.OrdinalIgnoreCase.Compare(b, a);
    }

    private static string QuotePosixSingle(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
