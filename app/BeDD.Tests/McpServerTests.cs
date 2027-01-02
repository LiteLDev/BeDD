using System.Text.Json.Nodes;
using BeDD.Agent;
using BeDD.Core;

namespace BeDD.Tests;

public class McpServerTests
{
    // A game as the mod answers the ops the MCP tools send, recording every request.
    private sealed class FakeGame
    {
        public readonly List<JsonObject> Requests = [];
        public string[] Features = ["steps", "wait", "uiSince", "uiFind", "worldFields", "inputUntil", "dig"];
        public string Platform = "windows";
        public string View = "screen start_screen\n- button \"Play\" [e1]\n";
        public JsonObject? StepsReply;
        private readonly Dictionary<string, string> _revisions = [];
        private int _rev;

        public List<string> Ops()
        {
            lock (Requests)
                return Requests.Select(r => (string?)r["op"] ?? "").ToList();
        }

        public JsonObject Last(string op)
        {
            lock (Requests)
                return Requests.Last(r => (string?)r["op"] == op);
        }

        public JsonObject? Handle(JsonObject req)
        {
            lock (Requests)
                Requests.Add((JsonObject)req.DeepClone());
            return (string?)req["op"] switch
            {
                "ping" => new JsonObject
                {
                    ["ok"] = true, ["protocol"] = 2, ["kind"] = "client", ["platform"] = Platform,
                    ["features"] = new JsonArray(Features.Select(f => (JsonNode?)f).ToArray()),
                },
                "world" => World(),
                "ui" when req.ContainsKey("action") => new JsonObject { ["ok"] = true, ["outcome"] = "changed", ["screen"] = "/play/all" },
                "ui" => Ui(req),
                "key" or "text" or "input" or "slot" => new JsonObject { ["ok"] = true },
                "screenshot" => new JsonObject { ["ok"] = true, ["width"] = 640, ["height"] = 360, ["format"] = "jpeg", ["data"] = "AAAA" },
                "wait" => new JsonObject { ["ok"] = true, ["waitedMs"] = 12, ["screen"] = "pause_screen" },
                "steps" => StepsReply ?? Steps(req),
                _ => new JsonObject { ["ok"] = false, ["code"] = "bad_request", ["error"] = "unknown op" },
            };
        }

        private static JsonObject World() => new()
        {
            ["ok"] = true, ["inLevel"] = true, ["topScreen"] = "hud_screen", ["tick"] = 7,
            ["player"] = new JsonObject
            {
                ["eye"] = new JsonObject { ["x"] = 0.5, ["y"] = 65.62, ["z"] = 1.25 },
                ["rot"] = new JsonObject { ["yaw"] = 90.0, ["pitch"] = 0.0 },
                ["slot"] = 0,
                ["heldItem"] = new JsonObject { ["name"] = "minecraft:stone", ["count"] = 3 },
                ["target"] = null,
            },
        };

        private JsonObject Ui(JsonObject req)
        {
            if (Platform == "android")
            {
                var nodes = new JsonArray();
                foreach (string line in UiLines.Split(View).Skip(1))
                {
                    string text = line.Split('"')[1];
                    string r = UiLines.RefIn(line);
                    nodes.Add((JsonNode)new JsonObject { ["ref"] = r, ["role"] = "button", ["text"] = text });
                }
                return new JsonObject { ["ok"] = true, ["source"] = "jsonui", ["screen"] = "start_screen", ["nodes"] = nodes };
            }
            string rev = "r" + ++_rev;
            string? since = (string?)req["since"];
            _revisions[rev] = View;
            if (since is not null && _revisions.TryGetValue(since, out string? old))
            {
                var diff = UiLines.Diff(UiLines.Split(old), UiLines.Split(View));
                var reply = new JsonObject { ["ok"] = true, ["revision"] = rev, ["full"] = false, ["changed"] = diff.Count > 0, ["screen"] = "start_screen" };
                if (diff.Count > 0)
                    reply["diff"] = string.Join('\n', diff) + "\n";
                return reply;
            }
            var full = new JsonObject { ["ok"] = true, ["revision"] = rev, ["view"] = View, ["screen"] = "start_screen" };
            if (since is not null)
                full["full"] = true;
            return full;
        }

        private JsonObject Steps(JsonObject req)
        {
            var steps = (JsonArray)req["steps"]!;
            var results = new JsonArray();
            foreach (var s in steps)
                results.Add((JsonNode)(Handle((JsonObject)s!.DeepClone()) ?? new JsonObject { ["ok"] = true }));
            var reply = new JsonObject { ["ok"] = true, ["executed"] = steps.Count, ["results"] = results, ["ms"] = 5 };
            if (req["observe"] is JsonObject spec)
            {
                var seen = new JsonObject();
                if (spec.ContainsKey("world"))
                {
                    var w = World();
                    w.Remove("ok");
                    seen["world"] = w;
                }
                if (spec["ui"] is JsonObject ui)
                {
                    var u = Ui(new JsonObject { ["op"] = "ui", ["since"] = ui["since"]?.DeepClone() });
                    u.Remove("ok");
                    seen["ui"] = u;
                }
                reply["observation"] = seen;
            }
            return reply;
        }
    }

    private static async Task<(McpServer Server, AgentSession Session)> Start(params GameEndpoint[] endpoints)
    {
        var session = new AgentSession(() => endpoints);
        await Task.CompletedTask;
        return (new McpServer(session, TextWriter.Null), session);
    }

    private static async Task<JsonObject> Call(McpServer server, string tool, JsonObject? args = null)
    {
        var reply = await server.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args ?? new JsonObject() },
        }, TestContext.Current.CancellationToken);
        return (JsonObject)reply!["result"]!;
    }

    private static string Text(JsonObject result) => (string?)result["content"]![0]!["text"] ?? "";

    private static bool IsError(JsonObject result) => (bool?)result["isError"] == true;

    [Fact]
    public async Task InitializeListsTheFourToolsAndIgnoresNotifications()
    {
        var (server, session) = await Start();
        await using var _ = session;
        var ct = TestContext.Current.CancellationToken;
        var init = await server.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 0, ["method"] = "initialize",
            ["params"] = new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject() },
        }, ct);
        Assert.Equal("2025-03-26", (string?)init!["result"]!["protocolVersion"]);
        Assert.Equal("bedd", (string?)init["result"]!["serverInfo"]!["name"]);
        Assert.Null(await server.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct));

        var list = await server.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" }, ct);
        var names = ((JsonArray)list!["result"]!["tools"]!).Select(t => (string?)t!["name"] ?? "").ToList();
        Assert.Equal(new[] { "game", "observe", "act", "wait" }, names);

        var missing = await server.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "resources/list" }, ct);
        Assert.Equal(-32601, (int?)missing!["error"]!["code"]);
        var ping = await server.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "ping" }, ct);
        Assert.NotNull(ping!["result"]);
    }

    [Fact]
    public async Task RunAsyncSpeaksOneMessagePerLine()
    {
        var (server, session) = await Start();
        await using var _ = session;
        var input = new StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}\n" +
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
            "not json\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n");
        var output = new StringWriter();
        await server.RunAsync(input, output, TestContext.Current.CancellationToken);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal(1, (int?)JsonNode.Parse(lines[0])!["id"]);
        Assert.Equal(-32700, (int?)JsonNode.Parse(lines[1])!["error"]!["code"]);
        Assert.Equal(2, (int?)JsonNode.Parse(lines[2])!["id"]);
    }

    [Fact]
    public async Task ObserveShowsTheWholeViewOnceThenOnlyChanges()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;

        var first = Text(await Call(server, "observe"));
        Assert.Contains("world: screen hud_screen, eye 0.5 65.62 1.25, yaw 90 pitch 0, slot 0, holding minecraft:stone x3, target nothing, tick 7", first);
        Assert.Contains("- button \"Play\" [e1]", first);
        Assert.Equal("r0", (string?)game.Last("ui")["since"]);

        game.View += "- button \"Settings\" [e2]\n";
        var second = Text(await Call(server, "observe"));
        Assert.Contains("changes on start_screen since your last look", second);
        Assert.Contains("+ - button \"Settings\" [e2]", second);
        Assert.DoesNotContain("[e1]", second);
        Assert.Equal("r1", (string?)game.Last("ui")["since"]);

        var third = Text(await Call(server, "observe", new JsonObject { ["world"] = false }));
        Assert.Equal("ui: no change on start_screen", third);
    }

    [Fact]
    public async Task ActSendsEveryStepInOneBatchAndShowsWhatChanged()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        await Call(server, "observe");
        game.View = "screen /play/all\n- button \"Create new world\" [e5]\n";

        var result = await Call(server, "act", new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["click"] = "Play" },
                new JsonObject { ["key"] = "ESCAPE" },
                new JsonObject { ["move"] = new JsonObject { ["forward"] = 1, ["distance"] = 3 } },
                new JsonObject { ["type"] = new JsonObject { ["text"] = "Test", ["into"] = "e7", ["submit"] = true } }),
        });
        Assert.False(IsError(result), Text(result));
        var batch = game.Last("steps");
        var steps = (JsonArray)batch["steps"]!;
        Assert.Equal("{\"op\":\"ui\",\"action\":\"click\",\"find\":\"Play\"}", steps[0]!.ToJsonString());
        Assert.Equal("{\"op\":\"key\",\"key\":\"ESCAPE\"}", steps[1]!.ToJsonString());
        Assert.Equal("{\"op\":\"input\",\"move\":{\"x\":0,\"z\":1},\"until\":{\"distance\":3}}", steps[2]!.ToJsonString());
        Assert.Equal("{\"op\":\"ui\",\"action\":\"setText\",\"text\":\"Test\",\"ref\":\"e7\",\"submit\":true}", steps[3]!.ToJsonString());
        Assert.Equal("r1", (string?)batch["observe"]!["ui"]!["since"]);
        Assert.Single(game.Ops(), op => op == "steps");

        string text = Text(result);
        Assert.StartsWith("ok: 4/4 steps (5 ms)", text);
        Assert.Contains("1. click \"Play\": changed on /play/all", text);
        Assert.Contains("world: screen hud_screen", text);
        Assert.Contains("+ - button \"Create new world\" [e5]", text);
    }

    [Fact]
    public async Task ActWithoutTheStepsOpSendsTheStepsOneByOne()
    {
        var game = new FakeGame { Features = [] };
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "act", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["click"] = "Play" }, new JsonObject { ["slot"] = 2 }),
        });
        Assert.False(IsError(result), Text(result));
        Assert.Equal(new[] { "ping", "ui", "slot", "world", "ui" }, game.Ops());
        Assert.StartsWith("ok: 2/2 steps", Text(result));
    }

    [Fact]
    public async Task ActReportsTheStepThatFailedWithItsCandidates()
    {
        var game = new FakeGame
        {
            StepsReply = new JsonObject
            {
                ["ok"] = false, ["code"] = "ambiguous", ["error"] = "step 0 (ui) failed: 2 controls match 'Play'",
                ["failedStep"] = 0, ["executed"] = 1, ["ms"] = 3,
                ["results"] = new JsonArray(new JsonObject
                {
                    ["ok"] = false, ["code"] = "ambiguous",
                    ["candidates"] = new JsonArray("- button \"Play\" [e1]", "- button \"Play Demo\" [e9]"),
                }),
            },
        };
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "act", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["click"] = "Play" }, new JsonObject { ["key"] = "ENTER" }),
            ["observe"] = false,
        });
        Assert.True(IsError(result));
        string text = Text(result);
        Assert.StartsWith("failed at step 1 of 2 (click \"Play\"): ambiguous: 2 controls match 'Play'", text);
        Assert.Contains("candidate: - button \"Play Demo\" [e9]", text);
    }

    [Fact]
    public async Task AnUnknownStepRunsNothing()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "act", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["click"] = "Play" }, new JsonObject { ["fly"] = true }),
        });
        Assert.True(IsError(result));
        Assert.Equal("step 2: unknown step 'fly'; nothing ran", Text(result));
        Assert.DoesNotContain("steps", game.Ops());
    }

    [Fact]
    public async Task AScreenshotIsAnImageNotText()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "observe", new JsonObject { ["world"] = false, ["ui"] = false, ["screenshot"] = true });
        var content = (JsonArray)result["content"]!;
        Assert.Equal(2, content.Count);
        Assert.Equal("screenshot: 640x360 jpeg", (string?)content[0]!["text"]);
        Assert.Equal("image", (string?)content[1]!["type"]);
        Assert.Equal("image/jpeg", (string?)content[1]!["mimeType"]);
        Assert.Equal("AAAA", (string?)content[1]!["data"]);
        var shot = game.Last("screenshot");
        Assert.Equal(("jpeg", 640), ((string?)shot["format"], (int?)shot["maxWidth"]));
    }

    [Fact]
    public async Task SeveralGamesNeedASelection()
    {
        var a = new FakeGame();
        var b = new FakeGame { View = "screen pause_screen\n- button \"Resume Game\" [e30]\n" };
        await using var fakeA = new FakeGameServer(a.Handle);
        await using var fakeB = new FakeGameServer(b.Handle);
        var (server, session) = await Start(fakeA.Endpoint() with { Label = "player-a" }, fakeB.Endpoint() with { Label = "player-b" });
        await using var _ = session;

        var none = await Call(server, "observe");
        Assert.True(IsError(none));
        Assert.Contains("Several games are running", Text(none));

        var listed = Text(await Call(server, "game"));
        Assert.Contains("label=player-a", listed);
        Assert.Contains("label=player-b", listed);

        var selected = await Call(server, "game", new JsonObject { ["select"] = "PLAYER-B" });
        Assert.StartsWith("selected ", Text(selected));
        Assert.Contains("Resume Game", Text(await Call(server, "observe")));
        Assert.Contains("* ", Text(await Call(server, "game")));
        Assert.DoesNotContain("ui", a.Ops());
    }

    [Fact]
    public async Task AndroidViewsAreDiffedByTheServer()
    {
        var game = new FakeGame { Platform = "android", Features = ["steps", "wait"] };
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var first = Text(await Call(server, "observe", new JsonObject { ["world"] = false }));
        Assert.Contains("- button \"Play\" [e1]", first);
        Assert.Null(game.Last("ui")["since"]);
        game.View += "- button \"Quit\" [e4]\n";
        var second = Text(await Call(server, "observe", new JsonObject { ["world"] = false }));
        Assert.Equal("ui: changes since your last look:\n+ - button \"Quit\" [e4]", second);
    }

    [Fact]
    public async Task WaitSendsTheConditionsAsOneWait()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "wait", new JsonObject { ["gone"] = "Saving", ["screen"] = "pause_screen", ["timeoutMs"] = 800 });
        Assert.Equal("ok after 12 ms: screen pause_screen", Text(result));
        var wait = game.Last("wait");
        Assert.Equal("{\"screen\":\"pause_screen\",\"ui\":{\"find\":\"Saving\",\"present\":false}}", wait["until"]!.ToJsonString());
        Assert.Equal(800, (int?)wait["timeoutMs"]);
        Assert.True(IsError(await Call(server, "wait", new JsonObject { ["text"] = "a", ["gone"] = "b" })));
    }

    [Fact]
    public void CommandRequestMatchesTheShowcaseEncoding()
    {
        byte[] bytes = Convert.FromBase64String(AgentTools.CommandRequest("time set day", new byte[16]));
        Assert.Equal(77, bytes[0]);
        Assert.Equal(13, bytes[1]);
        Assert.Equal("/time set day", System.Text.Encoding.UTF8.GetString(bytes, 2, 13));
        Assert.Equal(6, bytes[15]);
        Assert.Equal("player", System.Text.Encoding.UTF8.GetString(bytes, 16, 6));
        Assert.Equal(1 + 14 + 7 + 16 + 1 + 8 + 1 + 7, bytes.Length);
    }
}
