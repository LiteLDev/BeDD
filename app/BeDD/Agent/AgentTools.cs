using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Agent;

internal sealed record ToolResult(JsonArray Content, bool IsError, JsonObject Data)
{
    public JsonObject ForProtocol(string version)
    {
        var result = new JsonObject { ["content"] = Content, ["isError"] = IsError };
        if (version != "2024-11-05")
            result["structuredContent"] = Data;
        return result;
    }

    public static ToolResult Text(string text, bool isError = false, JsonObject? data = null)
    {
        data ??= new JsonObject();
        data["ok"] = !isError;
        if (isError && !data.ContainsKey("error"))
            data["error"] = Clip(text);
        return new(new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Clip(text) }), isError, data);
    }

    public const int MaxText = 4000;

    public static string Clip(string text) =>
        text.Length <= MaxText
            ? text
            : text[..MaxText] + $"\n... {text.Length - MaxText} more characters cut: narrow it with observe find/ref or fields";
}

internal static class AgentTools
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(75);
    private const int MaxImageBytes = 2 << 20;

    // Build the published schemas and validate against the same closed set of rules.
    private static JsonArray Strings(params IEnumerable<string> names) => new(names.Select(n => (JsonNode?)n).ToArray());
    private static JsonObject Str() => new() { ["type"] = "string", ["pattern"] = @"\S" };
    private static JsonObject Flag() => new() { ["type"] = "boolean" };
    private static JsonObject Yes() => new() { ["type"] = "boolean", ["const"] = true };
    private static JsonObject Int(int min, int max) => new() { ["type"] = "integer", ["minimum"] = min, ["maximum"] = max };
    private static JsonObject Num(double min = -30000000, double max = 30000000) =>
        new() { ["type"] = "number", ["minimum"] = min, ["maximum"] = max };
    private static JsonObject Positive(double max = 30000000) => new() { ["type"] = "number", ["exclusiveMinimum"] = 0, ["maximum"] = max };
    private static JsonObject EnumOf(params string[] values) => new() { ["type"] = "string", ["enum"] = Strings(values) };
    private static JsonObject Either(params JsonNode[] options) => new() { ["oneOf"] = new JsonArray(options) };
    private static JsonObject Required(params string[] names) => new() { ["required"] = Strings(names) };
    private static JsonObject Obj(JsonObject properties, params string[] required)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
        if (required.Length > 0)
            schema["required"] = Strings(required);
        return schema;
    }

    private static JsonObject WaitSchema()
    {
        var schema = Obj(new JsonObject
        {
            ["screen"] = Str(), ["text"] = Str(), ["gone"] = Str(), ["inLevel"] = Flag(), ["ticks"] = Int(0, int.MaxValue),
            ["ms"] = Int(0, 60000), ["timeoutMs"] = Int(0, 60000),
        });
        schema["anyOf"] = new JsonArray(Required("screen"), Required("text"), Required("gone"), Required("inLevel"), Required("ticks"), Required("ms"));
        schema["not"] = Required("text", "gone");
        return schema;
    }

    private static JsonObject ObserveSchema()
    {
        var schema = Obj(new JsonObject
        {
            ["world"] = Flag(), ["ui"] = Flag(), ["full"] = Flag(), ["find"] = Str(), ["role"] = Str(), ["ref"] = Str(),
            ["maxNodes"] = Int(1, 50000), ["screenshot"] = Flag(),
            ["fields"] = new JsonObject { ["type"] = "array", ["items"] = Str(), ["minItems"] = 1, ["maxItems"] = 64,
                ["description"] = "Nested world paths, e.g. player.rot, player.heldItem, player.target. Requires worldFields." },
            ["region"] = Obj(new JsonObject { ["rx"] = Num(0, 1), ["ry"] = Num(0, 1), ["rw"] = Positive(1), ["rh"] = Positive(1) }, "rx", "ry", "rw", "rh"),
        });
        schema["not"] = Required("find", "ref");
        return schema;
    }

    private static JsonObject StepSchema()
    {
        static JsonObject Step(string name, JsonObject value) => Obj(new JsonObject { [name] = value }, name);
        static JsonObject Target() => Either(Str(), Step("ref", Str()),
            Obj(new JsonObject { ["text"] = Str(), ["role"] = Str() }, "text"), Obj(new JsonObject { ["find"] = Str(), ["role"] = Str() }, "find"));
        static JsonObject Button() => Either(Yes(), Step("holdTicks", Int(1, 1200)));
        static JsonObject Pointer(bool raw)
        {
            var p = new JsonObject { ["action"] = EnumOf("move", "down", "up", "click", "wheel"), ["button"] = EnumOf("left", "right", "middle"),
                ["notches"] = Int(-100, 100), ["holdMs"] = Int(50, 60000) };
            if (raw)
                p["steps"] = Int(1, 1000);
            else
            {
                p["rx"] = Num(0, 1);
                p["ry"] = Num(0, 1);
                p["ref"] = Str();
            }
            p[raw ? "dx" : "x"] = Int(-65535, 65535);
            p[raw ? "dy" : "y"] = Int(-65535, 65535);
            return Obj(p);
        }
        var scroll = Obj(new JsonObject { ["into"] = Target(), ["ref"] = Str(), ["text"] = Str(), ["notches"] = Int(-100, 100) });
        scroll["oneOf"] = new JsonArray(Required("into"), Required("ref"), Required("text"));
        var move = Obj(new JsonObject
        {
            ["forward"] = Num(-1, 1), ["left"] = Num(-1, 1), ["jump"] = Flag(), ["sneak"] = Flag(), ["sprint"] = Flag(),
            ["distance"] = Positive(), ["ticks"] = Int(1, int.MaxValue), ["timeoutMs"] = Int(1, 60000),
            ["to"] = Obj(new JsonObject { ["x"] = Num(), ["z"] = Num(), ["within"] = Positive() }, "x", "z"),
        });
        move["minProperties"] = 1;
        var dig = Obj(new JsonObject { ["x"] = Int(-30000000, 30000000), ["y"] = Int(-32768, 32767), ["z"] = Int(-30000000, 30000000),
            ["timeoutMs"] = Int(100, 60000) }, "x", "y", "z");
        var key = Obj(new JsonObject { ["key"] = Str(), ["action"] = EnumOf("press", "down", "up"), ["holdMs"] = Int(0, 60000) }, "key");
        var text = Obj(new JsonObject { ["text"] = Str(), ["delayMs"] = Int(0, 2000) }, "text");
        var look = Obj(new JsonObject { ["yaw"] = Num(), ["pitch"] = Num(-90, 90) }, "yaw", "pitch");
        var variants = new JsonArray(Step("click", Target()), Step("scroll", scroll), Step("key", Either(Str(), key)),
            Step("type", Either(Str(), Obj(new JsonObject { ["text"] = Str(), ["into"] = Target(), ["submit"] = Flag() }, "text"))),
            Step("text", Either(Str(), text)), Step("move", move), Step("look", look), Step("slot", Int(0, 8)),
            Step("dig", Either(Yes(), dig, Step("timeoutMs", Int(100, 60000)))), Step("attack", Button()), Step("use", Button()),
            Step("action", EnumOf("inventory", "drop", "dropAll", "perspective", "pause", "swing")),
            Step("command", Str()), Step("wait", WaitSchema()), Step("mouse", Pointer(false)), Step("raw", Pointer(true)));
        // Only allow explicit op forms whose complete request can be checked before dispatch.
        foreach (var (op, shape) in new[] { ("key", key), ("text", text), ("look", look), ("mouse", Pointer(false)),
            ("raw", Pointer(true)), ("slot", Step("slot", Int(0, 8))) })
        {
            var alias = shape.DeepClone().AsObject();
            alias["properties"]!["op"] = EnumOf(op);
            alias["required"] ??= new JsonArray();
            alias["required"]!.AsArray().Add((JsonNode)"op");
            variants.Add((JsonNode)alias);
        }
        return new JsonObject { ["type"] = "object", ["oneOf"] = variants };
    }

    private static readonly Dictionary<string, JsonObject> Schemas = new()
    {
        ["game"] = Obj(new JsonObject { ["select"] = Either(Str(), Int(1, int.MaxValue)) }),
        ["observe"] = ObserveSchema(),
        ["act"] = Obj(new JsonObject
        {
            ["steps"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 64, ["items"] = StepSchema() },
            ["observe"] = Flag(), ["delayMs"] = Int(0, 2000),
        }, "steps"),
        ["wait"] = WaitSchema(),
    };

    public static JsonArray Definitions(string version)
    {
        JsonObject Tool(string name, string title, string description)
        {
            var tool = new JsonObject { ["name"] = name, ["description"] = description, ["inputSchema"] = Schemas[name].DeepClone() };
            if (version != "2024-11-05")
            {
                tool["title"] = title;
                tool["annotations"] = new JsonObject { ["readOnlyHint"] = name is "observe" or "wait", ["destructiveHint"] = name == "act",
                    ["idempotentHint"] = name != "act", ["openWorldHint"] = name != "game" };
            }
            return tool;
        }
        return new JsonArray(
            Tool("game", "List or select games", "List local games or select one by PID, instance or label. A single game is selected automatically."),
            Tool("observe", "Observe game", "World and UI default on. UI shows changes after the first view; use full to refresh, find/role or ref to narrow (exact node on Android). Optional compact screenshot with fractional region. heldItem/target need worldTarget on Windows; Android uses hasHeldItem/worldTarget respectively."),
            Tool("act", "Run game actions", "Validate all steps, run in order until failure, then observe unless observe:false. Click by text or ref; type.into replaces on Windows, clicks and types on Android. move needs inputUntil (to.within radius defaults to 0.5); dig needs dig. Both accept timeoutMs. Check actionOk and executed before retrying."),
            Tool("wait", "Wait for game state", "Require all conditions at once. ticks is relative. timeoutMs defaults to 5000. Use text or gone, never both."));
    }

    private static bool Matches(JsonNode? value, JsonNode rule)
    {
        if (value is null || rule["not"] is { } excluded && Matches(value, excluded) ||
            rule["anyOf"] is JsonArray any && !any.Any(option => Matches(value, option!)) ||
            rule["oneOf"] is JsonArray one && one.Count(option => Matches(value, option!)) != 1)
            return false;
        if (rule["required"] is JsonArray keys && (value is not JsonObject o || keys.Any(k => !o.ContainsKey((string)k!))))
            return false;
        switch ((string?)rule["type"])
        {
            case "object":
                return value is JsonObject obj && obj.Count >= ((int?)rule["minProperties"] ?? 0) &&
                    (rule["properties"] is not JsonObject props || obj.All(p => props[p.Key] is { } r && Matches(p.Value, r)));
            case "array":
                return value is JsonArray a && a.Count >= (int)rule["minItems"]! && a.Count <= (int)rule["maxItems"]! && a.All(v => Matches(v, rule["items"]!));
            case "boolean":
                return value is JsonValue b && b.TryGetValue(out bool flag) && (rule["const"] is null || flag);
            case "string":
                return value is JsonValue s && s.TryGetValue(out string? str) && !string.IsNullOrWhiteSpace(str) &&
                    (rule["enum"] is not JsonArray names || names.Any(n => (string?)n == str));
            case "integer":
                return value is JsonValue i && i.TryGetValue(out int number) && number >= (int)rule["minimum"]! && number <= (int)rule["maximum"]!;
            case "number":
                return value is JsonValue n && n.TryGetValue(out double d) && double.IsFinite(d) && d <= (double)rule["maximum"]! &&
                    (rule["exclusiveMinimum"] is null ? d >= (double)rule["minimum"]! : d > 0);
            default: return true;
        }
    }

    public static async Task<ToolResult> CallAsync(AgentSession s, string name, JsonObject args, CancellationToken cancel)
    {
        try
        {
            if (!Matches(args, Schemas[name]))
            {
                if (name == "act" && args["steps"] is JsonArray { Count: <= 64 } steps)
                    for (int i = 0; i < steps.Count; i++)
                        if (!Matches(steps[i], Schemas[name]["properties"]!["steps"]!["items"]!))
                            throw new AgentError($"step {i + 1}: invalid step or arguments; nothing ran");
                throw new AgentError($"invalid {name} arguments; check the input schema");
            }
            return name switch
            {
                "game" => await GameAsync(s, args, cancel).ConfigureAwait(false),
                "observe" => await ObserveAsync(s, args, cancel).ConfigureAwait(false),
                "act" => await ActAsync(s, args, cancel).ConfigureAwait(false),
                "wait" => await WaitAsync(s, args, cancel).ConfigureAwait(false),
                _ => throw new AgentError("unknown tool"),
            };
        }
        catch (AgentError e)
        {
            return ToolResult.Text(Safe(e.Message), true, name == "act" ?
                new JsonObject { ["actionOk"] = false, ["executed"] = 0, ["completed"] = 0 } : null);
        }
        catch (GameClientException e) { return ToolResult.Text($"the game did not answer ({e.Code})", true); }
    }

    private static async Task<ToolResult> GameAsync(AgentSession s, JsonObject args, CancellationToken cancel)
    {
        if (args["select"] is { } select)
        {
            var endpoint = s.Find(select.ToString().Trim());
            await s.SelectAsync(endpoint, cancel).ConfigureAwait(false);
            return ToolResult.Text($"selected {AgentSession.Describe(endpoint)} ({s.Platform}" +
                (s.Features.Count > 0 ? "; " + string.Join(", ", s.Features.Order(StringComparer.Ordinal)) : "") + ")",
                data: new JsonObject { ["pid"] = endpoint.Pid, ["platform"] = s.Platform, ["features"] = Strings(s.Features.Order(StringComparer.Ordinal)) });
        }
        var all = s.List();
        var sb = new StringBuilder(all.Count == 0 ? AgentSession.Listing(all) : "games:");
        foreach (var e in all)
            sb.Append('\n').Append(s.Selected is { } sel && sel.Pid == e.Pid && sel.Url == e.Url ? "* " : "  ").Append(AgentSession.Describe(e));
        return ToolResult.Text(sb.ToString(), data: new JsonObject { ["games"] = Strings(all.Select(AgentSession.Describe)), ["selectedPid"] = s.Selected?.Pid });
    }

    private static async Task<ToolResult> ObserveAsync(AgentSession s, JsonObject args, CancellationToken cancel)
    {
        bool world = (bool?)args["world"] ?? true, ui = (bool?)args["ui"] ?? true, shot = (bool?)args["screenshot"] ?? false;
        if (!world && !ui && !shot || !world && args.ContainsKey("fields") || !shot && args.ContainsKey("region") ||
            !ui && new[] { "role", "find", "ref", "maxNodes", "full" }.Any(args.ContainsKey))
            throw new AgentError("enable each requested observation (world, ui or screenshot)");
        if (args["region"] is JsonObject r && ((double)r["rx"]! + (double)r["rw"]! > 1 || (double)r["ry"]! + (double)r["rh"]! > 1))
            throw new AgentError("screenshot region must fit inside the game");
        await s.EnsureAsync(cancel).ConfigureAwait(false);
        if (args["fields"] is JsonArray fields)
        {
            Require(s, "worldFields");
            foreach (var field in fields)
            {
                string path = (string)field!;
                if (path.Length > 256 || path.Count(c => c == '.') >= 16 || path.Split('.').Any(string.IsNullOrWhiteSpace))
                    throw new AgentError("invalid world field path");
                if (path.StartsWith("player.", StringComparison.Ordinal))
                    path = path[7..];
                switch (path.Split('.')[0])
                {
                    case "target": Require(s, "worldTarget"); break;
                    case "heldItem": Require(s, s.Android ? "hasHeldItem" : "worldTarget"); break;
                }
            }
        }
        return await ReadAsync(s, args, cancel).ConfigureAwait(false);
    }

    // Keep the reply limited to requested paths even when an older peer returns extra fields.
    private static JsonObject Project(JsonObject world, JsonArray paths)
    {
        var result = new JsonObject();
        foreach (var field in paths)
        {
            var keys = ((string)field!).Split('.');
            var source = world;
            var target = result;
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                if (!source.TryGetPropertyValue(key, out var node))
                    throw new AgentError($"missing requested field {field}");
                if (node is null || i == keys.Length - 1)
                {
                    target[key] = node?.DeepClone();
                    break;
                }
                if (node is not JsonObject nextObj)
                    throw new AgentError($"missing requested field {field}");
                source = nextObj;
                if (target[key] is not JsonObject nextTarget)
                {
                    nextTarget = new JsonObject();
                    target[key] = nextTarget;
                }
                target = nextTarget;
            }
        }
        return result;
    }

    private static JsonObject UiOptions(AgentSession s, JsonObject args)
    {
        var read = new JsonObject();
        if (args["find"] is { } find)
            read[s.Android ? "query" : "find"] = find.DeepClone();
        else if (!s.Android && args["ref"] is { } reference)
            read["ref"] = reference.DeepClone();
        else if (!s.Android && !args.ContainsKey("role") && s.Features.Contains("uiSince"))
            read["since"] = (bool?)args["full"] == true ? "r0" : s.LastRevision ?? "r0";
        if (!s.Android && args["maxNodes"] is { } max)
            read["maxNodes"] = max.DeepClone();
        return read;
    }

    // A batch removes the envelope of each observation, including ok. Missing observations
    // are errors even when every action completed. Never reissue a batch to recover a read.
    private static async Task<ToolResult> ReadAsync(AgentSession s, JsonObject args, CancellationToken cancel,
        ToolResult? action = null, JsonObject? batch = null)
    {
        var data = action?.Data ?? new JsonObject();
        var text = new List<string>();
        var failures = new List<string>();
        if (action is not null)
            text.Add((string)action.Content[0]!["text"]!);
        GameClient? conn = null;
        JsonObject? image = null;
        List<string>? baseline = null;
        string? revision = null;
        async Task Read(string op, JsonObject options, Action<JsonObject> accept)
        {
            try
            {
                JsonObject reply;
                if (batch is not null)
                {
                    if (batch["observation"] is not JsonObject seen || seen[op] is not JsonObject nested)
                        throw new AgentError("missing observation");
                    reply = nested;
                    if (!reply.ContainsKey("ok"))
                        reply["ok"] = !reply.ContainsKey("code") && !reply.ContainsKey("error");
                }
                else
                {
                    // Android refs are scoped to the connection that read the view.
                    conn ??= await (s.Android ? s.ControlAsync(cancel) : s.ObserveAsync(cancel)).ConfigureAwait(false);
                    options["op"] = op;
                    reply = await conn.CallAsync(options, ReadTimeout, cancel).ConfigureAwait(false);
                }
                if (!GameClient.IsOk(reply) || reply["code"] is not null || reply["error"] is not null)
                    throw new AgentError(Failure(reply));
                reply.Remove("id");
                reply.Remove("ok");
                accept(reply);
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancel.IsCancellationRequested)
            {
                string reason = e switch
                {
                    AgentError => Safe(e.Message), GameClientException ex => ex.Code,
                    OperationCanceledException => "timeout", _ => "invalid reply",
                };
                failures.Add($"{op}: {reason}");
                text.Add(failures[^1]);
            }
        }

        if ((bool?)args["world"] != false)
        {
            var options = new JsonObject();
            if (args["fields"] is { } fields)
                options["fields"] = fields.DeepClone();
            await Read("world", options, w =>
            {
                if (w.Count == 0)
                    throw new AgentError("empty world reply");
                foreach (string key in new[] { "heldItem", "target" })
                {
                    if (s.Features.Contains(s.Android && key == "heldItem" ? "hasHeldItem" : "worldTarget"))
                        continue;
                    w.Remove(key);
                    (w["player"] as JsonObject)?.Remove(key);
                }
                if (args["fields"] is JsonArray paths)
                {
                    w = Project(w, paths);
                    data["fields"] = paths.DeepClone();
                    text.Add("world: " + w.ToJsonString());
                }
                else
                {
                    NormalizeWorld(w);
                    text.Add(FormatWorld(w));
                }
                data["world"] = w.DeepClone();
            }).ConfigureAwait(false);
        }
        if ((bool?)args["ui"] != false)
        {
            await Read("ui", UiOptions(s, args), ui =>
            {
                bool filtered = args["find"] != null || args["ref"] != null || args["role"] != null;
                bool truncated = (bool?)ui["truncated"] == true;
                string view;
                List<string>? lines = null;
                if (!s.Android && (bool?)ui["full"] == false)
                {
                    string screen = (string?)ui["screen"] ?? "";
                    view = (bool?)ui["changed"] == false ? $"ui: no change on {screen}".TrimEnd() :
                        $"ui: changes on {screen} since your last look:\n" + ((string?)ui["diff"] ?? throw new AgentError("missing diff")).TrimEnd('\n');
                }
                else
                {
                    if (s.Android)
                    {
                        if (ui["nodes"] is not JsonArray nodes || nodes.Any(n => n is not JsonObject))
                            throw new AgentError("missing or invalid nodes");
                        if ((string?)args["ref"] is { } reference)
                            ui["nodes"] = new JsonArray(nodes.Where(n => (string?)n!["ref"] == reference).Select(n => n!.DeepClone()).ToArray());
                        lines = UiLines.FromNodes(ui);
                    }
                    else
                        lines = UiLines.Split((string?)ui["view"] ?? throw new AgentError("missing view"));
                    if ((string?)args["role"] is { } role)
                        lines.RemoveAll(l => !l.StartsWith("screen ", StringComparison.Ordinal) &&
                            !l.TrimStart().StartsWith("- " + role + " ", StringComparison.OrdinalIgnoreCase));
                    if (s.Android && (int?)args["maxNodes"] is int max && lines.Count > max + 1)
                    {
                        lines.RemoveRange(max + 1, lines.Count - max - 1);
                        truncated = true;
                    }
                    if (!filtered && !truncated && (bool?)args["full"] != true && (s.Android || !s.Features.Contains("uiSince")) && s.LastUiLines is { } last)
                    {
                        var diff = UiLines.Diff(last, lines);
                        view = diff.Count == 0 ? "ui: no change" : "ui: changes since your last look:\n" + UiLines.Join(diff);
                    }
                    else
                        view = "ui:\n" + UiLines.Join(lines);
                }
                text.Add(view);
                data["ui"] = new JsonObject { ["revision"] = ui["revision"]?.DeepClone(), ["truncated"] = truncated, ["view"] = ToolResult.Clip(view) };
                if (!filtered && !truncated)
                {
                    revision = s.Android ? null : (string?)ui["revision"];
                    baseline = lines;
                }
            }).ConfigureAwait(false);
        }
        if ((bool?)args["screenshot"] == true)
        {
            var options = new JsonObject { ["format"] = "jpeg", ["compact"] = true, ["quality"] = 70, ["maxWidth"] = 640 };
            if (args["region"] is { } region)
                options["region"] = region.DeepClone();
            await Read("screenshot", options, shot =>
            {
                if ((string?)shot["format"] is not ("jpeg" or "png") || (string?)shot["data"] is not { Length: > 0 } encoded ||
                    encoded.Length > (MaxImageBytes + 2) / 3 * 4 ||
                    (int?)shot["width"] is not (> 0 and <= 16384) || (int?)shot["height"] is not (> 0 and <= 16384))
                    throw new AgentError("missing, oversized or invalid image");
                string format = (string)shot["format"]!;
                var bytes = new byte[Math.Min(MaxImageBytes, encoded.Length / 4 * 3)];
                if (!Convert.TryFromBase64String(encoded, bytes, out int length) ||
                    !(format == "jpeg" ? bytes.AsSpan(0, length) is [255, 216, .., 255, 217] : bytes.AsSpan(0, length) is [137, 80, 78, 71, 13, 10, 26, 10, ..]))
                    throw new AgentError("invalid image data");
                text.Add($"screenshot: {(int?)shot["width"]}x{(int?)shot["height"]} {format}");
                image = new JsonObject { ["type"] = "image", ["data"] = encoded, ["mimeType"] = "image/" + format };
                data["screenshot"] = new JsonObject { ["format"] = format, ["width"] = (int?)shot["width"], ["height"] = (int?)shot["height"] };
            }).ConfigureAwait(false);
        }
        if (failures.Count > 0)
        {
            data["observationErrors"] = Strings(failures);
            if (action?.IsError != true)
                data["error"] = string.Join("; ", failures);
            if (action is { IsError: false })
                text.Insert(0, "Actions completed; observation failed. Do not repeat the actions.");
        }
        string message = string.Join('\n', text);
        if (data["ui"] is JsonObject meta)
        {
            if (message.Length > ToolResult.MaxText || (bool?)meta["truncated"] == true)
            {
                meta["truncated"] = true;
                message += "\nUI truncated: retry with full:true, maxNodes, find or ref.";
            }
            else if (revision is not null || baseline is not null)
            {
                s.LastRevision = revision;
                s.LastUiLines = baseline;
            }
        }
        var result = ToolResult.Text(message, failures.Count > 0 || action?.IsError == true, data);
        if (image is not null)
            result.Content.Add((JsonNode)image);
        return result;
    }

    private static bool? InLevel(JsonObject w) => (bool?)w["inLevel"] ??
        ((bool?)w["inGame"] is bool live ? live && (bool?)w["localPlayer"] != false : w.ContainsKey("player") ? w["player"] is JsonObject : null);

    private static void NormalizeWorld(JsonObject w)
    {
        w["topScreen"] ??= w["screen"]?.DeepClone();
        w["inLevel"] ??= InLevel(w);
        w["tick"] ??= (w["levelTick"] ?? w["ticks"])?.DeepClone();
        if (w["topScreen"] is null && w["inLevel"] is null && w["tick"] is null)
            throw new AgentError("missing world state");
        if ((bool?)w["inLevel"] != true)
            return;
        w["player"] ??= new JsonObject();
        var player = w["player"]!.AsObject();
        if (w["pos"] is JsonArray { Count: >= 3 } pos)
        {
            player["pos"] = new JsonObject { ["x"] = pos[0]?.DeepClone(), ["y"] = pos[1]?.DeepClone(), ["z"] = pos[2]?.DeepClone() };
            player.Remove("eye"); // The proxy aliases the native position as eye.
        }
        if (w["rot"] is JsonArray { Count: >= 2 } rot)
            player["rot"] = new JsonObject { ["pitch"] = rot[0]?.DeepClone(), ["yaw"] = rot[1]?.DeepClone() };
        foreach (string k in new[] { "slot", "heldItem", "target" })
            if (!player.ContainsKey(k) && w.TryGetPropertyValue(k, out var field))
                player[k] = field?.DeepClone();
        if (player["target"] is JsonObject t && (string?)t["type"] == "none")
            player["target"] = null;
    }

    private static string FormatWorld(JsonObject w)
    {
        static string Number(JsonNode? n, string format = "0.##") =>
            n is JsonValue v && v.TryGetValue(out double d) ? d.ToString(format, CultureInfo.InvariantCulture) : n?.ToJsonString() ?? "?";
        string screen = (string?)w["topScreen"] ?? "?";
        if ((bool?)w["inLevel"] == false)
            return $"world: not in a world, screen {screen}";
        var p = w["player"] as JsonObject ?? new JsonObject();
        var sb = new StringBuilder("world: screen ").Append(screen);
        foreach (string key in new[] { "pos", "eye" })
            if (p[key] is JsonObject point)
                sb.Append($", {key} {Number(point["x"])} {Number(point["y"])} {Number(point["z"])}");
        if (p["rot"] is JsonObject rot)
            sb.Append(", yaw ").Append(Number(rot["yaw"], "0")).Append(" pitch ").Append(Number(rot["pitch"], "0"));
        if (p["slot"] is JsonValue slot)
            sb.Append(", slot ").Append(slot.ToJsonString());
        if (p.ContainsKey("heldItem"))
            sb.Append(p["heldItem"] is JsonObject item ? $", holding {(string?)item["name"]} x{(int?)item["count"]}" : ", holding nothing");
        if (p.ContainsKey("target"))
            sb.Append(p["target"] switch
            {
                JsonObject t when (string?)t["type"] == "block" => $", target block {t["x"]} {t["y"]} {t["z"]} ({t["face"]})",
                JsonObject t when (string?)t["type"] == "entity" => $", target {(string?)t["entityType"] ?? "entity"} #{t["runtimeId"] ?? t["entityId"]}",
                _ => ", target nothing",
            });
        if (w["dimension"] is JsonValue dimension)
            sb.Append(", dimension ").Append(dimension);
        if (w["tick"] is JsonValue tick)
            sb.Append(", tick ").Append(tick.ToJsonString());
        return sb.ToString();
    }

    private static void Require(AgentSession s, string feature)
    {
        if (!s.Features.Contains(feature))
            throw new AgentError($"unsupported: the selected game does not advertise {feature}");
    }

    private static bool IsRef(string text)
    {
        int start = text.StartsWith("json-", StringComparison.Ordinal) ? 5 : text.StartsWith("ore-", StringComparison.Ordinal) ? 4 :
            text[0] is 'e' or 'n' ? 1 : -1;
        return start > 0 && text.Length > start && !text.AsSpan(start).ContainsAnyExceptInRange('0', '9');
    }

    private static JsonObject UiTarget(AgentSession s, string action, JsonNode target, string? input = null)
    {
        var req = new JsonObject { ["op"] = "ui", ["action"] = action };
        if (input is not null)
            req["text"] = input;
        if (target is JsonObject o)
        {
            if (o["ref"] is { } r)
                req["ref"] = r.DeepClone();
            else
            {
                req["find"] = (o["text"] ?? o["find"])!.DeepClone();
                if (o["role"] is { } role)
                    req["role"] = role.DeepClone();
            }
        }
        else
            req[IsRef(target.GetValue<string>()) ? "ref" : "find"] = target.DeepClone();
        if (s.Android && req.ContainsKey("find"))
            Require(s, "uiFind");
        return req;
    }

    private static JsonObject Move(JsonObject o)
    {
        var req = new JsonObject
        {
            ["op"] = "input",
            ["move"] = new JsonObject { ["x"] = (double?)o["left"] ?? 0, ["z"] = (double?)o["forward"] ?? 0 },
        };
        foreach (string k in new[] { "jump", "sneak", "sprint", "timeoutMs" })
            if (o[k] is { } value)
                req[k] = value.DeepClone();
        var until = new JsonObject();
        foreach (string k in new[] { "distance", "ticks", "to" })
            if (o[k] is { } condition)
                until[k == "to" ? "position" : k] = condition.DeepClone();
        if (until.Count == 0)
            until["ticks"] = 20;
        req["until"] = until;
        return req;
    }

    private static List<JsonObject> Compile(AgentSession s, JsonObject step)
    {
        if (step.ContainsKey("op"))
            return [step.DeepClone().AsObject()];
        var (verb, value) = step.First();
        var o = value as JsonObject;
        switch (verb)
        {
            case "click": return [UiTarget(s, "click", value!)];
            case "scroll":
            {
                var req = UiTarget(s, "scroll", o!["into"] ?? o);
                if (o["notches"] is { } n)
                    req["notches"] = n.DeepClone();
                return [req];
            }
            case "type":
            {
                string text = (string)(o?["text"] ?? value)!;
                bool submit = (bool?)o?["submit"] == true;
                var typed = new List<JsonObject>();
                if (o?["into"] is { } into)
                {
                    if (!s.Android)
                    {
                        var req = UiTarget(s, "setText", into, text);
                        if (submit)
                            req["submit"] = true;
                        return [req];
                    }
                    typed.Add(UiTarget(s, "click", into));
                }
                typed.Add(new JsonObject { ["op"] = "text", ["text"] = text });
                if (submit)
                    typed.Add(new JsonObject { ["op"] = "key", ["key"] = "ENTER" });
                return typed;
            }
            case "move": return [Move(o!)];
            case "dig":
            {
                var req = new JsonObject { ["op"] = "dig" };
                if (o?["x"] is not null)
                    req["block"] = new JsonObject { ["x"] = o["x"]!.DeepClone(), ["y"] = o["y"]!.DeepClone(), ["z"] = o["z"]!.DeepClone() };
                if (o?["timeoutMs"] is { } t)
                    req["timeoutMs"] = t.DeepClone();
                return [req];
            }
            case "attack" or "use":
            {
                var req = new JsonObject { ["op"] = "button", ["button"] = verb, ["action"] = "click" };
                if (o?["holdTicks"] is { } hold)
                    req["holdTicks"] = hold.DeepClone();
                return [req];
            }
            case "action": return [new JsonObject { ["op"] = "action", ["name"] = value!.DeepClone() }];
            case "command": return [new JsonObject { ["op"] = "send", ["buf"] = CommandRequest(((string)value!).Trim()) }];
            case "wait": return [WaitRequest(o!)];
            case "key" or "slot" or "text" or "look" or "mouse" or "raw":
            {
                var req = new JsonObject { ["op"] = verb };
                foreach (var (key, field) in o ?? step)
                    req[key] = field!.DeepClone();
                return [req];
            }
            default: throw new AgentError("unknown step");
        }
    }

    private static void CheckRequest(AgentSession s, JsonObject req)
    {
        string op = (string)req["op"]!;
        string? feature = op switch
        {
            "input" => "inputUntil", "dig" => "dig",
            "slot" or "look" or "action" or "button" or "send" when s.Android => "can" + char.ToUpperInvariant(op[0]) + op[1..],
            _ => null,
        };
        if (feature is not null)
            Require(s, feature);
        if (s.Android && req["until"] is JsonObject until && op == "wait" &&
            (until.ContainsKey("inLevel") || until.ContainsKey("ticks") || !s.Features.Contains("wait") && until.ContainsKey("screen")))
            Require(s, "canWorld");
        if (op == "key")
        {
            string key = ((string)req["key"]!).ToUpperInvariant();
            bool known = s.Android ? AndroidProxyServer.TryMapKeyNameToAndroidKeyCode(key, out _) :
                key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]) || key is "ESC" or "ESCAPE" or "ENTER" or "RETURN" or "BACK" or "BACKSPACE" or
                "TAB" or "SPACE" or "SHIFT" or "LSHIFT" or "RSHIFT" or "CTRL" or "CONTROL" or "LCTRL" or "RCTRL" or "ALT" or "LEFT" or "UP" or
                "RIGHT" or "DOWN" or "HOME" or "END" or "PGUP" or "PGDN" or "INSERT" or "DELETE" or "DEL" or "SLASH" or "/" or "GRAVE" or
                "MINUS" or "EQUALS" || key.StartsWith('F') && int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int f) && f is >= 1 and <= 24;
            if (!known)
                throw new AgentError("unsupported key");
        }
        if ((int?)req["notches"] == 0)
            throw new AgentError("notches must be nonzero");
        if (op == "mouse" && (req.ContainsKey("x") != req.ContainsKey("y") || req.ContainsKey("rx") != req.ContainsKey("ry") ||
            new[] { "ref", "x", "rx" }.Count(req.ContainsKey) > 1))
            throw new AgentError("choose one mouse target: x/y, rx/ry or ref");
        if (s.Android && op == "mouse" && ((string?)req["button"] is not (null or "left") ||
            (string?)req["action"] is not ("wheel" or "up") && !new[] { "ref", "x", "rx" }.Any(req.ContainsKey)))
            throw new AgentError("Android mouse input requires a target and supports the left button only");
        if (s.Android && op == "raw" && ((string?)req["action"] is not (null or "move") || req.ContainsKey("button") || req.ContainsKey("notches")))
            throw new AgentError("Android raw input supports motion only");
    }

    private sealed record Request(JsonObject Body, string Label);

    private static async Task<ToolResult> ActAsync(AgentSession s, JsonObject args, CancellationToken cancel)
    {
        await s.EnsureAsync(cancel).ConfigureAwait(false);
        var requests = new List<Request>();
        var steps = args["steps"]!.AsArray();
        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i]!.AsObject();
            var (verb, value) = step.First();
            string label = (string?)step["op"] ?? verb + (verb == "click" && value is JsonValue ? " " + value.ToJsonString() : "");
            try
            {
                foreach (var req in Compile(s, step))
                {
                    CheckRequest(s, req);
                    requests.Add(new Request(req, label));
                }
            }
            catch (AgentError e) { throw new AgentError($"step {i + 1}: {e.Message}; nothing ran"); }
        }
        if (requests.Count > 64)
            throw new AgentError("at most 64 expanded steps in one act; nothing ran");
        bool observe = (bool?)args["observe"] ?? true;
        int delay = (int?)args["delayMs"] ?? 0;
        var conn = await s.ControlAsync(cancel).ConfigureAwait(false);
        if (!s.Features.Contains("steps") || !s.Features.Contains("wait") && requests.Any(r => (string?)r.Body["op"] == "wait"))
            return await ActOneByOneAsync(s, conn, requests, delay, observe, cancel).ConfigureAwait(false);

        var batch = new JsonObject { ["op"] = "steps", ["steps"] = new JsonArray(requests.Select(r => (JsonNode)r.Body).ToArray()), ["delayMs"] = delay };
        if (observe)
            batch["observe"] = new JsonObject { ["world"] = new JsonObject(), ["ui"] = UiOptions(s, new JsonObject()) };
        JsonObject reply;
        try { reply = await conn.CallAsync(batch, BatchTimeout, cancel).ConfigureAwait(false); }
        catch (GameClientException) { return UnknownOutcome(0); }
        var action = Summary(reply, requests);
        return observe ? await ReadAsync(s, new JsonObject(), cancel, action, reply).ConfigureAwait(false) : action;
    }

    private static ToolResult UnknownOutcome(int confirmed) => ToolResult.Text(
        $"{confirmed} steps confirmed; remaining action outcome unknown. Observe before retrying.", true,
        new JsonObject { ["actionOk"] = null, ["confirmed"] = confirmed });

    private static async Task<ToolResult> ActOneByOneAsync(AgentSession s, GameClient conn, List<Request> requests,
        int delay, bool observe, CancellationToken cancel)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        var started = Stopwatch.StartNew();
        var results = new JsonArray();
        var reply = new JsonObject { ["ok"] = true, ["results"] = results };
        try
        {
            foreach (var step in requests)
            {
                if (results.Count > 0 && delay > 0)
                    await Task.Delay(delay, budget.Token).ConfigureAwait(false);
                var req = step.Body;
                int remaining = 60000 - (int)started.ElapsedMilliseconds;
                if (remaining <= 0)
                    return UnknownOutcome(results.Count);
                if ((string?)req["op"] is "input" or "dig" or "wait")
                    req["timeoutMs"] = Math.Min(remaining, (int?)req["timeoutMs"] ?? 10000);
                var r = (string?)req["op"] == "wait" && !s.Features.Contains("wait")
                    ? await PollAsync(s, await s.ObserveAsync(budget.Token).ConfigureAwait(false), req, budget.Token).ConfigureAwait(false)
                    : await conn.CallAsync(req, TimeSpan.FromMilliseconds(remaining), budget.Token).ConfigureAwait(false);
                results.Add((JsonNode)r);
                if (!GameClient.IsOk(r))
                {
                    reply["ok"] = false;
                    reply["failedStep"] = results.Count - 1;
                    reply["code"] = r["code"]?.DeepClone();
                    reply["error"] = GameClient.Error(r);
                    break;
                }
            }
        }
        catch (Exception e) when (!cancel.IsCancellationRequested && e is OperationCanceledException or GameClientException or AgentError)
        {
            return UnknownOutcome(results.Count);
        }
        reply["ms"] = started.ElapsedMilliseconds;
        var action = Summary(reply, requests);
        if (!observe)
            return action;
        try { return await ReadAsync(s, new JsonObject(), budget.Token, action).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            action.Data["observationErrors"] = Strings("timeout");
            return ToolResult.Text((string?)action.Content[0]!["text"] + "\nObservation timed out.", true, action.Data);
        }
    }

    private static ToolResult Summary(JsonObject reply, List<Request> requests)
    {
        var results = reply["results"] as JsonArray ?? [];
        int executed = (int?)reply["executed"] ?? results.Count;
        int completed = results.TakeWhile(n => GameClient.IsOk(n as JsonObject)).Count();
        bool actionOk = completed == requests.Count && executed == requests.Count && results.Count == executed;
        bool ok = actionOk && GameClient.IsOk(reply);
        int at = (int?)reply["failedStep"] ?? completed;
        var data = new JsonObject { ["actionOk"] = actionOk, ["executed"] = executed, ["completed"] = completed, ["total"] = requests.Count };
        var sb = new StringBuilder();
        if (actionOk)
            sb.Append(CultureInfo.InvariantCulture, $"ok: {executed}/{requests.Count} steps");
        if (!ok)
        {
            var failure = GameClient.IsOk(reply) && at < results.Count && at >= 0 && results[at] is JsonObject failed ? failed : reply;
            string reason = Failure(failure);
            data["error"] = reason;
            if (actionOk)
                sb.Append("; batch failed after actions: ").Append(reason);
            else if (at >= 0 && at < requests.Count)
            {
                data["failedStep"] = at;
                sb.Append($"failed at step {at + 1} of {requests.Count} ({requests[at].Label}): {reason}");
                if (at < results.Count && results[at] is JsonObject r && r["candidates"] is JsonArray candidates)
                    foreach (var c in candidates.Take(5))
                        sb.Append("\n  candidate: ").Append(Safe(c is JsonObject n ? $"{n["role"]} {n["text"]} [{n["ref"]}]" : c?.ToString() ?? ""));
            }
            else
                return UnknownOutcome(completed);
        }
        if (reply["ms"] is JsonValue ms)
            sb.Append(" (").Append(ms.ToJsonString()).Append(" ms)");
        var outcomes = new JsonArray();
        for (int i = 0; i < completed && i < requests.Count; i++)
        {
            var r = results[i]!.AsObject();
            string? note = r switch
            {
                _ when r["outcome"] != null => r["outcome"] + (r["screen"] is { } screen ? " on " + screen : ""),
                _ when (bool?)r["broken"] == true => $"broken in {r["ticks"]} ticks",
                _ when r["reached"] != null => $"{((bool)r["reached"]! ? "reached" : "stopped")}, moved {r["moved"]} in {r["ticks"]} ticks",
                _ when r["waitedMs"] != null => $"after {r["waitedMs"]} ms",
                _ => null,
            };
            if (note is not null)
            {
                sb.Append($"\n  {i + 1}. {requests[i].Label}: {Safe(note)}");
                outcomes.Add((JsonNode)new JsonObject { ["step"] = i, ["outcome"] = Safe(note) });
            }
        }
        data["outcomes"] = outcomes;
        return ToolResult.Text(sb.ToString(), !ok, data);
    }

    private static JsonObject WaitRequest(JsonObject args)
    {
        var until = new JsonObject();
        if (args["screen"] is { } screen)
            until["screen"] = screen.DeepClone();
        if ((args["text"] ?? args["gone"]) is { } find)
            until["ui"] = new JsonObject { ["find"] = find.DeepClone(), ["present"] = args.ContainsKey("text") };
        foreach (string k in new[] { "inLevel", "ticks", "ms" })
            if (args[k] is { } v)
                until[k] = v.DeepClone();
        return new JsonObject { ["op"] = "wait", ["until"] = until, ["timeoutMs"] = (int?)args["timeoutMs"] ?? 5000 };
    }

    private static async Task<ToolResult> WaitAsync(AgentSession s, JsonObject args, CancellationToken cancel)
    {
        var req = WaitRequest(args);
        await s.EnsureAsync(cancel).ConfigureAwait(false);
        CheckRequest(s, req);
        var conn = await s.ObserveAsync(cancel).ConfigureAwait(false);
        var reply = s.Features.Contains("wait")
            ? await conn.CallAsync(req, TimeSpan.FromMilliseconds((int)req["timeoutMs"]!) + ReadTimeout, cancel).ConfigureAwait(false)
            : await PollAsync(s, conn, req, cancel).ConfigureAwait(false);
        bool ok = GameClient.IsOk(reply);
        var seen = reply["last"] as JsonObject ?? reply;
        var data = new JsonObject();
        var parts = new List<string>();
        if ((string?)(seen["screen"] ?? seen["topScreen"]) is { Length: > 0 } screen)
        {
            data["screen"] = screen;
            parts.Add("screen " + screen);
        }
        if (InLevel(seen) is bool live)
        {
            data["inLevel"] = live;
            parts.Add(live ? "in a world" : "not in a world");
        }
        if ((string?)seen["line"] is { Length: > 0 } line)
            parts.Add(Safe(line));
        data["waitedMs"] = reply["waitedMs"]?.DeepClone();
        string status = ok ? $"ok after {reply["waitedMs"]} ms" : Failure(reply);
        return ToolResult.Text(status + (parts.Count == 0 ? "" : (ok ? ": " : "; last: ") + string.Join(", ", parts)), !ok, data);
    }

    private static async Task<JsonObject> PollAsync(AgentSession s, GameClient conn, JsonObject request, CancellationToken cancel)
    {
        var until = request["until"]!.AsObject();
        int timeout = (int)request["timeoutMs"]!, minMs = (int?)until["ms"] ?? 0;
        var started = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeout);
        var last = new JsonObject();
        string? clock = null;
        ulong baseline = 0;
        try
        {
            for (;;)
            {
                bool ok = true;
                if (until.ContainsKey("screen") || until.ContainsKey("inLevel") || until.ContainsKey("ticks"))
                {
                    var w = await conn.CallAsync("world", ReadTimeout, deadline.Token).ConfigureAwait(false);
                    if (!GameClient.IsOk(w))
                        return w;
                    last["screen"] = (w["topScreen"] ?? w["screen"])?.DeepClone();
                    last["inLevel"] = InLevel(w);
                    if ((string?)until["screen"] is { } screen)
                        ok &= (string?)last["screen"] == screen;
                    if ((bool?)until["inLevel"] is bool live)
                        ok &= (bool?)last["inLevel"] == live;
                    if ((int?)until["ticks"] is int ticks)
                    {
                        string source = w["levelTick"] != null ? "levelTick" : w["ticks"] != null ? "ticks" : "tick";
                        if (w[source] is not JsonValue value || !value.TryGetValue(out ulong now))
                            return new JsonObject { ["ok"] = false, ["error"] = "missing tick counter" };
                        if (source != clock || now < baseline)
                            baseline = now;
                        clock = source;
                        ok &= now - baseline >= (ulong)ticks;
                    }
                }
                if (ok && until["ui"] is JsonObject ui)
                {
                    var read = new JsonObject { ["op"] = "ui", [s.Android ? "query" : "find"] = ui["find"]!.DeepClone() };
                    var r = await conn.CallAsync(read, ReadTimeout, deadline.Token).ConfigureAwait(false);
                    if (!GameClient.IsOk(r))
                        return r;
                    bool? found = s.Android ? (r["nodes"] is JsonArray nodes ? nodes.Count > 0 : null) :
                        (string?)r["view"] is { } view ? view.Length > 0 && !view.Contains("(no match)", StringComparison.Ordinal) : null;
                    ok = found == (bool)ui["present"]! && (found == true || (bool?)r["truncated"] != true);
                }
                long elapsed = started.ElapsedMilliseconds;
                if (ok && elapsed >= minMs && elapsed <= timeout)
                    return new JsonObject { ["ok"] = true, ["waitedMs"] = elapsed, ["last"] = last };
                if (elapsed >= timeout)
                    break;
                await Task.Delay((int)Math.Min(200, ok ? minMs - elapsed : timeout - elapsed), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
        return new JsonObject { ["ok"] = false, ["code"] = "timeout", ["error"] = $"not there within {timeout} ms", ["last"] = last };
    }

    private static string Safe(string text)
    {
        int end = text.AsSpan().IndexOfAny('\r', '\n', '\0');
        string line = text[..Math.Min(end < 0 ? text.Length : end, 512)].Trim();
        return line.Contains("Exception:", StringComparison.Ordinal) || line.StartsWith("at ", StringComparison.Ordinal) ? "request failed" : line;
    }

    private static string Failure(JsonObject reply)
    {
        string code = reply["code"] is JsonValue c && c.TryGetValue(out string? name) ? Safe(name) : "failed";
        string error = Safe(GameClient.Error(reply));
        int colon = error.IndexOf(" failed: ", StringComparison.Ordinal);
        if (error.StartsWith("step ", StringComparison.Ordinal) && colon > 0)
            error = error[(colon + 9)..];
        return error.Length == 0 ? code : $"{code}: {error}";
    }

    // The base64 of a serverbound command_request (id 77) as the game reads it in 1.26.5x/1.26.60:
    // command, origin {type "player", uuid, request_id "", player_entity_id int64 0}, internal
    // false, version "latest" (the layout tools/showcase/lib/bedd.mjs sends).
    internal static string CommandRequest(string line, byte[]? uuid = null)
    {
        string command = line.StartsWith('/') ? line : "/" + line;
        using var ms = new MemoryStream();
        Varint(ms, 77);
        Str(ms, command);
        Str(ms, "player");
        ms.Write(uuid ?? System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        Str(ms, "");
        ms.Write(new byte[8]); // player_entity_id
        ms.WriteByte(0);       // internal
        Str(ms, "latest");
        return Convert.ToBase64String(ms.ToArray());
    }

    private static void Varint(Stream s, uint v)
    {
        while (v >= 0x80)
        {
            s.WriteByte((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        s.WriteByte((byte)v);
    }

    private static void Str(Stream s, string text)
    {
        byte[] b = Encoding.UTF8.GetBytes(text);
        Varint(s, (uint)b.Length);
        s.Write(b);
    }
}
