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
    private GameClient? _control;
    private GameClient? _observe;

    public AgentSession(Func<IReadOnlyList<GameEndpoint>> endpoints, Func<GameEndpoint, bool>? preferred = null, TimeSpan? connectTimeout = null)
    {
        _endpoints = endpoints;
        _preferred = preferred;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10);
    }

    public GameEndpoint? Selected { get; private set; }
    public HashSet<string> Features { get; } = new(StringComparer.Ordinal);
    public string Platform { get; private set; } = "";
    public bool Android => Platform == "android";
    // The revision of the last UI view this session saw (Windows: the baseline of the next `since`).
    public string? LastRevision { get; set; }
    // The last UI view this session saw (the baseline of the client-side diff).
    public List<string>? LastUiLines { get; set; }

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
        await DropAsync().ConfigureAwait(false);
        Selected = endpoint;
        LastUiLines = null;
        LastRevision = null;
        var control = await ControlAsync(cancel).ConfigureAwait(false);
        var ping = await control.CallAsync(new JsonObject { ["op"] = "ping" }, TimeSpan.FromSeconds(10), cancel).ConfigureAwait(false);
        Features.Clear();
        if (ping["features"] is JsonArray features)
            foreach (var f in features)
                if (f is JsonValue v && v.TryGetValue(out string? s) && s is not null)
                    Features.Add(s);
        Platform = (string?)ping["platform"] ?? "windows";
    }

    // The selected game, choosing one when none is: the one the command line named, or the only
    // running game client.
    public async Task<GameEndpoint> EnsureAsync(CancellationToken cancel)
    {
        var all = _endpoints();
        if (Selected is { } selected && all.Any(e => e.Pid == selected.Pid && e.Url == selected.Url))
            return selected;
        var pick = _preferred is not null ? all.Where(_preferred).ToList() : all.Where(e => e.Kind == "client").ToList();
        if (pick.Count != 1)
            throw new AgentError(
                (pick.Count == 0 ? "No game to drive. " : "Several games are running: select one with the game tool. ") + Listing(all));
        await SelectAsync(pick[0], cancel).ConfigureAwait(false);
        return pick[0];
    }

    public async Task<GameClient> ControlAsync(CancellationToken cancel)
    {
        if (_control is { IsOpen: true } open)
            return open;
        _control?.Dispose();
        _control = null;
        return _control = await ConnectNewAsync(cancel).ConfigureAwait(false);
    }

    public async Task<GameClient> ObserveAsync(CancellationToken cancel)
    {
        if (_observe is { IsOpen: true } open)
            return open;
        _observe?.Dispose();
        _observe = null;
        return _observe = await ConnectNewAsync(cancel).ConfigureAwait(false);
    }

    private async Task<GameClient> ConnectNewAsync(CancellationToken cancel)
    {
        var endpoint = Selected ?? throw new AgentError("no game selected");
        try
        {
            return await GameClient.ConnectAsync(endpoint, _connectTimeout, cancel).ConfigureAwait(false);
        }
        catch (GameClientException e)
        {
            throw new AgentError($"cannot reach game {Describe(endpoint)}: {e.Message}");
        }
    }

    private async Task DropAsync()
    {
        var control = _control;
        var observe = _observe;
        _control = null;
        _observe = null;
        if (control is not null)
            await control.DisposeAsync().ConfigureAwait(false);
        if (observe is not null)
            await observe.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await DropAsync().ConfigureAwait(false);
}
