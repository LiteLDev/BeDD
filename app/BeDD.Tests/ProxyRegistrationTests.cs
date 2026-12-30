using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Tests;

internal static class ProxyRegistrationTestSetup
{
    // AndroidTests starts an in-process proxy with ReplaceExisting and a common emulator serial.
    // Give those calls their own registry too, so they cannot send close to a real user's proxy.
    [ModuleInitializer]
    internal static void Init()
    {
        string root = Path.Combine(Path.GetTempPath(), "bedd-proxy-tests-" + Guid.NewGuid().ToString("N"));
        ProxyRegistration.RegistryRoot = root;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        };
    }
}

public sealed class ProxyRegistrationTests : IDisposable
{
    private const string Serial = "Test-Serial";
    private const int First = 0x7FFFFF00, Second = First + 4, Third = Second + 4;
    private readonly string _root = Directory.CreateTempSubdirectory("bedd-proxy-").FullName;
    private string Registry => Path.Combine(_root, "registry");
    private string Index => Assert.Single(Directory.GetFiles(Registry, "*.json"));
    private string Run(int home) => Path.Combine(_root, $"home-{home}", "run");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static GameEndpoint Endpoint(int pid, string serial = Serial) => new()
    {
        Pid = pid, ProcessStartUtcTicks = pid, Protocol = 2, Instance = "android-device:phone@" + serial,
        ModVersion = AndroidProxyServer.BridgeVersion, Url = "ws://127.0.0.1:5050/v1", Token = $"private-{pid}",
    };

    private static GameEndpoint RealEndpoint()
    {
        using var process = Process.GetCurrentProcess();
        return Endpoint(process.Id) with { ProcessStartUtcTicks = process.StartTime.ToUniversalTime().Ticks };
    }

    private static string Write(string runDir, GameEndpoint ep)
    {
        Directory.CreateDirectory(runDir);
        string path = Path.Combine(runDir, $"{ep.Pid}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(ep, DiscoveryJson.Default.GameEndpoint));
        return path;
    }

    // The simulated processes have a distinct, deterministic start time for each PID.
    private List<GameEndpoint> Publish(int home, int pid, string serial = Serial, Action? beforeWrite = null,
        Func<int, long, bool?>? live = null, Func<GameEndpoint, bool>? image = null) =>
        ProxyRegistration.Publish(Run(home), serial, () =>
        {
            beforeWrite?.Invoke();
            Write(Run(home), Endpoint(pid, serial));
        }, Registry, pid, live ?? ((id, ticks) => ticks == id), image ?? (_ => true));

    private JsonArray Records() => JsonNode.Parse(File.ReadAllText(Index))!.AsArray();
    private int[] Pids() => Records().Select(r => (int)r!["pid"]!).Order().ToArray();

    [Fact]
    public void MixedCaseAcrossHomesReturnsOriginalEndpointAndKeepsPrivateDataInItsHome()
    {
        var first = RealEndpoint() with { Instance = "ANDROID-VM:old-label@TEST-SERIAL" };
        Assert.Empty(ProxyRegistration.Publish(Run(1), Serial, () => Write(Run(1), first), Registry));
        var old = Assert.Single(Publish(2, Second, "test-serial", live: (id, ticks) =>
            id == Second ? ticks == Second : Discovery.MatchProcessIdentity(id, ticks, Paths.SessionId),
            image: ep => ep.Pid == Second || Launcher.IsBeDDProcess(ep)));
        Assert.Equal(Assert.Single(Discovery.List(runDir: Run(1))), old);
        Assert.Equal(first.Token, old.Token);
        Assert.Equal(Second, Discovery.Read(Path.Combine(Run(2), $"{Second}.json"))!.Pid);
        Assert.Equal(new[] { first.Pid, Second }, Pids());
        Assert.DoesNotContain("private-", File.ReadAllText(Index));
        Assert.All(Records(), record => Assert.Equal(new[] { "endpointFile", "pid", "runDir", "startTicks" },
            record!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal)));
        Assert.Single(Directory.GetFiles(Registry));
    }

    [Fact]
    public void DifferentSerialsHaveIndependentRegistrations()
    {
        Assert.Empty(Publish(1, First));
        Assert.Empty(Publish(2, Second, "Other-Serial"));
        Assert.Equal(First, Assert.Single(Publish(3, Third)).Pid);
        Assert.Equal(Second, Assert.Single(Publish(4, Third + 4, "OTHER-SERIAL")).Pid);
        Assert.Equal(2, Directory.GetFiles(Registry, "*.json").Length);
    }

    [Fact]
    public async Task SimultaneousPublishersSerializeAcrossHomesAndRetainEveryLivePredecessor()
    {
        int active = 0;
        var writers = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            Publish(i, First + 4 * i, i % 2 == 0 ? Serial : "TEST-SERIAL", beforeWrite: () =>
            {
                Assert.Equal(1, Interlocked.Increment(ref active));
                Thread.Sleep(5);
                Interlocked.Decrement(ref active);
            }), TestContext.Current.CancellationToken));
        var snapshots = await Task.WhenAll(writers);
        Assert.Equal(Enumerable.Range(0, 8), snapshots.Select(list => list.Count).Order());
        Assert.Equal(Enumerable.Range(0, 8).Select(i => First + 4 * i), Pids());
    }

    [Fact]
    public void FailedOrMissingPublicationLeavesPriorIndexIntact()
    {
        Publish(1, First);
        string original = File.ReadAllText(Index);
        Assert.Throws<IOException>(() => Publish(2, Second, beforeWrite: () => throw new IOException()));
        Assert.Empty(ProxyRegistration.Publish(Run(2), Serial, () => { }, Registry, Second));
        Assert.Equal(original, File.ReadAllText(Index));
        Assert.Equal(First, Assert.Single(Publish(2, Second)).Pid);
    }

    [Fact]
    public void ExpiredPidIsPrunedWithoutRemovingReplacementOrDeletingDiscoveryFiles()
    {
        Publish(1, First);
        Assert.Equal(First, Assert.Single(Publish(2, Second)).Pid);
        var previous = Publish(3, Third, live: (pid, ticks) => pid != First && pid == ticks);
        Assert.Equal(Second, Assert.Single(previous).Pid);
        Assert.Equal(new[] { Second, Third }, Pids());
        Assert.True(File.Exists(Path.Combine(Run(1), $"{First}.json")));
    }

    [Fact]
    public void PidReuseCannotAuthorizeRetiringNewOwnerOrPruneItsNewRecord()
    {
        Publish(1, First);
        var reused = Endpoint(First) with { ProcessStartUtcTicks = 123 };
        Write(Run(1), reused);
        bool? Live(int pid, long ticks) => pid == First ? ticks == 123 : ticks == pid;
        Assert.Empty(Publish(2, Second, live: Live));
        Assert.Equal(new[] { Second }, Pids());
        ProxyRegistration.Publish(Run(1), Serial, () => Write(Run(1), reused), Registry, First, Live, _ => true);
        var records = Records();
        var stale = records.Single(r => (int)r!["pid"]! == First)!.DeepClone();
        stale["startTicks"] = First;
        records.Add(stale);
        File.WriteAllText(Index, records.ToJsonString());
        Assert.Equal(new long?[] { 123, Second }, Publish(3, Third, live: Live).Select(ep => ep.ProcessStartUtcTicks).Order());
        Assert.Equal(new[] { First, Second, Third }, Pids());
    }

    [Fact]
    public void MalformedIndexRecoversAndBadRecordsDoNotHideValidSiblings()
    {
        Publish(1, First);
        var records = Records();
        records.Insert(0, JsonNode.Parse("""{"pid":"oops"}"""));
        records.Add(null);
        records.Add(new JsonObject { ["pid"] = Third, ["startTicks"] = Third });
        File.WriteAllText(Index, records.ToJsonString());
        Assert.Equal(First, Assert.Single(Publish(2, Second)).Pid);
        Assert.Equal(new[] { First, Second }, Pids());
        File.WriteAllText(Index, "{invalid-json");
        Assert.Empty(Publish(3, Third));
        Assert.Equal(new[] { Third }, Pids());
    }

    [Fact]
    public void LegacySameHomeEndpointIsMergedOnceAndUnrelatedFilesRemainUntouched()
    {
        var legacy = RealEndpoint();
        Write(Run(1), legacy);
        string unrelated = Write(Run(1), Endpoint(Third, "unrelated") with { InstanceDir = "game" });
        string original = File.ReadAllText(unrelated);
        bool? Live(int pid, long ticks) => pid == legacy.Pid ? ticks == legacy.ProcessStartUtcTicks : ticks == pid;
        Assert.Equal(legacy.Pid, Assert.Single(Publish(1, First, live: Live)).Pid);
        Assert.Equal(new[] { legacy.Pid, First }, Publish(1, Second, live: Live).Select(ep => ep.Pid).Order());
        Assert.Equal(original, File.ReadAllText(unrelated));
    }

    [Fact]
    public void InvalidOrUnrelatedEndpointsAreNeverReturnedAndLiveRecordsCanBeRetried()
    {
        Publish(1, First);
        var ep = Endpoint(First);
        GameEndpoint[] invalid =
        [
            ep with { Instance = "android-device:unrelated" }, ep with { Instance = "pc:" + Serial },
            ep with { InstanceDir = "game" }, ep with { Kind = "server" }, ep with { ModVersion = "other" },
            ep with { ProcessStartUtcTicks = null }, ep with { ProcessStartUtcTicks = First + 1 },
            ep with { Url = "ws://192.0.2.1:5000/v1" }, ep with { Url = "http://127.0.0.1:5000/v1" },
            ep with { Url = "ws://127.0.0.1@other.invalid:5000/v1" }, ep with { Token = "" },
        ];
        foreach (var candidate in invalid)
        {
            string file = Write(Run(1), candidate);
            string original = File.ReadAllText(file);
            Assert.Empty(Publish(2, Second));
            Assert.Equal(original, File.ReadAllText(file));
        }
        string path = Write(Run(1), ep);
        File.WriteAllText(path, "{invalid");
        Assert.Empty(Publish(2, Second));
        Write(Run(1), ep);
        Assert.Empty(Publish(2, Second, image: candidate => candidate.Pid != First));
        Assert.Empty(Publish(2, Second, live: (pid, ticks) => pid == First ? null : ticks == pid));
        Assert.Equal(First, Assert.Single(Publish(2, Second)).Pid);
    }
}
