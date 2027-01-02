using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeDD.Agent;

// The Model Context Protocol server of `BeDD.exe agent mcp`: JSON-RPC 2.0 over stdio, one message
// per line (https://modelcontextprotocol.io/specification/2025-06-18/basic/transports#stdio). It
// answers initialize, ping, tools/list and tools/call (the four tools of AgentTools), one message
// at a time, in order. stdout carries only protocol messages; diagnostics go to the log (stderr).
// NativeAOT-safe: JsonNode only.
internal sealed class McpServer(AgentSession session, TextWriter log)
{
    public const string LatestProtocol = "2025-06-18";
    private static readonly string[] Protocols = [LatestProtocol, "2025-03-26", "2024-11-05"];

    private const string Instructions =
        "Drives a Minecraft Bedrock game run by BeDD. observe first: a world line and the UI of the screen in front " +
        "(later calls show only what changed). Put every step you already know into one act call. Use wait instead of " +
        "observing in a loop. Take a screenshot only when text cannot answer.";

    private sealed class RpcError(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancel)
    {
        for (;;)
        {
            string? line = await input.ReadLineAsync(cancel).ConfigureAwait(false);
            if (line is null)
                return;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            JsonObject? reply;
            try
            {
                reply = JsonNode.Parse(line) is JsonObject message
                    ? await HandleAsync(message, cancel).ConfigureAwait(false)
                    : ErrorReply(null, -32600, "a message is one JSON-RPC object");
            }
            catch (JsonException e)
            {
                reply = ErrorReply(null, -32700, "parse error: " + e.Message);
            }
            if (reply is null)
                continue;
            await output.WriteLineAsync(reply.ToJsonString()).ConfigureAwait(false);
            await output.FlushAsync(cancel).ConfigureAwait(false);
        }
    }

    // The reply to one message, or null (a notification, or a response from the client).
    public async Task<JsonObject?> HandleAsync(JsonObject message, CancellationToken cancel)
    {
        var id = message["id"]?.DeepClone();
        bool notification = !message.ContainsKey("id");
        if ((string?)message["method"] is not { } method)
            return null;
        var args = message["params"] as JsonObject ?? new JsonObject();
        try
        {
            JsonNode? result = method switch
            {
                "initialize" => Initialize(args),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = AgentTools.Definitions() },
                "tools/call" => await CallToolAsync(args, cancel).ConfigureAwait(false),
                _ when method.StartsWith("notifications/", StringComparison.Ordinal) => null,
                _ => throw new RpcError(-32601, "method not found: " + method),
            };
            if (notification)
                return null;
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result ?? new JsonObject() };
        }
        catch (RpcError e)
        {
            return notification ? null : ErrorReply(id, e.Code, e.Message);
        }
    }

    private static JsonObject Initialize(JsonObject args)
    {
        string asked = (string?)args["protocolVersion"] ?? LatestProtocol;
        return new JsonObject
        {
            ["protocolVersion"] = Protocols.Contains(asked) ? asked : LatestProtocol,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "bedd", ["version"] = BuildInfo.Version },
            ["instructions"] = Instructions,
        };
    }

    private async Task<JsonObject> CallToolAsync(JsonObject args, CancellationToken cancel)
    {
        if ((string?)args["name"] is not { } name)
            throw new RpcError(-32602, "tools/call needs a tool name");
        if (name is not ("game" or "observe" or "act" or "wait"))
            throw new RpcError(-32602, $"no tool '{name}' (game, observe, act, wait)");
        var arguments = args["arguments"] as JsonObject ?? new JsonObject();
        ToolResult result;
        try
        {
            result = await AgentTools.CallAsync(session, name, arguments, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await log.WriteLineAsync($"bedd mcp: {name} failed: {e}").ConfigureAwait(false);
            result = ToolResult.Text($"{name} failed: {e.Message}", isError: true);
        }
        return new JsonObject { ["content"] = result.Content, ["isError"] = result.IsError };
    }

    private static JsonObject ErrorReply(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };
}
