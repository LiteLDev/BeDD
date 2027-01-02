using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Agent;

// What a tool call answers: MCP content blocks (text, and an image for a screenshot).
internal sealed record ToolResult(JsonArray Content, bool IsError)
{
    public static ToolResult Text(string text, bool isError = false) =>
        new(new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Clip(text) }), isError);

    // One tool result stays small: a long view is cut with a note on how to look closer.
    public const int MaxText = 4000;

    public static string Clip(string text) =>
        text.Length <= MaxText
            ? text
            : text[..MaxText] + $"\n... {text.Length - MaxText} more characters cut: narrow it with observe find/ref or fields";
}

// The four tools BeDD.exe agent mcp offers an agent, built on the game's WebSocket ops:
//   game     list the running games, select one
//   observe  a world line and the UI of the screen in front (the whole view once, then only what
//            changed), or a screenshot as an image
//   act      several steps in one call (one `steps` request), then what changed
//   wait     until the game is in a state (one `wait` request), instead of observing in a loop
// Replies are short text: an agent pays for every character it reads.
internal static class AgentTools
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(75);
    private static readonly string[] WorldFields = ["inLevel", "topScreen", "player.eye", "player.rot", "player.slot", "player.heldItem", "player.target", "tick"];

    public static JsonArray Definitions() => new(
        Tool("game",
            "List the running BeDD games, or select the one the other tools drive. The only running game is selected by itself.",
            new JsonObject
            {
                ["select"] = new JsonObject { ["type"] = "string", ["description"] = "pid, instance or label of the game to drive" },
            }),
        Tool("observe",
            "Look at the selected game: a world line and the UI of the screen in front, the whole view the first time, then only " +
            "what changed since your last look (+ new, - gone, ~ changed). A line ending [eN] can be clicked by that ref. " +
            "Take a screenshot only when the text cannot answer: it costs far more.",
            new JsonObject
            {
                ["world"] = new JsonObject { ["type"] = "boolean", ["description"] = "the world line (default true)" },
                ["fields"] = new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "world fields to report as JSON instead of the line, e.g. [\"player.eye\", \"player.target\"]",
                },
                ["ui"] = new JsonObject { ["type"] = "boolean", ["description"] = "the UI (default true)" },
                ["full"] = new JsonObject { ["type"] = "boolean", ["description"] = "the whole UI view instead of the changes" },
                ["find"] = new JsonObject { ["type"] = "string", ["description"] = "only the UI lines containing this text" },
                ["ref"] = new JsonObject { ["type"] = "string", ["description"] = "one control and what is inside it" },
                ["screenshot"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "also a picture of the game (JPEG, 640 px wide)",
                },
                ["region"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "screenshot: only this part, as fractions {rx, ry, rw, rh}",
                },
            }),
        Tool("act",
            "Do several things in the selected game in one call, in order, stopping at the first that fails; then see what " +
            "changed (observe:false skips that). Send every step you already know in one call. Steps: {\"click\":\"Play\"} or " +
            "{\"click\":{\"ref\":\"e3\"}}; {\"type\":{\"text\":\"abc\",\"into\":\"field text or ref\",\"submit\":true}}; " +
            "{\"key\":\"ESCAPE\"}; {\"scroll\":{\"into\":\"list text\",\"notches\":3}}; {\"move\":{\"forward\":1,\"left\":0," +
            "\"sprint\":true,\"jump\":false,\"distance\":5}} (or \"ticks\":20, or \"to\":{\"x\":0,\"z\":0}); " +
            "{\"look\":{\"yaw\":90,\"pitch\":0}}; {\"slot\":0}; {\"dig\":{\"x\":1,\"y\":64,\"z\":2}} (or true: the block in the " +
            "crosshair); {\"attack\":true}; {\"use\":true}; {\"action\":\"inventory\"} (drop, dropAll, perspective, pause, swing); " +
            "{\"command\":\"/time set day\"}; {\"wait\":{...as the wait tool}}; or a raw BeDD request {\"op\":...}.",
            new JsonObject
            {
                ["steps"] = new JsonObject
                {
                    ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 64,
                    ["items"] = new JsonObject { ["type"] = "object" },
                },
                ["observe"] = new JsonObject { ["type"] = "boolean", ["description"] = "see what changed afterwards (default true)" },
                ["delayMs"] = new JsonObject { ["type"] = "integer", ["description"] = "pause between steps (0-2000)" },
            },
            required: ["steps"]),
        Tool("wait",
            "Wait until the selected game is in a state, instead of observing in a loop: every condition given holds at once. " +
            "Replies as soon as they do, or fails after timeoutMs (default 5000, at most 60000).",
            new JsonObject
            {
                ["screen"] = new JsonObject { ["type"] = "string", ["description"] = "the screen in front, as observe names it" },
                ["text"] = new JsonObject { ["type"] = "string", ["description"] = "this text shows on the screen in front" },
                ["gone"] = new JsonObject { ["type"] = "string", ["description"] = "this text no longer shows" },
                ["inLevel"] = new JsonObject { ["type"] = "boolean", ["description"] = "in a world, or not" },
                ["ticks"] = new JsonObject { ["type"] = "integer", ["description"] = "this many game ticks from now" },
                ["ms"] = new JsonObject { ["type"] = "integer", ["description"] = "at least this long" },
                ["timeoutMs"] = new JsonObject { ["type"] = "integer" },
            }));

    private static JsonObject Tool(string name, string description, JsonObject properties, string[]? required = null)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required is not null)
            schema["required"] = new JsonArray(required.Select(r => (JsonNode?)r).ToArray());
        return new JsonObject { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };
    }

    public static async Task<ToolResult> CallAsync(AgentSession s, string name, JsonObject args, CancellationToken cancel)
    {
        try
        {
            return name switch
            {
                "game" => await GameAsync(s, args, cancel).ConfigureAwait(false),
                "observe" => await ObserveAsync(s, args, cancel).ConfigureAwait(false),
                "act" => await ActAsync(s, args, cancel).ConfigureAwait(false),
                "wait" => await WaitAsync(s, args, cancel).ConfigureAwait(false),
                _ => throw new AgentError($"no tool '{name}' (game, observe, act, wait)"),
            };
        }
        catch (AgentError e)
        {
            return ToolResult.Text(e.Message, isError: true);
        }
        catch (GameClientException e)
        {
            return ToolResult.Text($"the game did not answer ({e.Code}): {e.Message}", isError: true);
        }
    }

    // ---- game ------------------------------------------------------------------------------------

    private static async Task<ToolResult> GameAsync(AgentSession s, JsonObject args, CancellationToken cancel)
    {
        string? select = args["select"] switch
        {
            JsonValue v when v.TryGetValue(out string? str) => str,
            JsonValue v when v.TryGetValue(out long n) => n.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(select))
        {
            var endpoint = s.Find(select.Trim());
            await s.SelectAsync(endpoint, cancel).ConfigureAwait(false);
            return ToolResult.Text($"selected {AgentSession.Describe(endpoint)} ({s.Platform}" +
                (s.Features.Count > 0 ? "; " + string.Join(", ", s.Features.Order(StringComparer.Ordinal)) : "") + ")");
        }
        var all = s.List();
        if (all.Count == 0)
            return ToolResult.Text(AgentSession.Listing(all));
        var sb = new StringBuilder("games:");
        foreach (var e in all)
            sb.Append('\n').Append(s.Selected is { } sel && sel.Pid == e.Pid && sel.Url == e.Url ? "* " : "  ").Append(AgentSession.Describe(e));
        return ToolResult.Text(sb.ToString());
    }

    // ---- observe ---------------------------------------------------------------------------------

    private static async Task<ToolResult> ObserveAsync(AgentSession s, JsonObject args, CancellationToken cancel)
    {
        await s.EnsureAsync(cancel).ConfigureAwait(false);
        var conn = await s.ObserveAsync(cancel).ConfigureAwait(false);
        var text = new List<string>();
        if (Bool(args, "world", true))
        {
            var req = new JsonObject { ["op"] = "world" };
            if (args["fields"] is JsonArray fields)
            {
                req["fields"] = fields.DeepClone();
                var w = await conn.CallAsync(req, ReadTimeout, cancel).ConfigureAwait(false);
                w.Remove("id");
                text.Add("world: " + w.ToJsonString());
            }
            else
            {
                text.Add(FormatWorld(await conn.CallAsync(req, ReadTimeout, cancel).ConfigureAwait(false)));
            }
        }
        if (Bool(args, "ui", true))
            text.Add(await ReadUiAsync(s, conn, args, cancel).ConfigureAwait(false));

        var content = new JsonArray();
        if (Bool(args, "screenshot", false))
        {
            var req = new JsonObject { ["op"] = "screenshot", ["format"] = "jpeg", ["quality"] = 70, ["maxWidth"] = 640 };
            if (args["region"] is JsonObject region)
                req["region"] = region.DeepClone();
            var shot = await conn.CallAsync(req, ReadTimeout, cancel).ConfigureAwait(false);
            if (GameClient.IsOk(shot) && (string?)shot["data"] is { Length: > 0 } data)
            {
                string format = (string?)shot["format"] ?? "jpeg";
                text.Add($"screenshot: {(int?)shot["width"]}x{(int?)shot["height"]} {format}");
                content.Add((JsonNode)new JsonObject { ["type"] = "image", ["data"] = data, ["mimeType"] = format == "png" ? "image/png" : "image/jpeg" });
            }
            else
            {
                text.Add("screenshot: " + Failure(shot));
            }
        }
        content.Insert(0, new JsonObject { ["type"] = "text", ["text"] = ToolResult.Clip(string.Join('\n', text)) });
        return new ToolResult(content, false);
    }

    private static async Task<string> ReadUiAsync(AgentSession s, GameClient conn, JsonObject args, CancellationToken cancel)
    {
        string? find = (string?)args["find"];
        string? reference = (string?)args["ref"];
        bool full = Bool(args, "full", false);
        if (s.Android)
        {
            var req = new JsonObject { ["op"] = "ui" };
            if (find is not null)
                req["query"] = find;
            var reply = await conn.CallAsync(req, ReadTimeout, cancel).ConfigureAwait(false);
            if (!GameClient.IsOk(reply))
                return "ui: " + Failure(reply);
            var lines = UiLines.FromNodes(reply);
            if (find is not null)
                return "ui:\n" + UiLines.Join(lines);
            return Remember(s, lines, full);
        }
        var read = new JsonObject { ["op"] = "ui" };
        if (find is not null)
            read["find"] = find;
        else if (reference is not null)
            read["ref"] = reference;
        else if (s.Features.Contains("uiSince"))
            read["since"] = full || s.LastRevision is null ? "r0" : s.LastRevision;
        var ui = await conn.CallAsync(read, ReadTimeout, cancel).ConfigureAwait(false);
        if (!GameClient.IsOk(ui))
            return "ui: " + Failure(ui);
        if (find is not null || reference is not null)
            return "ui:\n" + ((string?)ui["view"] ?? "").TrimEnd('\n');
        return FormatUi(s, ui, full);
    }

    // A `ui` read or action reply (Windows) as text, keeping its revision as the next baseline.
    private static string FormatUi(AgentSession s, JsonObject ui, bool full)
    {
        string screen = (string?)ui["screen"] ?? "";
        if ((string?)ui["revision"] is { Length: > 0 } rev)
            s.LastRevision = rev;
        if (ui["full"] is JsonValue f && f.TryGetValue(out bool isFull) && !isFull)
        {
            if (ui["changed"] is JsonValue c && c.TryGetValue(out bool changed) && !changed)
                return $"ui: no change on {screen}".TrimEnd();
            return $"ui: changes on {screen} since your last look:\n{((string?)ui["diff"] ?? "").TrimEnd('\n')}";
        }
        var lines = UiLines.Split((string?)ui["view"]);
        if (!s.Features.Contains("uiSince"))
            return Remember(s, lines, full);
        s.LastUiLines = lines;
        return "ui:\n" + UiLines.Join(lines);
    }

    // The client-side diff for targets without `since`: the changes from the last view this session saw.
    private static string Remember(AgentSession s, List<string> lines, bool full)
    {
        var last = s.LastUiLines;
        s.LastUiLines = lines;
        if (full || last is null)
            return "ui:\n" + UiLines.Join(lines);
        var diff = UiLines.Diff(last, lines);
        return diff.Count == 0 ? "ui: no change" : "ui: changes since your last look:\n" + UiLines.Join(diff);
    }

    internal static string FormatWorld(JsonObject w)
    {
        if (!GameClient.IsOk(w))
            return "world: " + Failure(w);
        string screen = (string?)w["topScreen"] ?? "?";
        if (w["player"] is not JsonObject p)
            return $"world: not in a world, screen {screen}";
        var sb = new StringBuilder("world: screen ").Append(screen);
        if (p["eye"] is JsonObject eye)
            sb.Append(", eye ").Append(Num(eye["x"])).Append(' ').Append(Num(eye["y"])).Append(' ').Append(Num(eye["z"]));
        if (p["rot"] is JsonObject rot)
            sb.Append(", yaw ").Append(Num(rot["yaw"], "0")).Append(" pitch ").Append(Num(rot["pitch"], "0"));
        if (p["slot"] is JsonValue slot)
            sb.Append(", slot ").Append(slot.ToJsonString());
        if (p.ContainsKey("heldItem"))
            sb.Append(p["heldItem"] is JsonObject item ? $", holding {(string?)item["name"]} x{(int?)item["count"]}" : ", holding nothing");
        if (p.ContainsKey("target"))
        {
            sb.Append(p["target"] switch
            {
                JsonObject t when (string?)t["type"] == "block" => $", target block {(int?)t["x"]} {(int?)t["y"]} {(int?)t["z"]} ({(string?)t["face"]})",
                JsonObject t when (string?)t["type"] == "entity" => $", target {(string?)t["entityType"] ?? "entity"} #{t["runtimeId"]?.ToJsonString()}",
                _ => ", target nothing",
            });
        }
        if (w["tick"] is JsonValue tick)
            sb.Append(", tick ").Append(tick.ToJsonString());
        return sb.ToString();
    }

    // ---- act -------------------------------------------------------------------------------------

    private static async Task<ToolResult> ActAsync(AgentSession s, JsonObject args, CancellationToken cancel)
    {
        if (args["steps"] is not JsonArray steps || steps.Count == 0)
            throw new AgentError("act needs steps, e.g. [{\"click\":\"Play\"}]");
        await s.EnsureAsync(cancel).ConfigureAwait(false);
        var requests = new List<(JsonObject Request, string Label)>();
        for (int i = 0; i < steps.Count; i++)
            foreach (var r in Compile(s, steps[i], i))
                requests.Add((r, Label(steps[i])));
        if (requests.Count > 64)
            throw new AgentError("at most 64 steps in one act");
        bool observe = Bool(args, "observe", true);
        var conn = await s.ControlAsync(cancel).ConfigureAwait(false);

        if (!s.Features.Contains("steps"))
            return await ActOneByOneAsync(s, conn, requests, observe, cancel).ConfigureAwait(false);

        var batch = new JsonObject
        {
            ["op"] = "steps",
            ["steps"] = new JsonArray(requests.Select(r => (JsonNode?)r.Request.DeepClone()).ToArray()),
        };
        if (args["delayMs"] is JsonValue d && d.TryGetValue(out int delay))
            batch["delayMs"] = delay;
        if (observe)
        {
            var spec = new JsonObject();
            spec["world"] = s.Features.Contains("worldFields")
                ? new JsonObject { ["fields"] = new JsonArray(WorldFields.Select(f => (JsonNode?)f).ToArray()) }
                : new JsonObject();
            spec["ui"] = s.Android || !s.Features.Contains("uiSince") ? new JsonObject() : new JsonObject { ["since"] = s.LastRevision ?? "r0" };
            batch["observe"] = spec;
        }
        var reply = await conn.CallAsync(batch, BatchTimeout, cancel).ConfigureAwait(false);
        var results = reply["results"] as JsonArray ?? [];
        var text = new List<string> { Summary(reply, requests.Count, results, requests) };
        if (reply["observation"] is JsonObject seen)
        {
            if (seen["world"] is JsonObject w)
            {
                w["ok"] = !w.ContainsKey("code");
                text.Add(FormatWorld(w));
            }
            if (seen["ui"] is JsonObject ui)
            {
                ui["ok"] = !ui.ContainsKey("code");
                text.Add(!GameClient.IsOk(ui) ? "ui: " + Failure(ui)
                    : s.Android ? Remember(s, UiLines.FromNodes(ui), false)
                    : FormatUi(s, ui, false));
            }
        }
        return ToolResult.Text(string.Join('\n', text), isError: !GameClient.IsOk(reply));
    }

    // A game without the `steps` op: the requests one by one, stopping at the first that fails.
    private static async Task<ToolResult> ActOneByOneAsync(AgentSession s, GameClient conn, List<(JsonObject Request, string Label)> requests,
        bool observe, CancellationToken cancel)
    {
        var results = new JsonArray();
        var started = System.Diagnostics.Stopwatch.StartNew();
        JsonObject summary = new() { ["ok"] = true };
        for (int i = 0; i < requests.Count; i++)
        {
            var r = await conn.CallAsync((JsonObject)requests[i].Request.DeepClone(), BatchTimeout, cancel).ConfigureAwait(false);
            r.Remove("id");
            results.Add((JsonNode)r);
            if (!GameClient.IsOk(r))
            {
                summary = new JsonObject
                {
                    ["ok"] = false,
                    ["code"] = (string?)r["code"] ?? "failed",
                    ["error"] = $"step {i} ({(string?)requests[i].Request["op"]}) failed: {GameClient.Error(r)}",
                    ["failedStep"] = i,
                };
                break;
            }
        }
        summary["executed"] = results.Count;
        summary["ms"] = started.ElapsedMilliseconds;
        var text = new List<string> { Summary(summary, requests.Count, results, requests) };
        if (observe)
        {
            var reads = await s.ObserveAsync(cancel).ConfigureAwait(false);
            text.Add(FormatWorld(await reads.CallAsync(new JsonObject { ["op"] = "world" }, ReadTimeout, cancel).ConfigureAwait(false)));
            text.Add(await ReadUiAsync(s, reads, new JsonObject(), cancel).ConfigureAwait(false));
        }
        return ToolResult.Text(string.Join('\n', text), isError: !GameClient.IsOk(summary));
    }

    private static string Summary(JsonObject reply, int total, JsonArray results, List<(JsonObject Request, string Label)> requests)
    {
        var sb = new StringBuilder();
        int executed = (int?)reply["executed"] ?? results.Count;
        if (GameClient.IsOk(reply))
        {
            sb.Append(CultureInfo.InvariantCulture, $"ok: {executed}/{total} steps");
        }
        else
        {
            int at = (int?)reply["failedStep"] ?? executed - 1;
            string label = at >= 0 && at < requests.Count ? requests[at].Label : "?";
            sb.Append(CultureInfo.InvariantCulture, $"failed at step {at + 1} of {total} ({label}): {(string?)reply["code"] ?? "failed"}: {StripStep(GameClient.Error(reply))}");
            if (at >= 0 && at < results.Count && results[at]?["candidates"] is JsonArray cands)
                foreach (var c in cands)
                    sb.Append("\n  candidate: ").Append((string?)c);
        }
        if (reply["ms"] is JsonValue ms)
            sb.Append(" (").Append(ms.ToJsonString()).Append(" ms)");
        for (int i = 0; i < results.Count && i < requests.Count; i++)
        {
            if (results[i] is not JsonObject r || !GameClient.IsOk(r))
                continue;
            string? note = StepNote(r);
            if (note is not null)
                sb.Append('\n').Append(CultureInfo.InvariantCulture, $"  {i + 1}. {requests[i].Label}: {note}");
        }
        return sb.ToString();
    }

    // "step 2 (ui) failed: x" -> "x": the summary already names the step.
    private static string StripStep(string error)
    {
        int colon = error.IndexOf(" failed: ", StringComparison.Ordinal);
        return error.StartsWith("step ", StringComparison.Ordinal) && colon > 0 ? error[(colon + 9)..] : error;
    }

    // What a step's reply tells beyond "ok", or null.
    private static string? StepNote(JsonObject r)
    {
        var parts = new List<string>();
        if ((string?)r["outcome"] is { } outcome)
            parts.Add(outcome + ((string?)r["screen"] is { Length: > 0 } screen ? " on " + screen : ""));
        if (r["broken"] is JsonValue b && b.TryGetValue(out bool broken) && broken)
            parts.Add($"broken in {r["ticks"]?.ToJsonString()} ticks");
        if (r["reached"] is JsonValue re && re.TryGetValue(out bool reached))
            parts.Add((reached ? "reached" : "stopped") + $", moved {r["moved"]?.ToJsonString()} in {r["ticks"]?.ToJsonString()} ticks");
        if (r["waitedMs"] is JsonValue w)
            parts.Add($"after {w.ToJsonString()} ms" + ((string?)r["line"] is { Length: > 0 } line ? ": " + line : ""));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static string Label(JsonNode? step) => step switch
    {
        JsonObject o when o.ContainsKey("op") => (string?)o["op"] ?? "op",
        JsonObject o when o.Count == 1 => o.First().Key + (o.First().Value is JsonValue v ? " " + v.ToJsonString() : ""),
        _ => "step",
    };

    // One step of the act vocabulary as the BeDD requests it stands for (usually one).
    internal static List<JsonObject> Compile(AgentSession s, JsonNode? node, int index)
    {
        AgentError Bad(string why) => new($"step {index + 1}: {why}; nothing ran");
        if (node is not JsonObject step)
            throw Bad("a step is an object such as {\"click\": \"Play\"}");
        if (step.ContainsKey("op"))
        {
            var raw = (JsonObject)step.DeepClone();
            raw.Remove("id");
            return [raw];
        }
        if (step.Count != 1)
            throw Bad("a step has one key: click, type, key, scroll, move, look, slot, dig, attack, use, action, command, wait, mouse, text");
        var (verb, value) = step.First();
        switch (verb)
        {
            case "click":
                return [UiTarget(new JsonObject { ["op"] = "ui", ["action"] = "click" }, value, Bad)];
            case "scroll":
            {
                if (value is not JsonObject o)
                    throw Bad("scroll is {\"into\": \"list text\" or ref, \"notches\": 3}");
                var req = UiTarget(new JsonObject { ["op"] = "ui", ["action"] = "scroll" }, o["into"] ?? o["ref"] ?? o["text"], Bad);
                if (o["notches"] is JsonValue n)
                    req["notches"] = n.DeepClone();
                return [req];
            }
            case "type":
            {
                if (value is JsonValue tv && tv.TryGetValue(out string? plain))
                    return [new JsonObject { ["op"] = "text", ["text"] = plain }];
                if (value is not JsonObject o || (string?)o["text"] is not { } text)
                    throw Bad("type is {\"text\": \"...\", \"into\": \"field text or ref\", \"submit\": true}");
                bool submit = o["submit"] is JsonValue sv && sv.TryGetValue(out bool sb) && sb;
                if (o["into"] is { } into)
                {
                    var req = UiTarget(new JsonObject { ["op"] = "ui", ["action"] = "setText", ["text"] = text }, into, Bad);
                    if (submit)
                        req["submit"] = true;
                    return [req];
                }
                var typed = new List<JsonObject> { new() { ["op"] = "text", ["text"] = text } };
                if (submit)
                    typed.Add(new JsonObject { ["op"] = "key", ["key"] = "ENTER" });
                return typed;
            }
            case "key":
                if (value is JsonValue kv && kv.TryGetValue(out string? key))
                    return [new JsonObject { ["op"] = "key", ["key"] = key }];
                if (value is JsonObject ko)
                {
                    var req = (JsonObject)ko.DeepClone();
                    req["op"] = "key";
                    return [req];
                }
                throw Bad("key is \"ESCAPE\" or {\"key\": \"W\", \"action\": \"down\"}");
            case "move":
                return [Move(s, value, Bad)];
            case "look":
                if (value is not JsonObject lo || lo["yaw"] is null || lo["pitch"] is null)
                    throw Bad("look is {\"yaw\": 90, \"pitch\": 0} (degrees; yaw 0 = south/+Z, pitch -90 = up)");
                return [new JsonObject { ["op"] = "look", ["yaw"] = lo["yaw"]!.DeepClone(), ["pitch"] = lo["pitch"]!.DeepClone() }];
            case "slot":
                if (value is not JsonValue slv || !slv.TryGetValue(out int slot) || slot < 0 || slot > 8)
                    throw Bad("slot is 0..8");
                return [new JsonObject { ["op"] = "slot", ["slot"] = slot }];
            case "dig":
            {
                if (!s.Features.Contains("dig"))
                    throw Bad("this game's BeDD mod has no dig: update it (BeDD.exe mod install)");
                var req = new JsonObject { ["op"] = "dig" };
                if (value is JsonObject bo)
                {
                    if (bo["x"] is not null || bo["y"] is not null || bo["z"] is not null)
                        req["block"] = new JsonObject { ["x"] = bo["x"]?.DeepClone(), ["y"] = bo["y"]?.DeepClone(), ["z"] = bo["z"]?.DeepClone() };
                    if (bo["timeoutMs"] is { } t)
                        req["timeoutMs"] = t.DeepClone();
                }
                return [req];
            }
            case "attack":
            case "use":
            {
                var req = new JsonObject { ["op"] = "button", ["button"] = verb, ["action"] = "click" };
                if (value is JsonObject bo && bo["holdTicks"] is { } h)
                    req["holdTicks"] = h.DeepClone();
                return [req];
            }
            case "action":
                if (value is not JsonValue av || !av.TryGetValue(out string? action))
                    throw Bad("action is inventory, drop, dropAll, perspective, pause or swing");
                return [new JsonObject { ["op"] = "action", ["name"] = action }];
            case "command":
                if (value is not JsonValue cv || !cv.TryGetValue(out string? line) || string.IsNullOrWhiteSpace(line))
                    throw Bad("command is a chat command, e.g. \"/time set day\"");
                return [new JsonObject { ["op"] = "send", ["buf"] = CommandRequest(line.Trim()) }];
            case "wait":
            {
                if (value is not JsonObject wo)
                    throw Bad("wait is {\"screen\": ..., \"text\": ..., \"gone\": ..., \"inLevel\": ..., \"ticks\": ..., \"ms\": ...}");
                var req = new JsonObject { ["op"] = "wait", ["until"] = Until(wo, Bad) };
                if (wo["timeoutMs"] is { } t)
                    req["timeoutMs"] = t.DeepClone();
                return [req];
            }
            case "mouse":
            case "text":
            case "raw":
            {
                if (verb == "text" && value is JsonValue txt && txt.TryGetValue(out string? str))
                    return [new JsonObject { ["op"] = "text", ["text"] = str }];
                if (value is not JsonObject o)
                    throw Bad($"{verb} is an object with the fields of the {verb} request");
                var req = (JsonObject)o.DeepClone();
                req["op"] = verb;
                return [req];
            }
            default:
                throw Bad($"unknown step '{verb}'");
        }
    }

    // A `ui` action aimed at a ref ("e12", or {"ref"}) or at a control by its text ("Play", {"text", "role"}).
    private static JsonObject UiTarget(JsonObject req, JsonNode? target, Func<string, AgentError> bad)
    {
        switch (target)
        {
            case JsonValue v when v.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text):
                if (IsRef(text))
                    req["ref"] = text;
                else
                    req["find"] = text;
                return req;
            case JsonObject o:
                if ((string?)o["ref"] is { Length: > 0 } r)
                    req["ref"] = r;
                else if (((string?)o["text"] ?? (string?)o["find"]) is { Length: > 0 } f)
                    req["find"] = f;
                else
                    throw bad("name the control by \"text\" or \"ref\"");
                if ((string?)o["role"] is { Length: > 0 } role)
                    req["role"] = role;
                return req;
            default:
                throw bad("name the control by its text (\"Play\") or ref (\"e3\")");
        }
    }

    private static bool IsRef(string s) => s.Length >= 2 && s[0] == 'e' && s.Skip(1).All(char.IsAsciiDigit);

    private static JsonObject Move(AgentSession s, JsonNode? value, Func<string, AgentError> bad)
    {
        if (value is not JsonObject o)
            throw bad("move is {\"forward\": 1, \"left\": 0, \"distance\": 5} (or \"ticks\", or \"to\": {\"x\", \"z\"})");
        double forward = Number(o["forward"]), left = Number(o["left"]);
        var req = new JsonObject
        {
            ["op"] = "input",
            ["move"] = new JsonObject { ["x"] = Math.Clamp(left, -1, 1), ["z"] = Math.Clamp(forward, -1, 1) },
        };
        foreach (string flag in new[] { "jump", "sneak", "sprint" })
            if (o[flag] is JsonValue fv && fv.TryGetValue(out bool on))
                req[flag] = on;
        var until = new JsonObject();
        if (o["distance"] is JsonValue dist)
            until["distance"] = dist.DeepClone();
        if (o["ticks"] is JsonValue ticks)
            until["ticks"] = ticks.DeepClone();
        if (o["to"] is JsonObject to)
            until["position"] = to.DeepClone();
        if (until.Count == 0)
            until["ticks"] = 20;
        if (!s.Features.Contains("inputUntil"))
            throw bad("this game's BeDD mod cannot move until a distance, point or tick count: update it (BeDD.exe mod install)");
        req["until"] = until;
        if (o["timeoutMs"] is { } t)
            req["timeoutMs"] = t.DeepClone();
        return req;
    }

    // The wait tool's conditions as the `wait` op's until.
    internal static JsonObject Until(JsonObject args, Func<string, AgentError> bad)
    {
        var until = new JsonObject();
        if ((string?)args["screen"] is { Length: > 0 } screen)
            until["screen"] = screen;
        string? text = (string?)args["text"], gone = (string?)args["gone"];
        if (text is not null && gone is not null)
            throw bad("give text or gone, not both");
        if (!string.IsNullOrEmpty(text))
            until["ui"] = new JsonObject { ["find"] = text, ["present"] = true };
        if (!string.IsNullOrEmpty(gone))
            until["ui"] = new JsonObject { ["find"] = gone, ["present"] = false };
        foreach (string k in new[] { "inLevel", "ticks", "ms" })
            if (args[k] is JsonValue v)
                until[k] = v.DeepClone();
        if (until.Count == 0)
            throw bad("wait for something: screen, text, gone, inLevel, ticks or ms");
        return until;
    }

    // ---- wait ------------------------------------------------------------------------------------

    private static async Task<ToolResult> WaitAsync(AgentSession s, JsonObject args, CancellationToken cancel)
    {
        var until = Until(args, why => new AgentError(why));
        int timeoutMs = args["timeoutMs"] is JsonValue tv && tv.TryGetValue(out int t) ? Math.Clamp(t, 0, 60000) : 5000;
        await s.EnsureAsync(cancel).ConfigureAwait(false);
        var conn = await s.ObserveAsync(cancel).ConfigureAwait(false);
        if (!s.Features.Contains("wait"))
            return await WaitByPollingAsync(s, conn, until, timeoutMs, cancel).ConfigureAwait(false);
        var reply = await conn.CallAsync(new JsonObject { ["op"] = "wait", ["until"] = until, ["timeoutMs"] = timeoutMs },
            TimeSpan.FromMilliseconds(timeoutMs) + ReadTimeout, cancel).ConfigureAwait(false);
        if (GameClient.IsOk(reply))
            return ToolResult.Text($"ok after {reply["waitedMs"]?.ToJsonString()} ms" + Seen(reply));
        var last = reply["last"] as JsonObject;
        return ToolResult.Text(Failure(reply) + (last is not null ? "; last" + Seen(last) : ""), isError: true);
    }

    private static string Seen(JsonObject r)
    {
        var parts = new List<string>();
        if (((string?)r["screen"] ?? (string?)r["topScreen"]) is { Length: > 0 } screen)
            parts.Add("screen " + screen);
        if (r["inLevel"] is JsonValue il && il.TryGetValue(out bool inLevel))
            parts.Add(inLevel ? "in a world" : "not in a world");
        if ((string?)r["line"] is { Length: > 0 } line)
            parts.Add(line);
        return parts.Count == 0 ? "" : ": " + string.Join(", ", parts);
    }

    // A game without the `wait` op: read the world and the UI about every 200 ms.
    private static async Task<ToolResult> WaitByPollingAsync(AgentSession s, GameClient conn, JsonObject until, int timeoutMs, CancellationToken cancel)
    {
        if (until.ContainsKey("ticks"))
            throw new AgentError("this game's BeDD mod cannot wait for ticks: update it (BeDD.exe mod install)");
        var started = System.Diagnostics.Stopwatch.StartNew();
        int minMs = until["ms"] is JsonValue mv && mv.TryGetValue(out int m) ? m : 0;
        string lastScreen = "";
        for (;;)
        {
            bool ok = started.ElapsedMilliseconds >= minMs;
            if (ok && (until.ContainsKey("screen") || until.ContainsKey("inLevel")) && !s.Android)
            {
                var w = await conn.CallAsync(new JsonObject { ["op"] = "world" }, ReadTimeout, cancel).ConfigureAwait(false);
                lastScreen = (string?)w["topScreen"] ?? lastScreen;
                if (until["inLevel"] is JsonValue il && il.TryGetValue(out bool wantIn))
                    ok = (w["player"] is JsonObject) == wantIn;
                if (ok && (string?)until["screen"] is { } wantScreen)
                    ok = lastScreen == wantScreen;
            }
            if (ok && until["ui"] is JsonObject ui)
            {
                string find = (string?)ui["find"] ?? "";
                bool present = ui["present"] is JsonValue pv && pv.TryGetValue(out bool p) ? p : true;
                var read = s.Android ? new JsonObject { ["op"] = "ui", ["query"] = find } : new JsonObject { ["op"] = "ui", ["find"] = find, ["maxNodes"] = 5 };
                var r = await conn.CallAsync(read, ReadTimeout, cancel).ConfigureAwait(false);
                bool found = s.Android ? r["nodes"] is JsonArray { Count: > 0 } : !((string?)r["view"] ?? "").Contains("(no match)", StringComparison.Ordinal);
                ok = GameClient.IsOk(r) && found == present;
            }
            if (ok)
                return ToolResult.Text($"ok after {started.ElapsedMilliseconds} ms" + (lastScreen.Length > 0 ? ": screen " + lastScreen : ""));
            if (started.ElapsedMilliseconds >= timeoutMs)
                return ToolResult.Text($"timeout: not there within {timeoutMs} ms" + (lastScreen.Length > 0 ? "; last: screen " + lastScreen : ""), isError: true);
            await Task.Delay(200, cancel).ConfigureAwait(false);
        }
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static string Failure(JsonObject reply) =>
        ((string?)reply["code"] is { Length: > 0 } code ? code + ": " : "") + (GameClient.Error(reply) is { Length: > 0 } e ? e : "failed");

    private static bool Bool(JsonObject args, string name, bool fallback) =>
        args[name] is JsonValue v && v.TryGetValue(out bool b) ? b : fallback;

    private static double Number(JsonNode? n)
    {
        if (n is not JsonValue v)
            return 0;
        if (v.TryGetValue(out double d))
            return d;
        if (v.TryGetValue(out long l))
            return l;
        return v.TryGetValue(out int i) ? i : 0;
    }

    private static string Num(JsonNode? n, string format = "0.##") =>
        n is JsonValue v && v.TryGetValue(out double d) ? d.ToString(format, CultureInfo.InvariantCulture) : n?.ToJsonString() ?? "?";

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
