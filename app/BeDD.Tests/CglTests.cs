using System.Diagnostics;
using System.Text.Json.Nodes;
using BeDD.Cli;
using BeDD.Core;

namespace BeDD.Tests;

public sealed class CglTests : IDisposable, ICglClient
{
    private readonly string _root = Directory.CreateTempSubdirectory("bedd-cgl-").FullName;
    private string Source => Path.Combine(_root, "基座");
    private string Clones => Path.Combine(_root, "instances");
    private readonly JsonObject _row;
    private CloneOptions Options => new() { Slot = 2, Root = Clones, Base = "id" };
    private CglClones Store => new(this);

    public CglTests()
    {
        _row = new JsonObject
        {
            ["id"] = "id",
            ["name"] = "test",
            ["path"] = Source,
            ["type"] = "gdk",
            ["gameVersion"] = "1.26.60.05",
            ["mode"] = "levi",
            ["channel"] = "release",
            ["revision"] = "r1"
        };
        Directory.CreateDirectory(Path.Combine(Source, "mods", "LeviLamina"));
        Directory.CreateDirectory(Path.Combine(Source, "data"));
        File.WriteAllText(Path.Combine(Source, "data", "asset"), "original");
        File.WriteAllText(Path.Combine(Source, "mods", "LeviLamina", "manifest.json"), """{"version":"26.60.14"}""");
        foreach (string rel in new[]{Launcher.GameExe,"bedrock_runtime_data","PreLoader.dll","mods/LeviLamina/LeviLamina.dll","CopperCoreHook.dll","BLoader.dll",
            ".copper-instance-source-id","copper-preload.json","secret.txt"}) File.WriteAllText(Path.Combine(Source, rel), "original");
        Directory.CreateDirectory(Path.Combine(Source, "Minecraft Bedrock", "Users", "A"));
        File.WriteAllText(Path.Combine(Source, "Minecraft Bedrock", "Users", "A", "login"), "private");
    }

    public void Dispose() => FileLinks.DeleteTree(_root);

    public JsonObject Request(JsonObject request, Action<JsonObject, byte[]?>? receive = null) => (string?)request["action"] switch
    {
        "bases.list" => new() { ["profileKey"] = "isolated", ["bases"] = new JsonArray(_row.DeepClone()) },
        "launch.plan" when (string?)request["account"] == "deleted" => throw CglClient.Error("account_missing"),
        "launch.plan" => new() { ["identityKey"] = (string?)request["account"] },
        _ => throw new InvalidOperationException()
    };

    [Fact]
    public void DistinctUsersSameSlotAndNoLegacySelection()
    {
        var (a, _) = Store.Ensure(Options, "A");
        var (b, _) = Store.Ensure(Options, "B");
        Assert.NotEqual(a.Name, b.Name);
        Assert.Null(InstanceStore.Resolve(Clones, null, 2));
        Assert.Equal(2, InstanceStore.List(Clones).Count);
        Assert.Equal(a.Name, Store.Ensure(Options, null, a).Item1.Name);
        Assert.Throws<CliError>(() => Store.Ensure(Options, "B", a));
        Assert.Throws<CliError>(() => Store.Ensure(Options, "deleted"));
        Assert.False(a.ToJson().ContainsKey("identityKey"));
    }

    [Fact]
    public void IncompleteRuntimeFailsBeforeCopying()
    {
        File.Delete(Path.Combine(Source, "bedrock_runtime_data"));
        Assert.Equal("runtime_required", (string?)Store.Bases(null, true)[0]!["reason"]);
        Assert.Throws<CliError>(() => Store.Ensure(Options, "system"));
        Assert.False(Directory.Exists(Clones));
    }

    [Fact]
    public void SameVersionRuntimeChangesAreRefreshed()
    {
        var (clone, _) = Store.Ensure(Options, "system");
        var file = Path.Combine(clone.Dir, CglClones.Preloader);
        File.WriteAllText(file, "broken");
        Store.Ensure(Options, null, clone);
        Assert.Equal("original", File.ReadAllText(file));
        File.WriteAllText(Path.Combine(Source, "PreLoader.dll"), "updated");
        Store.Ensure(Options, null, clone);
        Assert.Equal("updated", File.ReadAllText(file));
    }

    [Fact]
    public void NoSourceModificationsOrLoginInheritance()
    {
        var (i, _) = Store.Ensure(Options, "A");
        foreach (string path in new[]{"Minecraft Bedrock/Users/A/login","CopperCoreHook.dll","BLoader.dll",
            ".copper-instance-source-id","copper-preload.json","secret.txt"})
            Assert.False(File.Exists(Path.Combine(i.Dir, path)));
        File.WriteAllText(Path.Combine(i.Dir, "data/asset"), "modified");
        Assert.Equal("original", File.ReadAllText(Path.Combine(Source, "data/asset")));
        InstanceStore.Remove(i);
        Assert.True(File.Exists(Path.Combine(Source, Launcher.GameExe)));
    }

    [Fact]
    public void RefreshPreservesWorldAndModAndRejectsVersionChange()
    {
        var (i, _) = Store.Ensure(Options, "A");
        File.WriteAllText(Path.Combine(i.DataDir, "world"), "kept");
        File.WriteAllText(Path.Combine(i.ModsDir, "mine.dll"), "kept");
        _row["revision"] = "r2";
        File.WriteAllText(Path.Combine(Source, Launcher.GameExe), "updated");
        Assert.False(Store.Ensure(Options, null, i).Item2.Empty);
        Assert.Equal("updated", File.ReadAllText(Path.Combine(i.Dir, Launcher.GameExe)));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(i.DataDir, "world")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(i.ModsDir, "mine.dll")));
        _row["gameVersion"] = "1.26.60.06";
        Assert.Throws<CliError>(() => Store.Ensure(Options, null, i));
    }

    [Theory]
    [InlineData("type", "uwp")]
    [InlineData("channel", "preview")]
    [InlineData("mode", "client")]
    [InlineData("gameVersion", "1.26.70")]
    [InlineData("gameVersion", "1.26.60.05/../bad")]
    [InlineData("reason", "duplicate_id")]
    public void UnsupportedRowsAreDiagnosticOnly(string key, string value)
    {
        _row[key] = value;
        Assert.Empty(Store.Bases(null, false));
        Assert.Single(Store.Bases(null, true));
        Assert.Throws<CliError>(() => Store.Ensure(Options, "system"));
    }

    [Fact]
    public void LayoutUsesOnlyBLoaderAndPreservesPersonalDataOnMigration()
    {
        var (instance, _) = Store.Ensure(Options, "system");
        string dir = instance.Dir;
        Assert.False(File.Exists(Path.Combine(dir, "PreLoader.dll")));
        Assert.True(File.Exists(Path.Combine(dir, CglClones.Preloader)));
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "config.json")))!;
        Assert.True((bool)config["enable_redirection"]!);
        Assert.Equal("Minecraft Bedrock", (string?)config["redirection_root"]);
        var pre = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "PreLoaderConfig.json")))!;
        Assert.Equal("./mods/", (string?)pre["modsPath"]);
        Assert.Equal("./logs/", (string?)pre["logPath"]);
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "mods/PreLoader/bloader.json")))!;
        Assert.Equal("preloader-bootstrap", (string?)manifest["type"]);
        File.Move(Path.Combine(dir, CglClones.Preloader), Path.Combine(dir, "PreLoader.dll"));
        File.WriteAllText(Path.Combine(instance.DataDir, "sentinel"), "kept");
        Store.Ensure(Options, null, instance);
        Assert.Equal("kept", File.ReadAllText(Path.Combine(instance.DataDir, "sentinel")));
        Assert.False(File.Exists(Path.Combine(dir, "PreLoader.dll")));
    }
    [Fact]
    public void BridgeEnvelopeBindsOnlyThisChildAndLimitsSize()
    {
        byte[] frame = "test-data"u8.ToArray();
        var header = CglStarter.Header(1234, frame);
        Assert.Equal(80, header.Length);
        Assert.Equal("BMCBLXU1", System.Text.Encoding.ASCII.GetString(header, 0, 8));
        Assert.Equal(1, BitConverter.ToInt32(header, 8));
        Assert.Equal(1234, BitConverter.ToInt32(header, 12));
        Assert.Equal(Environment.ProcessId, BitConverter.ToInt32(header, 16));
        Assert.Equal(60, BitConverter.ToInt64(header, 32) - BitConverter.ToInt64(header, 24));
        Assert.Equal(frame.Length, BitConverter.ToInt32(header, 40));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(frame), header[48..]);
        Assert.Throws<CliError>(() => CglStarter.Header(0, frame));
        Assert.Throws<CliError>(() => CglStarter.Header(1, []));
        Assert.Throws<CliError>(() => CglStarter.Header(1, new byte[262145]));
    }

    [Fact]
    public void SupportsNativePreloaderDirectory()
    {
        var preloader = Path.Combine(Source, CglClones.Preloader);
        Directory.CreateDirectory(Path.GetDirectoryName(preloader)!);
        File.Move(Path.Combine(Source, "PreLoader.dll"), preloader);
        var (instance, _) = Store.Ensure(Options, "system");
        Assert.Equal("original", File.ReadAllText(Path.Combine(instance.Dir, CglClones.Preloader)));
        Assert.False(File.Exists(Path.Combine(Source, "mods/PreLoader/bloader.json")));
    }
}
