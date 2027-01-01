using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using BeDD.Cli;
using Registry = Microsoft.Win32.Registry;
using Microsoft.Win32.SafeHandles;

namespace BeDD.Core;

internal interface ICglClient
{
    JsonObject Request(JsonObject request, Action<JsonObject, byte[]?>? receive = null);
}

// Only the UUID goes through cglctl's on-disk queue. The authenticated pipe
// carries metadata and, only for account.prepare, a short-lived BLoader frame.
internal sealed partial class CglClient : ICglClient
{
    private readonly string _exe;
    private readonly List<string> _args = ["--json"];
    private readonly string _launcher;
    private int _host;

    internal CglClient(string? command = null, string? profile = null)
    {
        _exe = Find(command ?? Environment.GetEnvironmentVariable("BEDD_CGLCTL"));
        profile ??= Environment.GetEnvironmentVariable("BEDD_CGL_PROFILE");
        if (!string.IsNullOrWhiteSpace(profile)) _args.AddRange(["--profile", Path.GetFullPath(profile)]);
        var folder = Path.GetDirectoryName(_exe)!;
        _launcher = Path.GetFullPath(Environment.GetEnvironmentVariable("COPPER_LAUNCHER") ??
            new[] { "CopperGolem.exe", "copper-core.exe" }.Select(n => Path.Combine(folder, n)).FirstOrDefault(File.Exists)
            ?? throw Error("launcher_not_found"));
        _args.AddRange(["--launcher", _launcher]);
    }

    private static string Find(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : throw Error("not_found");
        const string subkey = @"\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\cglctl.exe";
        foreach (var root in new[] { "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" })
            if (Registry.GetValue(root + subkey, "", null) is string p && File.Exists(p)) return Path.GetFullPath(p);
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            if (Path.IsPathFullyQualified(d) && File.Exists(Path.Combine(d, "cglctl.exe"))) return Path.Combine(d, "cglctl.exe");
        throw Error("not_found");
    }

    internal static CliError Error(string code) => CliError.Failure("ERR_CGL_" + code.ToUpperInvariant(),
        "CGL: " + code, code switch
        {
            "not_found" or "launcher_not_found" => "set BEDD_CGLCTL and, if needed, COPPER_LAUNCHER",
            "access_denied" => "authorize this BeDD.exe, BEDD_HOME and instances folder with cglctl bedd authorize",
            "login_required" or "account_missing" => "sign in again in CGL and run BeDD account list --source cgl",
            "bloader_missing" => "restore the loader folder supplied with this BeDD build",
            "refresh_required" => "refresh the named clone before launching",
            "bloader_failed" or "bloader_timeout" => "inspect BLoader and LeviLamina logs inside this test clone",
            "image_prepare" => "a clean Windows GDK x64 base executable is required",
            "unsupported" => "install the matching BeDD-enabled cglctl and CGL host",
            _ => "check the selected CGL profile and instance"
        });

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int kind);
    [LibraryImport("kernel32.dll")]
    private static partial int SetHandleInformation(nint handle, uint mask, uint flags);

    private async Task<JsonObject> Invoke(params string[] args)
    {
        // The CLI's own inherited pipes (e.g. PowerShell capturing JSON) must not
        // escape to the long-lived desktop host. The helper gets new pipes below.
        for (int kind = -10; kind >= -12; kind--)
        {
            nint handle = GetStdHandle(kind);
            if (handle != 0 && handle != -1) SetHandleInformation(handle, 1, 0);
        }
        var info = new ProcessStartInfo(_exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        foreach (var a in _args.Concat(args)) info.ArgumentList.Add(a);
        using var p = Process.Start(info) ?? throw Error("not_found");
        p.StandardInput.Close();
        // A cold start can leave the long-lived desktop host holding inherited
        // standard handles. cglctl emits one JSON line. Never wait for host EOF.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(195));
        var read = p.StandardOutput.ReadLineAsync(limit.Token);
        _ = p.StandardError.ReadToEndAsync(limit.Token);
        try { await p.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { if (!p.HasExited) p.Kill(); throw Error("receipt_pending"); }
        var result = JsonNode.Parse(await read ?? throw Error("invalid_receipt"))?.AsObject() ?? throw Error("invalid_receipt");
        if (result["schemaVersion"]?.GetValue<int>() != 1) throw Error("unsupported");
        if (result["error"]?["code"] is JsonNode e) throw Error(e.GetValue<string>());
        if (p.ExitCode != 0 || result["data"] is not JsonObject data) throw Error("invalid_receipt");
        if (args[0] is "request" or "bedd" && (string?)result["requestId"] != args[^1]) throw Error("invalid_receipt");
        return data;
    }

    public JsonObject Request(JsonObject request, Action<JsonObject, byte[]?>? receive = null)
    {
        try { return Exchange(request, receive).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidOperationException
            or OperationCanceledException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { throw Error("transport_failed"); }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    private async Task<JsonObject> Exchange(JsonObject request, Action<JsonObject, byte[]?>? receive)
    {
        if (_host == 0)
        {
            if ((await Invoke("schema"))["commands"]?.AsArray().Any(c => (string?)c == "bedd connect") != true)
                throw Error("unsupported");
            var host = await Invoke("host", "status");
            if ((bool?)host["beddV2"] != true || (string?)host["arch"] != "x86_64") throw Error("unsupported");
            _host = (int?)host["hostPid"] ?? throw Error("unsupported");
        }
        string id = Guid.NewGuid().ToString("D");
        using var pipe = new NamedPipeServerStream("BeDD.CGL." + id, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connected = pipe.WaitForConnectionAsync(timeout.Token);
        var receipt = Invoke("bedd", "connect", "--timeout", "180", "--operation", id);
        if (await Task.WhenAny(connected, receipt) == receipt && receipt.IsFaulted) await receipt;
        await connected;
        if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid) == 0 || pid != _host ||
            Launcher.ImagePath(pid) is not { } image || !Launcher.SamePath(image, _launcher) ||
            Process.GetProcessById(pid).SessionId != Process.GetCurrentProcess().SessionId) throw Error("host_mismatch");
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        var token = timeout.Token;
        var bytes = System.Text.Encoding.UTF8.GetBytes(request.ToJsonString());
        if (bytes.Length > 65536) throw Error("request_too_large");
        await pipe.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
        await pipe.WriteAsync(bytes, token);
        async Task<JsonObject> Next()
        {
            byte[] header = new byte[4];
            await pipe.ReadExactlyAsync(header, token);
            int n = BitConverter.ToInt32(header);
            if (n is < 2 or > 2097152) throw Error("invalid_frame");
            byte[] frame = new byte[n];
            await pipe.ReadExactlyAsync(frame, token);
            var obj = JsonNode.Parse(frame)?.AsObject() ?? throw Error("invalid_frame");
            if (obj["error"] is JsonNode error) throw Error(error.GetValue<string>());
            return obj;
        }
        var data = (await Next())["data"]?.AsObject() ?? throw Error("invalid_frame");
        byte[]? session = null;
        try
        {
            if (data["sessionSize"] is JsonNode size)
            {
                int n = (int)size;
                if ((string?)request["action"] != "account.prepare" || receive == null || n is < 1 or > 262144)
                    throw Error("invalid_frame");
                session = GC.AllocateUninitializedArray<byte>(n, pinned: true);
                await pipe.ReadExactlyAsync(session, token);
            }
            await receipt;
            receive?.Invoke(data, session);
            return data;
        }
        finally { if (session != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(session); }
    }
}
