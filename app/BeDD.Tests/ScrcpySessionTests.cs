using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using BeDD.Core;
using BeDD.Gui;

namespace BeDD.Tests;

public class ScrcpySessionTests
{
    private sealed class FakeShell : ScrcpySession.IShell
    {
        public CancellationToken Exited { get; init; }
        public string Diagnostics => "stderr: could not start encoder";
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    private sealed class FakeAdb(int port)
    {
        public FakeShell Shell { get; init; } = new();
        public List<(string Serial, int Port)> RemovedForwards { get; } = [];
        public List<(string Serial, string Path)> RemovedJars { get; } = [];
        public string RemoteJar { get; private set; } = "";
        public string SocketName { get; private set; } = "";
        public string[] ShellArgs { get; private set; } = [];
        public int Attempts { get; private set; }
        public Action<int>? OnConnect { get; init; }
        public Func<string, List<AdbForward>>? OnListForwards { get; init; }

        public Task<ScrcpySession> StartAsync(
            CancellationToken ct,
            TimeSpan? startupTimeout = null,
            TimeSpan? retryInitialDelay = null,
            TimeSpan? retryMaxDelay = null)
        {
            var transport = new ScrcpySession.Transport(
                (serial, local, remote) =>
                {
                    Assert.Equal("test-device", serial);
                    Assert.Equal(Path.Combine(AppContext.BaseDirectory, "scrcpy-server.jar"), local);
                    RemoteJar = remote;
                },
                (serial, name) =>
                {
                    Assert.Equal("test-device", serial);
                    SocketName = name;
                    return port;
                },
                () => OnListForwards is not null
                    ? OnListForwards(SocketName)
                    : [new AdbForward("test-device", port, $"localabstract:{SocketName}")],
                (serial, localPort) => RemovedForwards.Add((serial, localPort)),
                (serial, path) => RemovedJars.Add((serial, path)),
                args =>
                {
                    ShellArgs = args;
                    return Shell;
                },
                (client, localPort, token) =>
                {
                    Assert.Equal(port, localPort);
                    Attempts++;
                    OnConnect?.Invoke(Attempts);
                    return client.ConnectAsync(IPAddress.Loopback, localPort, token);
                });
            return ScrcpySession.StartAsync(
                transport, "test-device", 1280, 30, ct,
                startupTimeout, retryInitialDelay, retryMaxDelay);
        }

        public void AssertCleanedUp()
        {
            Assert.Equal(1, Shell.DisposeCount);
            Assert.Equal(("test-device", port), Assert.Single(RemovedForwards));
            Assert.Equal(("test-device", RemoteJar), Assert.Single(RemovedJars));
        }
    }

    [Fact]
    public async Task RetriesClosedForwardReadsPacketAndEofAndRemovesOnlyOwnedResources()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var adb = new FakeAdb(((IPEndPoint)listener.LocalEndpoint).Port);
        var starting = adb.StartAsync(ct);
        (await listener.AcceptTcpClientAsync(ct)).Dispose();
        using var peer = await listener.AcceptTcpClientAsync(ct);
        byte[] video =
        [
            0, 0x68, 0x32, 0x36, 0x34, 0, 0, 5, 0, 0, 0, 2, 0xd0,
            0x40, 0, 0, 0, 0, 0, 0, 42, 0, 0, 0, 4,
            0, 0, 1, 0x65,
        ];
        NetworkStream stream = peer.GetStream();
        await stream.WriteAsync(video, ct);
        peer.Client.Shutdown(SocketShutdown.Send);

        await using (var session = await starting)
        {
            Assert.Equal(2, adb.Attempts);
            Assert.Matches("^scrcpy_[0-7][0-9a-f]{7}$", adb.SocketName);
            string scid = adb.SocketName[7..];
            Assert.NotEqual("00000000", scid);
            Assert.Equal($"/data/local/tmp/bedd-scrcpy-{scid}.jar", adb.RemoteJar);
            string[] expectedArgs =
            [
                "-s", "test-device", "shell", $"CLASSPATH={adb.RemoteJar}", "app_process", "/", "com.genymobile.scrcpy.Server",
                .. ScrcpyProtocol.BuildServerArgs(scid, 1280, 30),
            ];
            Assert.Equal(expectedArgs, adb.ShellArgs);
            Assert.Equal(new ScrcpyCodecMeta(ScrcpyProtocol.CodecH264, 1280, 720), session.CodecMeta);
            var packet = Assert.NotNull(await session.ReadNextPacketAsync(ct));
            Assert.Equal(new ScrcpyPacketHeader(false, true, 42, 4), packet.Header);
            Assert.Equal(video[^4..], packet.Payload);
            Assert.Null(await session.ReadNextPacketAsync(ct));
            Assert.Empty(adb.RemovedForwards);
            await session.DisposeAsync();
        }
        Assert.Equal(0, await stream.ReadAsync(new byte[1], ct));
        adb.AssertCleanedUp();
    }

    [Fact]
    public async Task ShellExitBeforeConnectReportsStderrWithoutRetrying()
    {
        var adb = new FakeAdb(12345)
        {
            Shell = new FakeShell { Exited = new CancellationToken(canceled: true) },
            OnConnect = _ => throw new InvalidOperationException("Unexpected connection"),
        };
        var error = await Assert.ThrowsAsync<IOException>(() => adb.StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains("stderr: could not start encoder", error.Message);
        Assert.Equal(0, adb.Attempts);
        adb.AssertCleanedUp();
    }

    [Fact]
    public async Task CancellationDuringRetryStopsConnectingAndCleansUp()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var adb = new FakeAdb(12346)
        {
            OnConnect = attempt =>
            {
                if (attempt == 2)
                    stop.Cancel();
                throw new SocketException((int)SocketError.ConnectionRefused);
            },
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adb.StartAsync(stop.Token));
        Assert.Equal(2, adb.Attempts);
        adb.AssertCleanedUp();
    }

    [Fact]
    public async Task InvalidHandshakeClosesSocketAndCleansUp()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var adb = new FakeAdb(((IPEndPoint)listener.LocalEndpoint).Port);
        var starting = adb.StartAsync(ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        await peer.GetStream().WriteAsync(new byte[13], ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => starting);
        Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], ct));
        Assert.Equal(1, adb.Attempts);
        adb.AssertCleanedUp();
    }

    [Theory]
    [InlineData("different-socket")]
    [InlineData("tcp-target")]
    [InlineData("different-serial")]
    [InlineData("duplicate-port")]
    [InlineData("missing")]
    [InlineData("list-throws")]
    public async Task CleanupSkipsForwardRemovalWhenForwardOwnershipDoesNotMatch(string scenario)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var adb = new FakeAdb(port)
        {
            OnListForwards = socketName => scenario switch
            {
                "different-socket" => [new AdbForward("test-device", port, "localabstract:scrcpy_other")],
                "tcp-target" => [new AdbForward("test-device", port, "tcp:19135")],
                "different-serial" => [new AdbForward("other-device", port, $"localabstract:{socketName}")],
                "duplicate-port" =>
                [
                    new AdbForward("test-device", port, $"localabstract:{socketName}"),
                    new AdbForward("other-device", port, "tcp:19135"),
                ],
                "missing" => [],
                "list-throws" => throw new InvalidOperationException("adb forward --list failed"),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
            },
        };
        var starting = adb.StartAsync(ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        byte[] handshake = [0, 0x68, 0x32, 0x36, 0x34, 0, 0, 5, 0, 0, 0, 2, 0xd0];
        await peer.GetStream().WriteAsync(handshake, ct);

        await using (var session = await starting)
        {
            Assert.Equal(new ScrcpyCodecMeta(ScrcpyProtocol.CodecH264, 1280, 720), session.CodecMeta);
        }

        Assert.Equal(1, adb.Shell.DisposeCount);
        Assert.Empty(adb.RemovedForwards);
        Assert.Equal(("test-device", adb.RemoteJar), Assert.Single(adb.RemovedJars));
    }

    [Fact]
    public async Task ColdStartRetriesPastFortyFastFailuresAndSucceedsWithinDeadline()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var adb = new FakeAdb(((IPEndPoint)listener.LocalEndpoint).Port)
        {
            OnConnect = attempt =>
            {
                if (attempt < 45)
                    throw new SocketException((int)SocketError.ConnectionRefused);
            },
        };
        var starting = adb.StartAsync(
            ct,
            startupTimeout: TimeSpan.FromSeconds(5),
            retryInitialDelay: TimeSpan.FromMilliseconds(5),
            retryMaxDelay: TimeSpan.FromMilliseconds(10));
        using var peer = await listener.AcceptTcpClientAsync(ct);
        byte[] handshake = [0, 0x68, 0x32, 0x36, 0x34, 0, 0, 5, 0, 0, 0, 2, 0xd0];
        await peer.GetStream().WriteAsync(handshake, ct);

        await using var session = await starting;
        Assert.Equal(45, adb.Attempts);
        Assert.Equal(new ScrcpyCodecMeta(ScrcpyProtocol.CodecH264, 1280, 720), session.CodecMeta);
    }

    [Fact]
    public async Task ColdStartTimesOutWhenStartupDeadlineExpires()
    {
        var adb = new FakeAdb(12347)
        {
            OnConnect = _ => throw new SocketException((int)SocketError.ConnectionRefused),
        };
        await Assert.ThrowsAsync<TimeoutException>(() => adb.StartAsync(
            TestContext.Current.CancellationToken,
            startupTimeout: TimeSpan.FromMilliseconds(120),
            retryInitialDelay: TimeSpan.FromMilliseconds(10),
            retryMaxDelay: TimeSpan.FromMilliseconds(20)));
        Assert.True(adb.Attempts >= 2);
        adb.AssertCleanedUp();
    }

    [Fact]
    public async Task ColdStartCancellationAbortsPromptlyDuringBackoff()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var adb = new FakeAdb(12348)
        {
            OnConnect = attempt =>
            {
                if (attempt == 1)
                    stop.Cancel();
                throw new SocketException((int)SocketError.ConnectionRefused);
            },
        };
        var elapsed = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adb.StartAsync(
            stop.Token,
            startupTimeout: TimeSpan.FromSeconds(15),
            retryInitialDelay: TimeSpan.FromSeconds(10),
            retryMaxDelay: TimeSpan.FromSeconds(10)));
        elapsed.Stop();
        Assert.Equal(1, adb.Attempts);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2));
        adb.AssertCleanedUp();
    }
}
