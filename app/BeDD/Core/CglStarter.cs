using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace BeDD.Core;

// BeDD owns the child and the per-PID BMCBL pipe. CGL only resolves the
// account and prepares an opaque game session. Never put it in JSON or argv.
internal sealed partial class CglStarter(ICglClient client, CloneRecord record, string? selection)
{
    public JsonObject? Result { get; private set; }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    internal static byte[] Header(int pid, byte[] frame)
    {
        if (pid <= 0 || frame.Length is < 1 or > 262144) throw CglClient.Error("invalid_session");
        var header = new byte[80];
        "BMCBLXU1"u8.CopyTo(header);
        BitConverter.TryWriteBytes(header.AsSpan(8), 1);
        BitConverter.TryWriteBytes(header.AsSpan(12), pid);
        BitConverter.TryWriteBytes(header.AsSpan(16), Environment.ProcessId);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        BitConverter.TryWriteBytes(header.AsSpan(24), now);
        BitConverter.TryWriteBytes(header.AsSpan(32), now + 60);
        BitConverter.TryWriteBytes(header.AsSpan(40), frame.Length);
        SHA256.HashData(frame, header.AsSpan(48));
        return header;
    }

    private static async Task Deliver(NamedPipeServerStream pipe, int pid, byte[] frame)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await pipe.WaitForConnectionAsync(token);
        if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int peer) == 0 || peer != pid)
            throw CglClient.Error("child_mismatch");
        await pipe.WriteAsync(Header(pid, frame), token);
        await pipe.WriteAsync(frame, token);
    }

    public (int, SafeProcessHandle) Start(LaunchOptions o, SafeFileHandle signaling, string focus)
    {
        var dir = Path.GetFullPath(o.Dir);
        if (!Launcher.SamePath(dir, Path.Combine(Paths.Instances, CglClones.Name(record))) ||
            o.Instance != CglClones.Name(record)) throw CglClient.Error("clone_mismatch");

        BLoaderLayout.Prepare(dir, record);
        var request = new JsonObject
        {
            ["action"] = "account.prepare",
            ["cloneName"] = o.Instance,
            ["home"] = Paths.Root,
            ["instances"] = Paths.Instances,
            ["sourceId"] = record.SourceId,
            ["revision"] = record.SourceRevision,
            ["profileKey"] = record.ProfileKey,
            ["account"] = selection ?? record.IdentityKey,
            ["identityKey"] = record.IdentityKey
        };
        (int, SafeProcessHandle)? child = null;
        client.Request(request, (reply, frame) =>
        {
            if ((string?)reply["profileKey"] != record.ProfileKey || (string?)reply["identityKey"] != record.IdentityKey
                || (frame == null) != (record.IdentityKey == "system")) throw CglClient.Error("selection_changed");
            child = StartLocal(o, dir, signaling, focus, frame);
        });
        return child ?? throw CglClient.Error("invalid_receipt");
    }

    private (int, SafeProcessHandle) StartLocal(LaunchOptions o, string dir, SafeFileHandle signaling, string focus, byte[]? frame)
    {
        string nonce = Guid.NewGuid().ToString("N");
        string login = frame == null ? "system" : "managed";
        string ready = Path.Combine(dir, ".bedd", nonce + ".ready");
        var tmp = Directory.CreateDirectory(Path.Combine(dir, ".bedd", "temp")).FullName;
        CglClones.Plain(tmp);
        var env = new Dictionary<string, string>
        {
            ["BEDD_HOME"] = Paths.Root,
            ["BEDD_LABEL"] = o.Label,
            ["BEDD_RETURN_FOCUS"] = focus,
            ["BEDD_BOOT_ID"] = nonce,
            ["BEDD_LOGIN"] = login,
            ["TMP"] = tmp,
            ["TEMP"] = tmp
        };
        NamedPipeServerStream? pipe = null;
        try
        {
            var (pid, handle) = Launcher.Start(Path.Combine(dir, Launcher.GameExe), null, dir, env, [signaling], false,
                id =>
                {
                    if (frame != null)
                        pipe = new NamedPipeServerStream("BMCBL.XUser." + id, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 0, 262224);
                });
            try
            {
                using var game = Process.GetProcessById(pid);
                if (frame != null)
                {
                    try { Deliver(pipe!, pid, frame).GetAwaiter().GetResult(); }
                    finally { CryptographicOperations.ZeroMemory(frame); }
                }
                var timer = Stopwatch.StartNew();
                while (!File.Exists(ready))
                {
                    if (game.WaitForExit(50)) throw CglClient.Error("bloader_failed");
                    if (timer.Elapsed > TimeSpan.FromSeconds(100)) throw CglClient.Error("bloader_timeout");
                }
                if (File.ReadAllText(ready) != pid.ToString() || game.HasExited) throw CglClient.Error("invalid_receipt");
                Result = new JsonObject
                {
                    ["sourceId"] = record.SourceId,
                    ["sessionId"] = nonce,
                    ["loginMode"] = login,
                    ["accountState"] = frame == null ? "unknown" : "bridge_ready",
                    ["launcher"] = "BeDD",
                    ["loader"] = "BLoader"
                };
                return (pid, handle);
            }
            catch
            {
                // Only the exact process returned by our own CreateProcess may be stopped.
                TerminateProcess(handle, 1);
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            pipe?.Dispose();
            try { File.Delete(ready); } catch (IOException) { }
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial int TerminateProcess(SafeProcessHandle process, uint code);
}
