using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeDD.Core;

// This is a pointer to a private discovery file. Never serialize a GameEndpoint into the shared index.
internal sealed record ProxyRecord(int Pid, long StartTicks, string RunDir, string EndpointFile);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProxyRecord))]
[JsonSerializable(typeof(List<ProxyRecord>))]
internal sealed partial class ProxyRegistrationJson : JsonSerializerContext;

internal static class ProxyRegistration
{
    // The test host also runs AndroidProxyServer in-process and must never retire a user's proxy.
    internal static string RegistryRoot { get; set; } = Paths.ProxyRegistrations;

    internal static List<GameEndpoint> Publish(string runDir, string serial, Action publish) =>
        Publish(runDir, serial, publish, RegistryRoot);

    // Tests can model multiple publishers and process lifetimes without starting any proxies.
    internal static List<GameEndpoint> Publish(string runDir, string serial, Action publish, string registryRoot,
        int? publisherPid = null, Func<int, long, bool?>? matchesProcess = null,
        Func<GameEndpoint, bool>? isBeDDProcess = null)
    {
        int self = publisherPid ?? Environment.ProcessId;
        matchesProcess ??= (pid, ticks) => Discovery.MatchProcessIdentity(pid, ticks, Paths.SessionId);
        isBeDDProcess ??= Launcher.IsBeDDProcess;
        runDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDir));
        serial = serial.Trim();
        string key = Paths.SessionId.ToString(CultureInfo.InvariantCulture) + "\n" + serial.ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        string index = Path.Combine(registryRoot, id + ".json");
        using var mutex = new Mutex(false, "BeDD.v2.Proxy." + id,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true });
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new IOException("Android proxy registration is busy");
        }
        catch (AbandonedMutexException) { /* We now own it. */ }
        try
        {
            var records = new Dictionary<(int Pid, long StartTicks), ProxyRecord>();
            var previous = new Dictionary<(int Pid, long StartTicks), GameEndpoint>();
            // Retirement happens asynchronously outside this mutex and may fail. Keep every live
            // identity for retry, even during a transient discovery read failure. Prune lazily on
            // the next publish: an exiting owner never edits a newer owner's registration.
            foreach (var record in ReadIndex(index))
            {
                bool? live = matchesProcess(record.Pid, record.StartTicks);
                if (live == false)
                    continue;
                var identity = (record.Pid, record.StartTicks);
                records[identity] = record;
                if (live == true && record.Pid != self && Discovery.Read(record.EndpointFile) is { } ep &&
                    ep.Pid == record.Pid && ep.ProcessStartUtcTicks == record.StartTicks && IsProxy(ep))
                    previous[identity] = ep;
            }

            // Older builds only published in their home. Do not prune unrelated discovery files.
            foreach (var ep in Discovery.List(runDir: runDir))
            {
                if (ep.Pid == self || ep.ProcessStartUtcTicks is not long ticks ||
                    !IsEndpointFile(runDir, ep.Pid, ep.File) || matchesProcess(ep.Pid, ticks) != true || !IsProxy(ep))
                    continue;
                records[(ep.Pid, ticks)] = new ProxyRecord(ep.Pid, ticks, runDir, ep.File);
                previous[(ep.Pid, ticks)] = ep;
            }

            publish();
            // A callback that did not announce a valid replacement cannot authorize retirement.
            var current = Discovery.Read(EndpointFile(runDir, self));
            if (current is null || current.Pid != self || current.ProcessStartUtcTicks is not long start ||
                matchesProcess(self, start) != true || !IsProxy(current))
                return [];
            records[(self, start)] = new ProxyRecord(self, start, runDir, current.File);
            WriteIndex(index, [.. records.Values]);
            return [.. previous.Values];
        }
        finally
        {
            mutex.ReleaseMutex();
        }

        bool IsProxy(GameEndpoint ep) => ep.Kind == "client" && ep.InstanceDir.Length == 0 &&
            ep.ModVersion?.StartsWith("android-bridge-", StringComparison.Ordinal) == true &&
            Cli.AndroidCommands.IsAndroidProxyForSerial(ep.Instance, serial) && !string.IsNullOrWhiteSpace(ep.Token) &&
            Uri.TryCreate(ep.Url, UriKind.Absolute, out var uri) && uri.Scheme == "ws" && uri.Port > 0 &&
            uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
            IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip) &&
            isBeDDProcess(ep);
    }

    private static string EndpointFile(string runDir, int pid) =>
        Path.Combine(runDir, pid.ToString(CultureInfo.InvariantCulture) + ".json");

    private static bool IsEndpointFile(string dir, int pid, string file) =>
        !string.IsNullOrEmpty(dir) && !dir.Contains('\0') && Path.IsPathFullyQualified(dir) &&
        string.Equals(EndpointFile(dir, pid), file, StringComparison.OrdinalIgnoreCase);

    private static List<ProxyRecord> ReadIndex(string index)
    {
        var records = new List<ProxyRecord>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(index));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return records;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                try
                {
                    var record = item.Deserialize(ProxyRegistrationJson.Default.ProxyRecord);
                    if (record is { Pid: > 0, StartTicks: > 0 } &&
                        IsEndpointFile(record.RunDir, record.Pid, record.EndpointFile))
                        records.Add(record);
                }
                catch (JsonException) { /* A malformed entry does not invalidate its siblings. */ }
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            // First publication or corrupt index. Other I/O failures must not overwrite live records.
        }
        return records;
    }

    private static void WriteIndex(string index, List<ProxyRecord> records)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(index)!);
        string tmp = index + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(records, ProxyRegistrationJson.Default.ListProxyRecord));
            File.Move(tmp, index, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }
}
