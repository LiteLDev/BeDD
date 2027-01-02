using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeDD.Agent;

// One MCP session per stdio connection. Only the reader advances the handshake.
internal sealed class McpServer(AgentSession session, TextWriter log)
{
    public const string LatestProtocol = "2025-11-25";
    private static readonly string[] Protocols = [LatestProtocol, "2025-06-18", "2024-11-05"];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int MaxLineBytes = 4 << 20;
    internal const int MaxInFlight = 8;

    private enum Phase { Uninitialized, Initializing, Initialized }
    private Phase _phase;
    private readonly Dictionary<string, CancellationTokenSource> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    private const string Instructions =
        "Drives a Minecraft Bedrock game run by BeDD. observe first: a world line and the UI of the screen in front " +
        "(later calls show only what changed). Put every step you already know into one act call. Use wait instead of " +
        "observing in a loop. Take a screenshot only when text cannot answer.";

    public Task RunAsync(Stream input, TextWriter output, CancellationToken cancel) =>
        RunAsync<byte>(input.ReadAsync, (byte)'\n', line => Utf8.GetString(line.Span), output, cancel);

    public Task RunAsync(TextReader input, TextWriter output, CancellationToken cancel) =>
        RunAsync<char>(input.ReadAsync, '\n', line => Utf8.GetByteCount(line.Span) <= MaxLineBytes ? line.ToString() : null, output, cancel);

    // Frame bytes before decoding: a damaged or oversized line cannot consume the next message.
    private async Task RunAsync<T>(Func<Memory<T>, CancellationToken, ValueTask<int>> read, T lf,
        Func<ReadOnlyMemory<T>, string?> decode, TextWriter output, CancellationToken cancel) where T : IEquatable<T>
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var writer = new SemaphoreSlim(1, 1);
        var pending = new List<Task>();
        var buffer = new T[8192];
        var line = new ArrayBufferWriter<T>();
        bool oversized = false;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                int count = await read(buffer, stop.Token).AsTask().WaitAsync(stop.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    if (oversized || line.WrittenCount > 0)
                        await DispatchLineAsync().ConfigureAwait(false);
                    break;
                }
                for (int start = 0; start < count;)
                {
                    int end = Array.IndexOf(buffer, lf, start, count - start);
                    int length = (end < 0 ? count : end) - start;
                    oversized |= line.WrittenCount + length > MaxLineBytes;
                    if (!oversized && length > 0)
                        line.Write(buffer.AsSpan(start, length));
                    if (end < 0)
                        break;
                    await DispatchLineAsync().ConfigureAwait(false);
                    line.ResetWrittenCount();
                    oversized = false;
                    start = end + 1;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pending).ConfigureAwait(false);
        }

        async Task DispatchLineAsync()
        {
            stop.Token.ThrowIfCancellationRequested();
            pending.RemoveAll(t => t.IsCompletedSuccessfully);
            string? text = null;
            try
            {
                if (!oversized)
                    text = decode(line.WrittenMemory);
            }
            catch (Exception e) when (e is DecoderFallbackException or EncoderFallbackException) { }
            var reply = HandleLineAsync(text, stop.Token, pending.Count >= MaxInFlight);
            if (reply.IsCompleted)
                await SendAsync(reply).ConfigureAwait(false);
            else
                pending.Add(SendAsync(reply));
        }

        async Task SendAsync(Task<JsonObject?> response)
        {
            try
            {
                if (await response.ConfigureAwait(false) is not { } reply)
                    return;
                await writer.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    await output.WriteAsync(reply.ToJsonString() + "\n").ConfigureAwait(false);
                    await output.FlushAsync(stop.Token).ConfigureAwait(false);
                }
                finally { writer.Release(); }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    public Task<JsonObject?> HandleAsync(JsonObject message, CancellationToken cancel)
    {
        try { return HandleLineAsync(message.ToJsonString(), cancel, false); }
        catch (Exception) { return Task.FromResult<JsonObject?>(ErrorReply(null, -32600, "Invalid Request")); }
    }

    private async Task<JsonObject?> HandleLineAsync(string? line, CancellationToken cancel, bool busy)
    {
        JsonNode? id = null;
        try
        {
            if (line is null)
                return ErrorReply(null, -32700, "Parse error");
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var message = doc.RootElement;
            var rawId = Field(message, "id");
            id = RequestId(rawId);
            if (Text(message, "jsonrpc") != "2.0" || Text(message, "method") is not { } method ||
                message.TryGetProperty("result", out _) || message.TryGetProperty("error", out _) ||
                (rawId.ValueKind != JsonValueKind.Undefined && id is null))
                return ErrorReply(id, -32600, "Invalid Request");

            var args = Field(message, "params");
            bool validParams = args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Object;
            if (id is null)
            {
                if (validParams)
                    Notify(method, args);
                return null;
            }
            string key = id.ToJsonString();
            lock (_pending)
            {
                if (method.StartsWith("notifications/", StringComparison.Ordinal) || _pending.ContainsKey(key))
                    return ErrorReply(id, -32600, "Invalid Request");
            }
            if (!validParams)
                return ErrorReply(id, -32602, "Invalid params");

            switch (method)
            {
                case "ping":
                    return Success(id, new JsonObject());
                case "initialize":
                    return Initialize(id, args);
                case "tools/list" or "tools/call" when _phase != Phase.Initialized:
                    return ErrorReply(id, -32600, "Initialization required");
                case "tools/list":
                    return Success(id, new JsonObject { ["tools"] = AgentTools.Definitions(session.ProtocolVersion) });
                case "tools/call":
                    var arguments = Field(args, "arguments");
                    string? name = Text(args, "name");
                    if (name is not ("game" or "observe" or "act" or "wait") ||
                        (arguments.ValueKind == JsonValueKind.Undefined && name is "act" or "wait") ||
                        arguments.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
                        return ErrorReply(id, -32602, "Invalid params");
                    return await CallAsync(id, key, name, arguments, cancel, busy).ConfigureAwait(false);
                default:
                    return ErrorReply(id, -32601, "Method not found");
            }
        }
        catch (JsonException) { return ErrorReply(null, -32700, "Parse error"); }
        catch (InvalidOperationException) { return ErrorReply(id, -32600, "Invalid Request"); }
        catch (Exception)
        {
            return id is null ? ErrorReply(null, -32600, "Invalid Request") : ErrorReply(id, -32603, "Internal error");
        }
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement obj, string name)
    {
        var value = Field(obj, name);
        string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static JsonNode? RequestId(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
            return JsonValue.Create(value.GetString());
        if (value.ValueKind != JsonValueKind.Number)
            return null;
        string raw = value.GetRawText();
        return raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0 ? JsonNode.Parse(raw == "-0" ? "0" : raw) : null;
    }

    private void Notify(string method, JsonElement args)
    {
        if (method == "notifications/initialized" && _phase == Phase.Initializing)
            _phase = Phase.Initialized;
        if (method == "notifications/cancelled" && Field(args, "reason").ValueKind is JsonValueKind.Undefined or JsonValueKind.String &&
            RequestId(Field(args, "requestId")) is { } id)
        {
            lock (_pending)
                if (_pending.TryGetValue(id.ToJsonString(), out var request))
                    request.Cancel();
        }
    }

    private JsonObject Initialize(JsonNode id, JsonElement args)
    {
        if (_phase != Phase.Uninitialized)
            return ErrorReply(id, -32600, "Already initialized");
        var info = Field(args, "clientInfo");
        if (Text(args, "protocolVersion") is not { } asked || Field(args, "capabilities").ValueKind != JsonValueKind.Object ||
            Text(info, "name") is null || Text(info, "version") is null)
            return ErrorReply(id, -32602, "Invalid params");
        session.ProtocolVersion = Protocols.Contains(asked) ? asked : LatestProtocol;
        _phase = Phase.Initializing;
        return Success(id, new JsonObject
        {
            ["protocolVersion"] = session.ProtocolVersion,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "bedd", ["version"] = BuildInfo.Version },
            ["instructions"] = Instructions,
        });
    }

    private async Task<JsonObject?> CallAsync(JsonNode id, string key, string name, JsonElement args, CancellationToken cancel, bool busy)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        lock (_pending)
        {
            if (busy || _pending.Count >= MaxInFlight)
                return ErrorReply(id, -32000, "Too many requests");
            if (!_pending.TryAdd(key, request))
                return ErrorReply(id, -32600, "Invalid Request");
        }
        try
        {
            // Observation also mutates the shared UI baseline and may select the initial endpoint.
            await _sessionGate.WaitAsync(request.Token).ConfigureAwait(false);
            try
            {
                cancel.ThrowIfCancellationRequested();
                var arguments = args.ValueKind == JsonValueKind.Object ? JsonObject.Create(args)! : new JsonObject();
                var result = await Task.Run(() => AgentTools.CallAsync(session, name, arguments, request.Token), request.Token)
                    .ConfigureAwait(false);
                return request.IsCancellationRequested ? null : Success(id, result.ForProtocol(session.ProtocolVersion));
            }
            finally { _sessionGate.Release(); }
        }
        catch (Exception) when (request.IsCancellationRequested || cancel.IsCancellationRequested) { return null; }
        catch (Exception)
        {
            try { await log.WriteLineAsync("bedd mcp: request failed").ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            return ErrorReply(id, -32603, "Internal error");
        }
        finally { lock (_pending) _pending.Remove(key); }
    }

    private static JsonObject Success(JsonNode id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result,
    };

    private static JsonObject ErrorReply(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };
}
