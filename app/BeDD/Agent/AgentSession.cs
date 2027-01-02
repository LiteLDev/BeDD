using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Agent;

// A tool call that cannot be done: the text goes back to the agent as the tool's error result.
internal sealed class AgentError(string message) : Exception(message);

// The game an MCP session drives: its endpoint, two connections (one for actions, one for reads and
// waits, so a long read never queues behind an action on the same connection, which the mod serves
// in order) and what it supports (ping's features and platform). Also the last UI view this session
// saw, for targets that do not diff views themselves.
internal sealed class AgentSession : IAsyncDisposable
{
    private readonly Func<IReadOnlyList<GameEndpoint>> _endpoints;
    private readonly Func<GameEndpoint, bool>? _preferred;
    private readonly TimeSpan _connectTimeout;

    private sealed class Selection(GameClient? control = null, string platform = "", bool disconnected = false) : IDisposable
    {
        public GameClient? Control { get; } = control;
        public GameClient? Observe { get; set; }
        public string Platform { get; } = platform;
        public bool Disconnected { get; } = disconnected;
        public HashSet<string> Features { get; } = new(StringComparer.Ordinal);
        public string? Revision { get; set; }
        public List<string>? Lines { get; set; }

        public void Dispose()
        {
            Control?.Dispose();
            Observe?.Dispose();
        }
    }

    private Selection _current = new();

    public AgentSession(Func<IReadOnlyList<GameEndpoint>> endpoints, Func<GameEndpoint, bool>? preferred = null, TimeSpan? connectTimeout = null)
    {
        _endpoints = endpoints;
        _preferred = preferred;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10);
    }

    public string ProtocolVersion { get; internal set; } = McpServer.LatestProtocol;
    public GameEndpoint? Selected => _current.Control?.Endpoint;
    public HashSet<string> Features => _current.Features;
    public string Platform => _current.Platform;
    public bool Android => Platform == "android";
    // The revision of the last UI view this session saw (Windows: the baseline of the next `since`).
    public string? LastRevision { get => _current.Revision; set => _current.Revision = value; }
    // The last UI view this session saw (the baseline of the client-side diff).
    public List<string>? LastUiLines { get => _current.Lines; set => _current.Lines = value; }

    public IReadOnlyList<GameEndpoint> List() => _endpoints();

    public static string Describe(GameEndpoint e)
    {
        var parts = new List<string> { e.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (e.Instance.Length > 0)
            parts.Add(e.Instance);
        if (e.Label.Length > 0)
            parts.Add("label=" + e.Label);
        parts.Add(e.Kind);
        return string.Join(' ', parts);
    }

    // The endpoint `what` names: a pid, an instance (folder name) or a label, exactly, ignoring case.
    public GameEndpoint Find(string what)
    {
        var all = _endpoints();
        var hits = all.Where(e =>
            e.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture) == what ||
            string.Equals(e.Instance, what, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Label, what, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 1)
            return hits[0];
        if (hits.Count == 0)
            throw new AgentError($"no running game is '{what}' (pid, instance or label). {Listing(all)}");
        throw new AgentError($"{hits.Count} games match '{what}': select one by pid. {Listing(hits)}");
    }

    public static string Listing(IReadOnlyList<GameEndpoint> all) =>
        all.Count == 0
            ? "No BeDD game is running: start one with `BeDD.exe launch --slot 1`."
            : "Running: " + string.Join("; ", all.Select(Describe)) + ".";

    public async Task SelectAsync(GameEndpoint endpoint, CancellationToken cancel)
    {
        var control = await ConnectNewAsync(endpoint, cancel).ConfigureAwait(false);
        Selection next;
        try
        {
            var ping = await control.CallAsync("ping", _connectTimeout, cancel).ConfigureAwait(false);
            if (!GameClient.IsOk(ping) || !control.IsOpen)
                throw new AgentError("the selected game failed its ping");
            next = new Selection(control, (string?)ping["platform"] ?? "windows");
            if (ping["features"] is JsonArray features)
                foreach (var f in features)
                    if (f is JsonValue v && v.TryGetValue(out string? s) && s is not null)
                        next.Features.Add(s);
            cancel.ThrowIfCancellationRequested();
        }
        catch
        {
            control.Dispose();
            throw;
        }
        Interlocked.Exchange(ref _current, next).Dispose();
    }

    // The selected game, choosing one when none is: the one the command line named, or the only
    // running game client.
    public async Task<GameEndpoint> EnsureAsync(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (_current.Disconnected)
            throw Disconnected();
        var all = _endpoints();
        if (_current.Control is { } control)
        {
            var selected = control.Endpoint;
            if (control.IsOpen && all.Any(e => e.Pid == selected.Pid && e.Url == selected.Url &&
                e.ProcessStartUtcTicks == selected.ProcessStartUtcTicks && e.Token == selected.Token))
                return selected;
            Interlocked.Exchange(ref _current, new Selection(disconnected: true)).Dispose();
            throw Disconnected();
        }
        var pick = _preferred is not null ? all.Where(_preferred).ToList() : all.Where(e => e.Kind == "client").ToList();
        if (pick.Count != 1)
            throw new AgentError(
                (pick.Count == 0 ? "No game to drive. " : "Several games are running: select one with the game tool. ") + Listing(all));
        await SelectAsync(pick[0], cancel).ConfigureAwait(false);
        return pick[0];
    }

    private static AgentError Disconnected() => new("the selected game disconnected; select a game again with game select");

    public Task<GameClient> ControlAsync(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        return _current.Control is { IsOpen: true } open ? Task.FromResult(open) : throw Disconnected();
    }

    public async Task<GameClient> ObserveAsync(CancellationToken cancel)
    {
        var current = _current;
        if (current.Control is not { IsOpen: true } control)
            throw Disconnected();
        if (current.Observe is { IsOpen: true } open)
            return open;
        current.Observe?.Dispose();
        return current.Observe = await ConnectNewAsync(control.Endpoint, cancel).ConfigureAwait(false);
    }

    private async Task<GameClient> ConnectNewAsync(GameEndpoint endpoint, CancellationToken cancel)
    {
        try
        {
            return await GameClient.ConnectAsync(endpoint, _connectTimeout, cancel).ConfigureAwait(false);
        }
        catch (GameClientException)
        {
            throw new AgentError($"cannot reach game {Describe(endpoint)}");
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _current, new Selection()).Dispose();
        return ValueTask.CompletedTask;
    }
}
