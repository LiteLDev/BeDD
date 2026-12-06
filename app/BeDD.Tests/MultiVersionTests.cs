using System.Text.Json.Nodes;
using BeDD.Cli;
using BeDD.Core;

namespace BeDD.Tests;

public sealed class MultiVersionTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "bedd-mv-test-" + Guid.NewGuid().ToString("N"));

    public MultiVersionTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        if (Directory.Exists(_tmp))
            Directory.Delete(_tmp, true);
    }

    private static LeviLauncherInstance Inst(string name, string game, string? loader, bool def = false) => new()
    {
        Name = name,
        GameVersion = game,
        LoaderVersion = loader,
        IsDefault = def,
        Type = "gdk",
        Channel = "release",
        Path = Path.GetTempPath(),
    };

    [Fact]
    public void BuildInfoNormalizesAndResolvesSupportedVersions()
    {
        Assert.Equal("1.26.60", BuildInfo.FindTarget("1.26.60.05")?.GameVersion);
        Assert.Equal("1.26.40", BuildInfo.FindTarget("26.40")?.GameVersion);
        Assert.Equal("26.40.5", BuildInfo.FindTarget("1.26.40.05")?.LeviLaminaVersion);
        Assert.Equal("1.26.10", BuildInfo.FindTarget("26.10.04")?.GameVersion);
        Assert.Null(BuildInfo.FindTarget("1.21.0.3"));

        Assert.Null(BuildInfo.ResolveTarget(null));
        Assert.Equal("1.26.51", BuildInfo.ResolveTarget("26.51")?.GameVersion);
        Assert.Throws<CliError>(() => BuildInfo.ResolveTarget("1.20.0"));

        Assert.Equal("1.26.32", BuildInfo.GameLine("1.26.32.02"));
        Assert.Equal("1.26.20", BuildInfo.GameLine("26.20"));
    }

    [Fact]
    public void BaseSelectionSupportsMultipleVersionLinesAndFiltering()
    {
        var all = new[]
        {
            Inst("v10", "1.26.10.04", "26.10.14"),
            Inst("v40", "1.26.40.05", "26.40.5", def: true),
            Inst("v60", "1.26.60.05", "26.60.9"),
        };

        // Default usable instance is chosen when no gameVersion filter is given.
        Assert.Equal("v40", BaseSelection.Select(all, null, useEnvironment: false).Name);

        // Without a default, prefer BuildInfo.GameVersion (1.26.60) over older lines.
        var noDefault = new[] { all[0], all[1] with { IsDefault = false }, all[2] };
        Assert.Equal("v60", BaseSelection.Select(noDefault, null, useEnvironment: false).Name);

        // Explicit --mc-version filters strictly to that line.
        Assert.Equal("v10", BaseSelection.Select(all, null, useEnvironment: false, gameVersion: "26.10").Name);
        Assert.Equal("v60", BaseSelection.Select(all, null, useEnvironment: false, gameVersion: "1.26.60").Name);

        // Requesting an absent supported version hints installing that version.
        var err = Assert.Throws<CliError>(() => BaseSelection.Select(all, null, "LL.exe", useEnvironment: false, gameVersion: "1.26.32"));
        Assert.Equal("ERR_NO_BASE", err.Code);
        Assert.Contains("LL.exe install 1.26.32 --loader", err.Hint);

        // Cross-version loader mismatch is rejected; LoaderOlder checks each line's own target.
        Assert.NotNull(BaseSelection.Unusable(Inst("bad", "1.26.40.05", "26.60.9")));
        Assert.Null(BaseSelection.Unusable(Inst("ok40", "1.26.40.05", "26.40.5")));
        Assert.True(BaseSelection.LoaderOlder(Inst("old40", "1.26.40.05", "26.40.1")));
        Assert.False(BaseSelection.LoaderOlder(Inst("cur40", "1.26.40.05", "26.40.5")));
    }

    [Fact]
    public void ModDeployResolvesVersionedBuildsWithoutMixingVersions()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BEDD_MOD_DIR")))
            return;

        string appDir = Path.Combine(_tmp, "app");
        string cwd = Path.Combine(_tmp, "repo", "sub");
        Directory.CreateDirectory(cwd);

        // Unversioned fallback exists only for default (1.26.60).
        string unversioned = Path.Combine(appDir, "mod", "BeDD");
        Directory.CreateDirectory(unversioned);
        File.WriteAllText(Path.Combine(unversioned, "BeDD.dll"), "dll-60-default");
        File.WriteAllText(Path.Combine(unversioned, "manifest.json"), """{"name":"BeDD","version":"0.4.0"}""");

        Assert.Equal(unversioned, ModDeploy.FindSource(null, cwd: cwd, appDir: appDir, gameVersion: "1.26.60.05"));

        // Non-default version must NOT silently fall back to unversioned 1.26.60 mod.
        Assert.Throws<CliError>(() => ModDeploy.FindSource(null, cwd: cwd, appDir: appDir, gameVersion: "1.26.40.05"));

        // Versioned dev checkout build under bin\versions\1.26.40\BeDD is picked.
        string dev40 = Path.Combine(_tmp, "repo", "bin", "versions", "1.26.40", "BeDD");
        Directory.CreateDirectory(dev40);
        File.WriteAllText(Path.Combine(dev40, "BeDD.dll"), "dll-40-dev");
        File.WriteAllText(Path.Combine(dev40, "manifest.json"), """{"name":"BeDD","version":"0.4.0"}""");
        Assert.Equal(dev40, ModDeploy.FindSource(null, cwd: cwd, appDir: appDir, gameVersion: "1.26.40.05"));

        // Versioned release layout under appDir\mod\versions\1.26.40\BeDD takes precedence over dev checkout.
        string rel40 = Path.Combine(appDir, "mod", "versions", "1.26.40", "BeDD");
        Directory.CreateDirectory(rel40);
        File.WriteAllText(Path.Combine(rel40, "BeDD.dll"), "dll-40-rel");
        File.WriteAllText(Path.Combine(rel40, "manifest.json"), """{"name":"BeDD","version":"0.4.0"}""");
        Assert.Equal(rel40, ModDeploy.FindSource(null, cwd: cwd, appDir: appDir, gameVersion: "1.26.40.05"));

        // EnsureCurrent deploys the version-matched DLL based on InstanceInfo.GameVersion.
        string instDir = Path.Combine(_tmp, "inst", "1.26.40.05-1");
        Directory.CreateDirectory(Path.Combine(instDir, "mods"));
        var info = new InstanceInfo
        {
            Name = "1.26.40.05-1",
            Dir = instDir,
            Base = "1.26.40.05",
            BaseDir = instDir,
            Slot = 1,
            GameVersion = "1.26.40.05",
        };
        var res = ModDeploy.EnsureCurrent(info, cwd: cwd, appDir: appDir);
        Assert.Equal("installed", res.Action);
        Assert.Equal("dll-40-rel", File.ReadAllText(Path.Combine(instDir, "mods", "BeDD", "BeDD.dll")));
    }

    [Fact]
    public void ServersFindModSourceResolvesVersionedLayouts()
    {
        string exeDir = Path.Combine(_tmp, "srv-app");
        string repo = Path.Combine(_tmp, "srv-repo");
        string deep = Path.Combine(repo, "nested");
        Directory.CreateDirectory(deep);

        // Unversioned fallback works for default 1.26.60, not for 1.26.40.
        string defRel = Path.Combine(exeDir, "mod", "BeDD-server");
        Directory.CreateDirectory(defRel);
        File.WriteAllText(Path.Combine(defRel, "manifest.json"), """{"name":"BeDD-server"}""");

        Assert.Equal(defRel, Servers.FindModSource(null, null, exeDir, deep, "1.26.60"));
        Assert.Null(Servers.FindModSource(null, null, exeDir, deep, "1.26.40"));

        // Versioned dev and release server modules.
        string dev40 = Path.Combine(repo, "bin", "versions", "1.26.40", "BeDD-server");
        Directory.CreateDirectory(dev40);
        File.WriteAllText(Path.Combine(dev40, "manifest.json"), """{"name":"BeDD-server"}""");
        Assert.Equal(dev40, Servers.FindModSource(null, null, exeDir, deep, "26.40"));

        string rel40 = Path.Combine(exeDir, "mod", "versions", "1.26.40", "BeDD-server");
        Directory.CreateDirectory(rel40);
        File.WriteAllText(Path.Combine(rel40, "manifest.json"), """{"name":"BeDD-server"}""");
        Assert.Equal(rel40, Servers.FindModSource(null, null, exeDir, deep, "1.26.40"));
    }

    [Fact]
    public void VersionCommandListsSupportedVersions()
    {
        using var outW = new StringWriter();
        using var errW = new StringWriter();
        int code = Dispatcher.Run(["version", "--json"], outW, errW);
        Assert.Equal(0, code);
        var doc = JsonNode.Parse(outW.ToString())!.AsObject();
        var supported = doc["supportedVersions"]!.AsArray();
        Assert.Equal(BuildInfo.SupportedTargets.Count, supported.Count);
        Assert.Contains(supported, n => (string?)n?["gameVersion"] == "1.26.10");
        Assert.Contains(supported, n => (string?)n?["gameVersion"] == "1.26.60");
    }

    [Fact]
    public void ModDeployMissingSourceHintUsesShortXmakeMcVersion()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BEDD_MOD_DIR")))
            return;

        string appDir = Path.Combine(_tmp, "empty-app");
        string cwd = Path.Combine(_tmp, "empty-cwd");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(cwd);

        var err40 = Assert.Throws<CliError>(() => ModDeploy.FindSource(null, cwd: cwd, appDir: appDir, gameVersion: "1.26.40.05"));
        Assert.Equal("ERR_MOD_SOURCE", err40.Code);
        Assert.Contains("xmake f -y --mc_version=26.40 && xmake -y", err40.Hint);
        Assert.DoesNotContain("--mc_version=1.26.40", err40.Hint);

        var err60 = Assert.Throws<CliError>(() => ModDeploy.FindSource(null, cwd: cwd, appDir: appDir, gameVersion: "1.26.60.05"));
        Assert.Equal("ERR_MOD_SOURCE", err60.Code);
        Assert.Contains("mod\\BeDD", err60.Message);
        Assert.Contains("bin\\BeDD", err60.Message);
        Assert.Contains("xmake f -y --mc_version=26.60 && xmake -y", err60.Hint);

        // EnsureCurrent preserves the actionable CliError on no-source so launch can fail fast.
        string instDir = Path.Combine(_tmp, "inst-missing", "1.26.40.05-1");
        Directory.CreateDirectory(Path.Combine(instDir, "mods"));
        var info = new InstanceInfo
        {
            Name = "1.26.40.05-1",
            Dir = instDir,
            Base = "1.26.40.05",
            BaseDir = instDir,
            Slot = 1,
            GameVersion = "1.26.40.05",
        };
        var res = ModDeploy.EnsureCurrent(info, cwd: cwd, appDir: appDir);
        Assert.Equal("no-source", res.Action);
        Assert.NotNull(res.Error);
        Assert.Equal("ERR_MOD_SOURCE", res.Error!.Code);
        Assert.Contains("xmake f -y --mc_version=26.40 && xmake -y", res.Error.Hint);
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData("..\\..\\evil")]
    [InlineData("1.26.40/../../x")]
    [InlineData("1.26.abc")]
    [InlineData("1.26")]
    [InlineData("+1.26.99")]
    [InlineData("1.-26.99")]
    [InlineData("1. 26.99")]
    [InlineData("1.26.")]
    public void BuildInfoGameLineRejectsMalformedAndPathTraversalValues(string bad)
    {
        Assert.Null(BuildInfo.GameLine(bad));
    }

    [Fact]
    public void BuildInfoGameLineAcceptsValidUnknownNumericLines()
    {
        Assert.Equal("1.27.0", BuildInfo.GameLine("1.27.0.1"));
        Assert.Equal("1.27.1", BuildInfo.GameLine("27.1"));
    }

    [Fact]
    public void ServerVersionInferencePreventsMixingDefaultServerModule()
    {
        string srvDir = Path.Combine(_tmp, "servers", "s40");
        string exeDir = Path.Combine(_tmp, "srv-infer-app");
        string cwd = Path.Combine(_tmp, "srv-infer-cwd");
        Directory.CreateDirectory(cwd);

        // Only default 1.26.60 BeDD-server is staged.
        string defRel = Path.Combine(exeDir, "mod", "BeDD-server");
        Directory.CreateDirectory(defRel);
        File.WriteAllText(Path.Combine(defRel, "manifest.json"), """{"name":"BeDD-server"}""");

        // 1. Fresh server with --ll-version 26.40.5 infers 1.26.40 and never picks 1.26.60 BeDD-server.
        var fromLl = Servers.ResolveInitTarget(srvDir, mcVersion: null, llVersion: "26.40.5");
        Assert.Equal("1.26.40", fromLl.GameVersion);
        Assert.Null(Servers.FindModSource(null, null, exeDir, cwd, fromLl.GameVersion));

        // 2. Already-installed server with mods\LeviLamina\manifest.json (26.40.5) infers 1.26.40 on re-init.
        string llDir = Path.Combine(srvDir, "mods", "LeviLamina");
        Directory.CreateDirectory(llDir);
        File.WriteAllText(Path.Combine(llDir, "manifest.json"), """{"name":"LeviLamina","version":"26.40.5"}""");

        var fromInstalled = Servers.ResolveInitTarget(srvDir, mcVersion: null, llVersion: null);
        Assert.Equal("1.26.40", fromInstalled.GameVersion);
        Assert.Null(Servers.FindModSource(null, null, exeDir, cwd, fromInstalled.GameVersion));

        // Once the 1.26.40 server module exists, it is selected for the inferred 1.26.40 server.
        string rel40 = Path.Combine(exeDir, "mod", "versions", "1.26.40", "BeDD-server");
        Directory.CreateDirectory(rel40);
        File.WriteAllText(Path.Combine(rel40, "manifest.json"), """{"name":"BeDD-server"}""");
        Assert.Equal(rel40, Servers.FindModSource(null, null, exeDir, cwd, fromInstalled.GameVersion));

        // Explicit --mc-version takes priority over --ll-version and installed manifest.
        Assert.Equal("1.26.51", Servers.ResolveInitTarget(srvDir, mcVersion: "26.51", llVersion: "26.40.5").GameVersion);

        // Fresh server without manifest or flags falls back to DefaultTarget (1.26.60).
        Assert.Equal(BuildInfo.DefaultTarget.GameVersion, Servers.ResolveInitTarget(Path.Combine(_tmp, "servers", "fresh"), null, null).GameVersion);
    }

    [Fact]
    public void InstancesResolveValidatesGameVersionAlongsideExplicitName()
    {
        string root = Path.Combine(_tmp, "instances");
        string instDir = Path.Combine(root, "1.26.60.05-1");
        Directory.CreateDirectory(Path.Combine(instDir, ".bedd"));
        File.WriteAllText(Path.Combine(instDir, ".bedd", "clone.json"), """
            {
              "base": "1.26.60.05",
              "baseDir": "C:\\fake\\base",
              "baseGameVersion": "1.26.60.05",
              "slot": 1,
              "createdAt": "2026-01-01T00:00:00Z"
            }
            """);

        // Bogus --mc-version is rejected even when an explicit instance name is given.
        var badVer = Assert.Throws<CliError>(() => InstanceStore.Resolve(root, "1.26.60.05-1", 1, gameVersion: "1.20.0"));
        Assert.Equal("ERR_USAGE", badVer.Code);
        Assert.Throws<CliError>(() => InstanceStore.Resolve(root, "nonexistent-1", 1, gameVersion: "1.20.0"));

        // Mismatched --mc-version alongside an existing explicit instance throws ERR_VERSION_MISMATCH.
        var mismatch = Assert.Throws<CliError>(() => InstanceStore.Resolve(root, "1.26.60.05-1", 1, gameVersion: "1.26.40"));
        Assert.Equal("ERR_VERSION_MISMATCH", mismatch.Code);
        Assert.Contains("1.26.60.05", mismatch.Message);
        Assert.Contains("1.26.40", mismatch.Message);

        // Matching --mc-version resolves cleanly.
        var matched = InstanceStore.Resolve(root, "1.26.60.05-1", 1, gameVersion: "26.60");
        Assert.NotNull(matched);
        Assert.Equal("1.26.60.05-1", matched!.Name);
    }
}
