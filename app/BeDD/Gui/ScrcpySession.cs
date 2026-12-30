using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BeDD.Core;

namespace BeDD.Gui;

internal sealed class ScrcpySession : IAsyncDisposable
{
    internal static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan DefaultRetryInitialDelay = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan DefaultRetryMaxDelay = TimeSpan.FromMilliseconds(250);

    internal interface IShell : IDisposable
    {
        CancellationToken Exited { get; }
        string Diagnostics { get; }
    }

    internal sealed record Transport(
        Action<string, string, string> Push,
        Func<string, string, int> Forward,
        Func<List<AdbForward>> ListForwards,
        Action<string, int> RemoveForward,
        Action<string, string> RemoveJar,
        Func<string[], IShell> StartShell,
        Func<TcpClient, int, CancellationToken, ValueTask> Connect);

    private readonly Transport _transport;
    private readonly string _serial;
    private readonly object _disposeLock = new();
    private Task? _cleanup;
    private string? _remoteJar;
    private AdbForward? _ownedForward;
    private IShell? _shell;
    private TcpClient? _client;

    private ScrcpySession(Transport transport, string serial)
    {
        _transport = transport;
        _serial = serial;
    }

    public ScrcpyCodecMeta CodecMeta { get; private set; }

    public static Task<ScrcpySession> StartAsync(
        AdbClient adb, string serial, int maxSize, int maxFps, CancellationToken ct,
        TimeSpan? startupTimeout = null) =>
        StartAsync(new Transport(
            adb.Push, adb.ForwardLocalAbstract, adb.ListForwards, adb.RemoveForward,
            (device, path) => adb.Shell(device, $"rm -f {path}", 5000),
            args => new AdbShell(adb.ResolveAdbPath(), args),
            static (client, port, token) => client.ConnectAsync(IPAddress.Loopback, port, token)),
            serial, maxSize, maxFps, ct, startupTimeout);

    internal static async Task<ScrcpySession> StartAsync(
        Transport transport, string serial, int maxSize, int maxFps, CancellationToken ct,
        TimeSpan? startupTimeout = null, TimeSpan? retryInitialDelay = null, TimeSpan? retryMaxDelay = null)
    {
        ct.ThrowIfCancellationRequested();
        TimeSpan connectTimeout = startupTimeout ?? DefaultStartupTimeout;
        TimeSpan initialDelay = retryInitialDelay ?? DefaultRetryInitialDelay;
        TimeSpan maxDelay = retryMaxDelay ?? DefaultRetryMaxDelay;
        if (connectTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(startupTimeout), "Startup timeout must be positive.");
        if (initialDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryInitialDelay), "Retry delay cannot be negative.");
        if (maxDelay < initialDelay)
            maxDelay = initialDelay;

        string jar = Path.Combine(AppContext.BaseDirectory, "scrcpy-server.jar");
        if (!File.Exists(jar))
            throw new FileNotFoundException("Missing scrcpy-server.jar beside the executable.", jar);

        string scid = RandomNumberGenerator.GetInt32(1, int.MaxValue).ToString("x8");
        string remoteJar = $"/data/local/tmp/bedd-scrcpy-{scid}.jar";
        string socketName = $"scrcpy_{scid}";
        var session = new ScrcpySession(transport, serial);
        try
        {
            // Keep the synchronous adb commands off the window thread.
            session._shell = await Task.Run(() =>
            {
                transport.Push(serial, jar, remoteJar);
                session._remoteJar = remoteJar;
                ct.ThrowIfCancellationRequested();
                int localPort = transport.Forward(serial, socketName);
                session._ownedForward = new AdbForward(serial, localPort, $"localabstract:{socketName}");
                ct.ThrowIfCancellationRequested();
                return transport.StartShell([
                    "-s", serial, "shell", $"CLASSPATH={remoteJar}", "app_process", "/", "com.genymobile.scrcpy.Server",
                    .. ScrcpyProtocol.BuildServerArgs(scid, maxSize, maxFps),
                ]);
            }, ct).ConfigureAwait(false);

            await session.ConnectAsync(session._shell, connectTimeout, initialDelay, maxDelay, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ConnectAsync(
        IShell shell, TimeSpan startupTimeout, TimeSpan retryInitialDelay, TimeSpan retryMaxDelay, CancellationToken ct)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, shell.Exited);
        startup.CancelAfter(startupTimeout);
        CancellationToken token = startup.Token;
        byte[] probe = new byte[1];
        TimeSpan delay = retryInitialDelay;
        int localPort = _ownedForward!.LocalPort;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                if (attempt != 0)
                {
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    if (delay < retryMaxDelay)
                    {
                        delay = delay.Ticks > retryMaxDelay.Ticks / 2
                            ? retryMaxDelay
                            : TimeSpan.FromTicks(delay.Ticks == 0 ? retryMaxDelay.Ticks : delay.Ticks * 2);
                    }
                }
                token.ThrowIfCancellationRequested();
                _client = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    await _transport.Connect(_client, localPort, token).ConfigureAwait(false);
                    _client.NoDelay = true;
                    // adb can accept and immediately close before the Android socket is ready.
                    // Leave the dummy byte in the stream for the protocol reader.
                    if (await _client.Client.ReceiveAsync(probe.AsMemory(), SocketFlags.Peek, token).ConfigureAwait(false) != 0)
                        break;
                }
                catch (SocketException)
                {
                    // A refused or reset connection is transient during startup.
                }
                _client.Dispose();
                _client = null;
            }

            token.ThrowIfCancellationRequested();
            CodecMeta = await ScrcpyProtocol.ReadHandshakeAsync(_client.GetStream(), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (shell.Exited.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IOException($"scrcpy adb shell exited during startup. {shell.Diagnostics}", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"scrcpy startup timed out. {shell.Diagnostics}", ex);
        }
    }

    public async ValueTask<(ScrcpyPacketHeader Header, byte[] Payload)?> ReadNextPacketAsync(CancellationToken ct)
    {
        NetworkStream stream = _client!.GetStream();
        if (await ScrcpyProtocol.ReadPacketHeaderAsync(stream, ct).ConfigureAwait(false) is not { } header)
            return null;

        byte[] payload = new byte[header.Length];
        await ScrcpyProtocol.ReadExactlyAsync(stream, payload, ct).ConfigureAwait(false);
        return (header, payload);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
            return new ValueTask(_cleanup ??= Task.Run(Cleanup));
    }

    private void Cleanup()
    {
        try { _client?.Dispose(); } catch (Exception) { }
        try { _shell?.Dispose(); } catch (Exception) { }
        if (_ownedForward is { LocalPort: > 0 } owned)
        {
            try
            {
                if (AdbClient.IsUniqueForward(_transport.ListForwards(), owned))
                    _transport.RemoveForward(owned.Serial, owned.LocalPort);
            }
            catch (Exception) { }
        }
        if (_remoteJar is not null)
        {
            try { _transport.RemoveJar(_serial, _remoteJar); } catch (Exception) { }
        }
    }

    private sealed class AdbShell : IShell
    {
        private readonly Process _process = new();
        private readonly CancellationTokenSource _exited = new();
        private readonly OutputTail _stdout = new();
        private readonly OutputTail _stderr = new();
        private readonly Task _drains = Task.CompletedTask;

        public AdbShell(string adbPath, string[] args)
        {
            var start = new ProcessStartInfo(adbPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (string arg in args)
                start.ArgumentList.Add(arg);

            try
            {
                _process.StartInfo = start;
                _process.Exited += OnExited;
                _process.EnableRaisingEvents = true;
                if (!_process.Start())
                    throw new InvalidOperationException("Failed to start scrcpy adb shell.");
                _drains = Task.WhenAll(_stdout.DrainAsync(_process.StandardOutput), _stderr.DrainAsync(_process.StandardError));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public CancellationToken Exited => _exited.Token;

        private void OnExited(object? sender, EventArgs e)
        {
            try { _exited.Cancel(); } catch (ObjectDisposedException) { }
        }

        public string Diagnostics
        {
            get
            {
                if (_exited.IsCancellationRequested)
                    _drains.Wait(250);
                return $"stderr: {_stderr}\nstdout: {_stdout}";
            }
        }

        public void Dispose()
        {
            _process.Exited -= OnExited;
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch (Exception) { }
            try { _process.WaitForExit(500); } catch (Exception) { }
            try { _drains.Wait(250); } catch (Exception) { }
            try { _process.StandardOutput.Dispose(); } catch (Exception) { }
            try { _process.StandardError.Dispose(); } catch (Exception) { }
            _process.Dispose();
            _exited.Dispose();
        }
    }

    private sealed class OutputTail
    {
        private readonly char[] _ring = new char[4096];
        private int _next;
        private bool _wrapped;

        public async Task DrainAsync(StreamReader reader)
        {
            // Schedule both pipes independently even when one has continuous buffered output.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            char[] buffer = new char[512];
            try
            {
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
                {
                    lock (_ring)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            _ring[_next++] = buffer[i];
                            if (_next == _ring.Length)
                            {
                                _next = 0;
                                _wrapped = true;
                            }
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public override string ToString()
        {
            lock (_ring)
            {
                string prefix = _wrapped ? new string(_ring, _next, _ring.Length - _next) : "";
                return prefix + new string(_ring, 0, _next);
            }
        }
    }
}
