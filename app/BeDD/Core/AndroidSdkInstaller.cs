using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BeDD.Cli;

namespace BeDD.Core;

public sealed record SdkPackageArchive(
    string PackagePath,
    string DownloadUrl,
    long SizeBytes,
    string? Sha1Hex,
    int ApiLevel = 0,
    string? Tag = null,
    string? Abi = null);

public sealed record HostVirtualizationInfo(
    bool WhpxAvailable,
    string Summary,
    string? Hint);

public sealed record AndroidVmSetupOptions(
    string? SdkRoot = null,
    int ApiLevel = 0,
    bool PlayStore = true,
    bool SkipImage = false,
    bool Force = false);

public sealed record AndroidVmSetupResult(
    string SdkRoot,
    string AdbPath,
    string EmulatorPath,
    string? SystemImagePath,
    int? SystemImageApi,
    string? SystemImageTag,
    IReadOnlyList<string> InstalledComponents,
    IReadOnlyList<string> SkippedComponents,
    HostVirtualizationInfo Virtualization);

// Pure-C# zero-Java installer for Android platform-tools (adb.exe), emulator, and x86_64 system images.
public static class AndroidSdkInstaller
{
    public const string DefaultRepoBaseUrl = "https://dl.google.com/android/repository/";
    public const string DefaultPlatformToolsUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";

    private static readonly Regex SysImgPathRegex = new(
        @"^system-images;android-(\d+);([^;]+);x86_64$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HttpClient Http = CreateHttp();

    public static string ManagedSdkRoot => Path.Combine(Paths.Root, "sdk");

    public static bool AutoDownloadDisabled
    {
        get
        {
            string? val = Environment.GetEnvironmentVariable("BEDD_NO_AUTO_DOWNLOAD");
            if (string.IsNullOrWhiteSpace(val))
                return false;
            string trimmed = val.Trim();
            return trimmed.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static string EnsureAdb(
        Action<string>? notice = null,
        string? sdkRoot = null,
        Action<string, string>? downloadFile = null,
        Func<string, string>? fetchText = null)
    {
        string root = string.IsNullOrWhiteSpace(sdkRoot)
            ? ManagedSdkRoot
            : Path.GetFullPath(sdkRoot.Trim());
        string target = Path.Combine(root, "platform-tools", "adb.exe");
        if (File.Exists(target))
            return target;

        string? envUrl = Environment.GetEnvironmentVariable("BEDD_ADB_URL");
        string url;
        string? expectedSha1 = null;
        bool requireChecksum = false;

        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            url = envUrl.Trim();
            ValidateDownloadUrl(url);
        }
        else if (downloadFile is null || fetchText is not null)
        {
            string repoBase = ResolveRepoBaseUrl();
            ValidateDownloadUrl(repoBase);
            bool isDefaultRepo = IsDefaultGoogleRepo(repoBase);
            Func<string, string> fetch = fetchText ?? FetchString;
            string repoXmlUrl = $"{repoBase}repository2-3.xml";
            ValidateDownloadUrl(repoXmlUrl);
            string xml = fetch(repoXmlUrl);
            SdkPackageArchive? pkg = ParseToolPackageXml(xml, "platform-tools", repoBase);
            if (pkg is not null)
            {
                url = pkg.DownloadUrl;
                expectedSha1 = pkg.Sha1Hex;
                requireChecksum = isDefaultRepo;
            }
            else if (isDefaultRepo)
            {
                throw CliError.NotFound(
                    "ERR_ANDROID_PACKAGE_NOT_FOUND",
                    "Android platform-tools (windows) package not found in repository XML");
            }
            else
            {
                url = DefaultPlatformToolsUrl;
            }
            ValidateDownloadUrl(url);
        }
        else
        {
            // Offline unit-test stub injecting downloadFile without fetchText.
            url = DefaultPlatformToolsUrl;
            ValidateDownloadUrl(url);
        }

        string downloadsDir = Path.Combine(root, ".downloads");
        Directory.CreateDirectory(downloadsDir);
        string zipPath = Path.Combine(downloadsDir, $"platform-tools-{Guid.NewGuid():N}.zip");

        notice?.Invoke($"downloading Android platform-tools into {root}");
        Action<string, string> downloader = downloadFile ?? ((u, dest) => DownloadFile(u, dest, notice));
        try
        {
            downloader(url, zipPath);
            VerifySha1(zipPath, expectedSha1, requireChecksum);
            ExtractZipWithOptionalPrefix(zipPath, root, "platform-tools");
        }
        finally
        {
            TryDeleteFile(zipPath);
        }

        if (!File.Exists(target))
            throw new InvalidOperationException($"adb.exe not found after extracting platform-tools into '{root}'");

        return target;
    }

    public static SdkPackageArchive? ParseToolPackageXml(
        string xml,
        string packagePath,
        string repoBaseUrl = DefaultRepoBaseUrl,
        bool requireX64 = false)
    {
        if (string.IsNullOrWhiteSpace(xml) || string.IsNullOrWhiteSpace(packagePath))
            return null;

        XDocument doc = XDocument.Parse(xml);
        var candidates = new List<(bool IsStable, int Major, int Minor, int Micro, int Index, SdkPackageArchive Archive)>();
        int index = 0;

        foreach (XElement pkg in doc.Descendants().Where(e => e.Name.LocalName == "remotePackage"))
        {
            string? path = pkg.Attribute("path")?.Value?.Trim();
            if (string.IsNullOrEmpty(path) || !path.Equals(packagePath.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            bool isStable = IsStableChannel(pkg);
            var (major, minor, micro) = ReadRevision(pkg);

            foreach (XElement archive in pkg.Descendants().Where(e => e.Name.LocalName == "archive"))
            {
                string? hostOs = ElementValue(archive, "host-os");
                if (!string.Equals(hostOs, "windows", StringComparison.OrdinalIgnoreCase))
                    continue;

                XElement? complete = archive.Elements().FirstOrDefault(e => e.Name.LocalName == "complete");
                if (complete is null)
                    continue;

                string? rawUrl = ElementValue(complete, "url");
                if (string.IsNullOrWhiteSpace(rawUrl))
                    continue;

                if (requireX64)
                {
                    string? hostArch = ElementValue(archive, "host-arch");
                    if (!string.IsNullOrWhiteSpace(hostArch))
                    {
                        if (!hostArch.Equals("x64", StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    else if (rawUrl.Contains("aarch64", StringComparison.OrdinalIgnoreCase) ||
                             rawUrl.Contains("arm64", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                string resolvedUrl = ResolveUrl(rawUrl, repoBaseUrl);
                long size = ParseSize(complete);
                string? sha1 = ParseSha1(complete);

                candidates.Add((isStable, major, minor, micro, index++,
                    new SdkPackageArchive(path, resolvedUrl, size, sha1)));
                break;
            }
        }

        if (candidates.Count == 0)
            return null;

        candidates.Sort(static (a, b) =>
        {
            int c = b.IsStable.CompareTo(a.IsStable);
            if (c != 0) return c;
            c = b.Major.CompareTo(a.Major);
            if (c != 0) return c;
            c = b.Minor.CompareTo(a.Minor);
            if (c != 0) return c;
            c = b.Micro.CompareTo(a.Micro);
            if (c != 0) return c;
            return a.Index.CompareTo(b.Index);
        });

        return candidates[0].Archive;
    }

    public static SdkPackageArchive? ParseSystemImageXml(
        string xml,
        string tag,
        int preferredApiLevel = 0,
        string repoBaseUrl = DefaultRepoBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(xml) || string.IsNullOrWhiteSpace(tag))
            return null;

        string targetTag = tag.Trim();
        XDocument doc = XDocument.Parse(xml);
        var candidates = new List<(bool IsStable, int ApiLevel, int Major, int Minor, int Micro, int Index, SdkPackageArchive Archive)>();
        int index = 0;

        foreach (XElement pkg in doc.Descendants().Where(e => e.Name.LocalName == "remotePackage"))
        {
            string? path = pkg.Attribute("path")?.Value?.Trim();
            if (string.IsNullOrEmpty(path))
                continue;

            var m = SysImgPathRegex.Match(path);
            if (!m.Success)
                continue;

            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int apiLevel) || apiLevel <= 0)
                continue;

            string pkgTag = m.Groups[2].Value;
            if (pkgTag.Contains("ps16k", StringComparison.OrdinalIgnoreCase) ||
                !pkgTag.Equals(targetTag, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (preferredApiLevel > 0 && apiLevel != preferredApiLevel)
                continue;

            bool isStable = IsStableChannel(pkg);
            var (major, minor, micro) = ReadRevision(pkg);

            foreach (XElement archive in pkg.Descendants().Where(e => e.Name.LocalName == "archive"))
            {
                string? hostOs = ElementValue(archive, "host-os");
                if (!string.IsNullOrWhiteSpace(hostOs) &&
                    !hostOs.Equals("windows", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                XElement? complete = archive.Elements().FirstOrDefault(e => e.Name.LocalName == "complete");
                if (complete is null)
                    continue;

                string? rawUrl = ElementValue(complete, "url");
                if (string.IsNullOrWhiteSpace(rawUrl))
                    continue;

                string resolvedUrl = ResolveUrl(rawUrl, repoBaseUrl);
                long size = ParseSize(complete);
                string? sha1 = ParseSha1(complete);

                candidates.Add((isStable, apiLevel, major, minor, micro, index++,
                    new SdkPackageArchive(path, resolvedUrl, size, sha1, ApiLevel: apiLevel, Tag: pkgTag, Abi: "x86_64")));
                break;
            }
        }

        if (candidates.Count == 0)
            return null;

        var stablePool = candidates.Where(c => c.IsStable).ToList();
        var pool = stablePool.Count > 0 ? stablePool : candidates;

        if (preferredApiLevel <= 0)
        {
            var cappedPool = pool.Where(c => c.ApiLevel <= 36).ToList();
            if (cappedPool.Count > 0)
                pool = cappedPool;
        }

        pool.Sort(static (a, b) =>
        {
            int c = b.IsStable.CompareTo(a.IsStable);
            if (c != 0) return c;
            c = b.ApiLevel.CompareTo(a.ApiLevel);
            if (c != 0) return c;
            c = b.Major.CompareTo(a.Major);
            if (c != 0) return c;
            c = b.Minor.CompareTo(a.Minor);
            if (c != 0) return c;
            c = b.Micro.CompareTo(a.Micro);
            if (c != 0) return c;
            return a.Index.CompareTo(b.Index);
        });

        return pool[0].Archive;
    }

    public static HostVirtualizationInfo CheckHostVirtualization()
    {
        string whpxDll = Path.Combine(Environment.SystemDirectory, "WinHvPlatform.dll");
        if (File.Exists(whpxDll))
        {
            return new HostVirtualizationInfo(
                true,
                "Windows Hypervisor Platform (WinHvPlatform.dll) detected",
                null);
        }

        return new HostVirtualizationInfo(
            false,
            "Windows Hypervisor Platform not detected",
            "Enable 'Windows Hypervisor Platform' in Windows Features (or install Android Emulator Hypervisor Driver) for fast x86_64 emulation.");
    }

    public static AndroidVmSetupResult SetupVmEnvironment(
        AndroidVmSetupOptions options,
        Action<string>? notice = null,
        Func<string, string>? fetchText = null,
        Action<string, string>? downloadFile = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        string root = ResolveSetupSdkRoot(options.SdkRoot);
        Directory.CreateDirectory(root);

        string repoBase = ResolveRepoBaseUrl();
        ValidateDownloadUrl(repoBase);
        bool isDefaultRepo = IsDefaultGoogleRepo(repoBase);
        Func<string, string> fetch = fetchText ?? FetchString;
        Action<string, string> download = downloadFile ?? ((url, dest) => DownloadFile(url, dest, notice));

        string downloadsDir = Path.Combine(root, ".downloads");
        var installed = new List<string>();
        var skipped = new List<string>();
        string? repoXml = null;
        string GetRepoXml()
        {
            if (repoXml is null)
            {
                string repoXmlUrl = $"{repoBase}repository2-3.xml";
                ValidateDownloadUrl(repoXmlUrl);
                repoXml = fetch(repoXmlUrl);
            }
            return repoXml;
        }

        // Step 1: platform-tools (adb.exe)
        string adbPath = Path.Combine(root, "platform-tools", "adb.exe");
        if (options.Force || !File.Exists(adbPath))
        {
            string xml = GetRepoXml();
            SdkPackageArchive? parsedPt = ParseToolPackageXml(xml, "platform-tools", repoBase);
            bool usingCustomAdbUrl = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BEDD_ADB_URL"));
            SdkPackageArchive pkg = parsedPt
                ?? (usingCustomAdbUrl || !isDefaultRepo
                    ? new SdkPackageArchive("platform-tools", ResolveFallbackPlatformToolsUrl(), 0, null)
                    : throw CliError.NotFound(
                        "ERR_ANDROID_PACKAGE_NOT_FOUND",
                        "Android platform-tools (windows) package not found in repository XML"));
            ValidateDownloadUrl(pkg.DownloadUrl);

            notice?.Invoke($"installing {pkg.PackagePath} from {pkg.DownloadUrl}");
            Directory.CreateDirectory(downloadsDir);
            string zipPath = Path.Combine(downloadsDir, $"platform-tools-{Guid.NewGuid():N}.zip");
            try
            {
                download(pkg.DownloadUrl, zipPath);
                VerifySha1(zipPath, pkg.Sha1Hex, requireChecksum: isDefaultRepo && parsedPt is not null);
                ExtractZipWithOptionalPrefix(zipPath, root, "platform-tools");
            }
            finally
            {
                TryDeleteFile(zipPath);
            }

            if (!File.Exists(adbPath))
                throw new InvalidOperationException($"adb.exe not found after extracting platform-tools into '{root}'");
            installed.Add("platform-tools");
        }
        else
        {
            skipped.Add("platform-tools");
        }

        // Step 2: emulator
        string emulatorPath = Path.Combine(root, "emulator", "emulator.exe");
        if (options.Force || !File.Exists(emulatorPath))
        {
            string xml = GetRepoXml();
            SdkPackageArchive pkg = ParseToolPackageXml(xml, "emulator", repoBase, requireX64: true)
                ?? throw CliError.NotFound(
                    "ERR_ANDROID_PACKAGE_NOT_FOUND",
                    "Android emulator (windows x64) package not found in repository XML");
            ValidateDownloadUrl(pkg.DownloadUrl);

            notice?.Invoke($"installing {pkg.PackagePath} from {pkg.DownloadUrl}");
            Directory.CreateDirectory(downloadsDir);
            string zipPath = Path.Combine(downloadsDir, $"emulator-{Guid.NewGuid():N}.zip");
            try
            {
                download(pkg.DownloadUrl, zipPath);
                VerifySha1(zipPath, pkg.Sha1Hex, requireChecksum: isDefaultRepo);
                ExtractZipWithOptionalPrefix(zipPath, root, "emulator");
            }
            finally
            {
                TryDeleteFile(zipPath);
            }

            if (!File.Exists(emulatorPath))
                throw new InvalidOperationException($"emulator.exe not found after extracting emulator into '{root}'");
            installed.Add("emulator");
        }
        else
        {
            skipped.Add("emulator");
        }

        // Step 3: x86_64 system image
        string? systemImagePath = null;
        int? systemImageApi = null;
        string? systemImageTag = null;

        if (!options.SkipImage)
        {
            string tag = options.PlayStore ? "google_apis_playstore" : "google_apis";
            var existing = AndroidVmManager.ScanSystemImages(root)
                .Where(i => i.Abi.Equals("x86_64", StringComparison.OrdinalIgnoreCase) &&
                            i.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase) &&
                            (options.ApiLevel <= 0 || i.ApiLevel == options.ApiLevel))
                .OrderByDescending(i => i.ApiLevel)
                .FirstOrDefault();

            if (existing is not null && !options.Force)
            {
                systemImagePath = existing.FullPath;
                systemImageApi = existing.ApiLevel;
                systemImageTag = existing.Tag;
                skipped.Add($"system-images;android-{existing.ApiLevel};{existing.Tag};{existing.Abi}");
            }
            else
            {
                string sysImgRepoBase = $"{repoBase}sys-img/{tag}/";
                string sysImgXmlUrl = $"{sysImgRepoBase}sys-img2-3.xml";
                ValidateDownloadUrl(sysImgXmlUrl);
                string sysImgXml = fetch(sysImgXmlUrl);
                SdkPackageArchive pkg = ParseSystemImageXml(sysImgXml, tag, options.ApiLevel, sysImgRepoBase)
                    ?? throw CliError.NotFound(
                        "ERR_ANDROID_IMAGE_NOT_FOUND",
                        options.ApiLevel > 0
                            ? $"no x86_64 '{tag}' system image found for API {options.ApiLevel} in repository XML"
                            : $"no x86_64 '{tag}' system image found in repository XML");
                ValidateDownloadUrl(pkg.DownloadUrl);

                notice?.Invoke($"installing {pkg.PackagePath} from {pkg.DownloadUrl}");
                Directory.CreateDirectory(downloadsDir);
                string zipPath = Path.Combine(downloadsDir, $"sysimg-{pkg.ApiLevel}-{tag}-{Guid.NewGuid():N}.zip");
                string tagDir = Path.Combine(root, "system-images", $"android-{pkg.ApiLevel}", tag);
                try
                {
                    download(pkg.DownloadUrl, zipPath);
                    VerifySha1(zipPath, pkg.Sha1Hex, requireChecksum: isDefaultRepo);
                    ExtractZipWithOptionalPrefix(zipPath, tagDir, "x86_64");
                }
                finally
                {
                    TryDeleteFile(zipPath);
                }

                systemImagePath = Path.Combine(tagDir, "x86_64");
                systemImageApi = pkg.ApiLevel;
                systemImageTag = pkg.Tag ?? tag;
                installed.Add(pkg.PackagePath);
            }
        }

        HostVirtualizationInfo virtualization = CheckHostVirtualization();
        return new AndroidVmSetupResult(
            root,
            adbPath,
            emulatorPath,
            systemImagePath,
            systemImageApi,
            systemImageTag,
            installed,
            skipped,
            virtualization);
    }

    private static string ResolveSetupSdkRoot(string? explicitSdkRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitSdkRoot))
            return Path.GetFullPath(explicitSdkRoot.Trim());

        string? detected = AndroidVmManager.FindAndroidSdkPath();
        if (!string.IsNullOrWhiteSpace(detected) && IsDirectoryWritable(detected))
            return detected;

        return ManagedSdkRoot;
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return false;
            string probe = Path.Combine(dir, $".bedd-write-{Guid.NewGuid():N}");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string ResolveRepoBaseUrl()
    {
        string? env = Environment.GetEnvironmentVariable("BEDD_ANDROID_REPO_URL");
        if (string.IsNullOrWhiteSpace(env))
            return DefaultRepoBaseUrl;
        string trimmed = env.Trim();
        return trimmed.EndsWith('/') ? trimmed : trimmed + "/";
    }

    private static string ResolveFallbackPlatformToolsUrl()
    {
        string? env = Environment.GetEnvironmentVariable("BEDD_ADB_URL");
        return !string.IsNullOrWhiteSpace(env) ? env.Trim() : DefaultPlatformToolsUrl;
    }

    private static bool IsStableChannel(XElement pkg)
    {
        XElement? channelRef = pkg.Elements().FirstOrDefault(e => e.Name.LocalName == "channelRef");
        string? refAttr = channelRef?.Attribute("ref")?.Value?.Trim();
        return string.IsNullOrEmpty(refAttr) || refAttr.Equals("channel-0", StringComparison.OrdinalIgnoreCase);
    }

    private static (int Major, int Minor, int Micro) ReadRevision(XElement pkg)
    {
        XElement? rev = pkg.Elements().FirstOrDefault(e => e.Name.LocalName == "revision");
        if (rev is null)
            return (0, 0, 0);
        return (ParseIntElement(rev, "major"), ParseIntElement(rev, "minor"), ParseIntElement(rev, "micro"));
    }

    private static int ParseIntElement(XElement parent, string localName)
    {
        string? raw = ElementValue(parent, localName);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
    }

    private static string? ElementValue(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value?.Trim();

    private static long ParseSize(XElement complete)
    {
        string? raw = ElementValue(complete, "size");
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long size) ? size : 0;
    }

    private static string? ParseSha1(XElement complete)
    {
        var checksums = complete.Elements().Where(e => e.Name.LocalName == "checksum").ToList();
        foreach (XElement cs in checksums)
        {
            string? type = cs.Attribute("type")?.Value?.Trim();
            if (string.Equals(type, "sha1", StringComparison.OrdinalIgnoreCase))
            {
                string val = cs.Value.Trim();
                if (val.Length > 0)
                    return val.ToLowerInvariant();
            }
        }

        foreach (XElement cs in checksums)
        {
            string val = cs.Value.Trim();
            if (val.Length == 40 && val.All(char.IsAsciiHexDigit))
                return val.ToLowerInvariant();
        }

        return null;
    }

    private static string ResolveUrl(string url, string repoBaseUrl)
    {
        string trimmed = url.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        string baseUrl = string.IsNullOrWhiteSpace(repoBaseUrl) ? DefaultRepoBaseUrl : repoBaseUrl.Trim();
        if (!baseUrl.EndsWith('/'))
            baseUrl += "/";
        return baseUrl + trimmed.TrimStart('/');
    }

    internal static void ValidateDownloadUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
            throw new InvalidOperationException($"invalid download URL '{url}'");

        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return;

        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            string host = uri.DnsSafeHost;
            bool isLoopback = uri.IsLoopback ||
                              host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                              host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                              host.Equals("::1", StringComparison.OrdinalIgnoreCase);
            if (isLoopback || IsInsecureHttpAllowed())
                return;

            throw new InvalidOperationException(
                $"refusing insecure HTTP download URL '{url}'; use https:// (or set BEDD_ALLOW_INSECURE_HTTP=1 to override)");
        }

        throw new InvalidOperationException(
            $"unsupported download URL scheme '{uri.Scheme}' in '{url}'; expected https://");
    }

    private static bool IsInsecureHttpAllowed()
    {
        string? val = Environment.GetEnvironmentVariable("BEDD_ALLOW_INSECURE_HTTP");
        if (string.IsNullOrWhiteSpace(val))
            return false;
        string trimmed = val.Trim();
        return trimmed.Equals("1", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDefaultGoogleRepo(string repoBaseUrl) =>
        string.Equals(repoBaseUrl.Trim(), DefaultRepoBaseUrl, StringComparison.OrdinalIgnoreCase);

    internal static void VerifySha1(string filePath, string? expectedSha1Hex, bool requireChecksum = false)
    {
        if (string.IsNullOrWhiteSpace(expectedSha1Hex))
        {
            if (requireChecksum)
            {
                throw new InvalidDataException(
                    $"missing SHA-1 checksum for '{Path.GetFileName(filePath)}'; refusing unverified download");
            }
            return;
        }
        string expected = expectedSha1Hex.Trim();
        using FileStream fs = File.OpenRead(filePath);
        byte[] hash = SHA1.HashData(fs);
        string actual = Convert.ToHexString(hash).ToLowerInvariant();
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SHA-1 mismatch for '{Path.GetFileName(filePath)}': expected {expected}, got {actual}");
        }
    }

    private static void ExtractZipWithOptionalPrefix(string zipPath, string rootDir, string expectedPrefix)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        string prefixSlash = expectedPrefix + "/";
        bool hasPrefix = archive.Entries.Any(e =>
        {
            string norm = e.FullName.Replace('\\', '/').TrimStart('.');
            if (norm.StartsWith('/'))
                norm = norm.TrimStart('/');
            return norm.StartsWith(prefixSlash, StringComparison.OrdinalIgnoreCase);
        });

        string destRoot = hasPrefix ? rootDir : Path.Combine(rootDir, expectedPrefix);
        Directory.CreateDirectory(destRoot);
        string fullDestRoot = Path.GetFullPath(destRoot);
        string rootWithSep = fullDestRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullDestRoot
            : fullDestRoot + Path.DirectorySeparatorChar;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
                continue;

            string rel = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);

            if (Path.IsPathRooted(rel) || rel.Contains(':'))
                throw new InvalidDataException($"zip entry '{entry.FullName}' has an invalid path");

            string targetPath = Path.GetFullPath(Path.Combine(fullDestRoot, rel));
            bool isRootDir = targetPath.Equals(fullDestRoot, StringComparison.OrdinalIgnoreCase);
            if (!isRootDir && !targetPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"zip entry '{entry.FullName}' escapes target directory '{fullDestRoot}'");

            bool isDirectory = string.IsNullOrEmpty(entry.Name) ||
                               entry.FullName.EndsWith('/') ||
                               entry.FullName.EndsWith('\\');
            if (isDirectory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            if (isRootDir)
                throw new InvalidDataException($"zip entry '{entry.FullName}' points to destination root");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            if (File.Exists(targetPath) && (File.GetAttributes(targetPath) & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(targetPath, FileAttributes.Normal);

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static string FetchString(string url)
    {
        ValidateDownloadUrl(url);
        return Http.GetStringAsync(url).GetAwaiter().GetResult();
    }

    private static void DownloadFile(string url, string destPath, Action<string>? notice)
    {
        ValidateDownloadUrl(url);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destPath))!);
        string tmp = destPath + ".part";
        try
        {
            using (HttpResponseMessage response = Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                response.EnsureSuccessStatusCode();
                long? totalBytes = response.Content.Headers.ContentLength;
                string fileName = Path.GetFileName(new Uri(url).AbsolutePath);
                if (string.IsNullOrEmpty(fileName))
                    fileName = Path.GetFileName(destPath);

                using Stream src = response.Content.ReadAsStream();
                using FileStream dst = File.Create(tmp);
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                long lastReportedBytes = 0;
                Stopwatch sw = Stopwatch.StartNew();

                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    dst.Write(buffer, 0, read);
                    downloaded += read;

                    if (notice is not null &&
                        (sw.ElapsedMilliseconds >= 3000 ||
                         (totalBytes is > 0 && downloaded - lastReportedBytes >= Math.Max(totalBytes.Value / 10, 8L * 1024 * 1024))))
                    {
                        lastReportedBytes = downloaded;
                        sw.Restart();
                        if (totalBytes is > 0)
                        {
                            int pct = (int)Math.Clamp(downloaded * 100 / totalBytes.Value, 0, 100);
                            notice($"{fileName}: {downloaded / (1024.0 * 1024.0):F1} / {totalBytes.Value / (1024.0 * 1024.0):F1} MiB ({pct}%)");
                        }
                        else
                        {
                            notice($"{fileName}: {downloaded / (1024.0 * 1024.0):F1} MiB");
                        }
                    }
                }
            }

            File.Move(tmp, destPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tmp);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    private static HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler
        {
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BeDD/" + BuildInfo.Version);
        return client;
    }
}
