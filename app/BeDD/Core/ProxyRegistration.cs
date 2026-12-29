using System.Security.Cryptography;
using System.Text;

namespace BeDD.Core;

internal static class ProxyRegistration
{
    // Serialize snapshot + atomic rename only. Labels may change between launches on one serial.
    internal static List<GameEndpoint> Publish(string runDir, string serial, Action publish)
    {
        string key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDir)) + "\n" + serial;
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Local\BeDD.v2.Proxy." + id);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new IOException("Android proxy registration is busy");
        }
        catch (AbandonedMutexException) { /* We now own it. */ }
        try
        {
            var previous = Discovery.List(prune: true, runDir: runDir)
                .Where(ep => ep.Pid != Environment.ProcessId && ep.InstanceDir.Length == 0 &&
                    ep.ModVersion?.StartsWith("android-bridge-", StringComparison.Ordinal) == true &&
                    Cli.AndroidCommands.IsAndroidProxyForSerial(ep.Instance, serial) && Launcher.IsBeDDProcess(ep))
                .ToList();
            publish();
            return previous;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}
