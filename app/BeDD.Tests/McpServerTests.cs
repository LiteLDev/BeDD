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
        public string[] Features = ["steps", "wait", "uiSince", "uiFind", "worldFields", "inputUntil", "dig", "worldTarget"];
        public string Platform = "windows";
        public string View = "screen start_screen\n- button \"Play\" [e1]\n";
        public readonly List<(string Ref, string Text)> Nodes = [("json-1", "Play")];
        public string? ShotData = "/9j/2Q==";
        public bool FailWorld;
        public bool AdvanceTicks;
        public TaskCompletionSource? WaitStarted;
        private int _tick = 7;
        public JsonObject? StepsReply;
        private readonly Dictionary<string, string> _revisions = [];
        private int _rev;

        public static FakeGame Android() => new()
        {
            Platform = "android", Features = ["steps", "wait", "canWorld", "hasHeldItem", "worldTarget", "levelTick"],
        };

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
            if ((string?)req["op"] == "wait" && WaitStarted is { } pending)
            {
                pending.TrySetResult();
                return null;
            }
            return (string?)req["op"] switch
            {
                "ping" => new JsonObject
                {
                    ["ok"] = true, ["protocol"] = 2, ["kind"] = "client", ["platform"] = Platform,
                    ["features"] = new JsonArray(Features.Select(f => (JsonNode?)f).ToArray()),
                },
                "world" => World(),
                "ui" when Platform == "android" && req.ContainsKey("action") && (string?)req["action"] is not ("click" or "scroll") =>
                    new JsonObject { ["ok"] = false, ["code"] = "invalid_arg", ["error"] = "unsupported ui action" },
                "ui" when req.ContainsKey("action") => new JsonObject { ["ok"] = true, ["outcome"] = "changed", ["screen"] = "/play/all" },
                "ui" => Ui(req),
                "key" or "text" or "input" or "slot" => new JsonObject { ["ok"] = true },
                "screenshot" => Screenshot(),
                "wait" when Features.Contains("wait") => new JsonObject { ["ok"] = true, ["waitedMs"] = 12, ["screen"] = "pause_screen" },
                "steps" when Features.Contains("steps") => StepsReply ?? Steps(req),
                _ => new JsonObject { ["ok"] = false, ["code"] = "bad_request", ["error"] = "unknown op" },
            };
        }

        private JsonObject Screenshot()
        {
            var shot = new JsonObject { ["ok"] = true, ["width"] = 640, ["height"] = 360, ["format"] = "jpeg" };
            if (ShotData is not null)
                shot["data"] = ShotData;
            return shot;
        }

        private JsonObject World()
        {
            if (FailWorld || (Platform == "android" && !Features.Contains("canWorld")))
                return new JsonObject { ["ok"] = false, ["code"] = "unavailable", ["error"] = "world unavailable" };
            if (Platform != "android")
                return WindowsWorld();
            return new JsonObject
            {
                ["ok"] = true, ["screen"] = "hud_screen", ["inGame"] = true, ["localPlayer"] = true,
                ["pos"] = new JsonArray(1, 2, 3), ["rot"] = new JsonArray(5, 90), ["slot"] = 2, ["dimension"] = 0,
                ["levelTick"] = AdvanceTicks ? _tick++ : _tick, ["ticks"] = 900,
                ["heldItem"] = Features.Contains("hasHeldItem") ? new JsonObject { ["name"] = "minecraft:stone", ["count"] = 3 } : null,
                ["target"] = Features.Contains("worldTarget") ? new JsonObject { ["type"] = "block", ["x"] = 4, ["y"] = 6, ["z"] = 8, ["face"] = "east" } : null,
            };
        }

        private static JsonObject WindowsWorld() => new()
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
                foreach (var (r, text) in Nodes)
                    if ((req["ref"] is null || (string?)req["ref"] == r) && text.Contains((string?)req["query"] ?? "", StringComparison.OrdinalIgnoreCase))
                        nodes.Add((JsonNode)new JsonObject { ["ref"] = r, ["role"] = "button", ["text"] = text, ["clickable"] = true });
                string source = Nodes[0].Ref.StartsWith("ore-", StringComparison.Ordinal) ? "oreui" : Nodes[0].Ref.StartsWith('n') ? "uiautomator" : "jsonui";
                return new JsonObject { ["ok"] = true, ["source"] = source, ["screen"] = "start_screen", ["nodes"] = nodes };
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
            {
                var result = Handle((JsonObject)s!.DeepClone())!;
                results.Add((JsonNode)result);
                if (!GameClient.IsOk(result))
                    return new JsonObject { ["ok"] = false, ["failedStep"] = results.Count - 1, ["executed"] = results.Count, ["results"] = results };
            }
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

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject Initialize(string version = McpServer.LatestProtocol) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = 0, ["method"] = "initialize",
        ["params"] = new JsonObject
        {
            ["protocolVersion"] = version, ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test-client", ["version"] = "1.0" },
        },
    };

    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
    private const string Ping = """{"jsonrpc":"2.0","id":99,"method":"ping"}""";

    private static async Task<McpServer> Ready(AgentSession session, string version = McpServer.LatestProtocol)
    {
        var server = new McpServer(session, TextWriter.Null);
        var ct = TestContext.Current.CancellationToken;
        var init = await server.HandleAsync(Initialize(version), ct);
        Assert.Equal(version, (string?)init!["result"]!["protocolVersion"]);
        Assert.Null(await server.HandleAsync(Obj(Initialized), ct));
        return server;
    }

    private static async Task<(McpServer Server, AgentSession Session)> Start(params GameEndpoint[] endpoints)
    {
        var session = new AgentSession(() => endpoints);
        return (await Ready(session), session);
    }

    private static async Task<JsonObject> Call(McpServer server, string tool, JsonObject? args = null)
    {
        var reply = await server.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args ?? new JsonObject() },
        }, TestContext.Current.CancellationToken);
        return Assert.IsType<JsonObject>(reply!["result"]);
    }

    private static string Text(JsonObject result) => (string?)result["content"]![0]!["text"] ?? "";

    private static bool IsError(JsonObject result) => (bool?)result["isError"] == true;

    private static JsonObject Structured(JsonObject result) => Assert.IsType<JsonObject>(result["structuredContent"]);

    [Fact]
    public async Task InitializeListsTheFourToolsAndIgnoresNotifications()
    {
        await using var session = new AgentSession(() => []);
        var server = new McpServer(session, TextWriter.Null);
        var ct = TestContext.Current.CancellationToken;
        var listRequest = Obj("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        var callRequest = Obj("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"game","arguments":{}}}""");
        async Task CheckGate()
        {
            foreach (var request in new[] { listRequest, callRequest })
                Assert.Equal(-32600, (int?)(await server.HandleAsync(request, ct))!["error"]!["code"]);
        }
        Assert.Null(await server.HandleAsync(Obj(Initialized), ct));
        await CheckGate();
        var bad = Initialize();
        bad["params"]!.AsObject().Remove("clientInfo");
        Assert.Equal(-32602, (int?)(await server.HandleAsync(bad, ct))!["error"]!["code"]);
        var init = await server.HandleAsync(Initialize("2025-03-26"), ct);
        Assert.Equal(McpServer.LatestProtocol, (string?)init!["result"]!["protocolVersion"]);
        Assert.Equal("bedd", (string?)init["result"]!["serverInfo"]!["name"]);
        await CheckGate();
        Assert.Null(await server.HandleAsync(Obj(Initialized), ct));
        Assert.Equal(-32600, (int?)(await server.HandleAsync(Initialize(), ct))!["error"]!["code"]);

        var list = await server.HandleAsync(listRequest, ct);
        var names = ((JsonArray)list!["result"]!["tools"]!).Select(t => (string?)t!["name"] ?? "").ToList();
        Assert.Equal(new[] { "game", "observe", "act", "wait" }, names);

        var missing = await server.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "resources/list" }, ct);
        Assert.Equal(-32601, (int?)missing!["error"]!["code"]);
        var ping = await server.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "ping" }, ct);
        Assert.NotNull(ping!["result"]);
    }

    [Theory]
    [InlineData("2024-11-05", false)]
    [InlineData("2025-06-18", true)]
    [InlineData("2025-11-25", true)]
    public async Task ToolMetadataFollowsTheNegotiatedVersion(string version, bool modern)
    {
        await using var session = new AgentSession(() => []);
        var server = await Ready(session, version);
        var list = await server.HandleAsync(Obj("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""), TestContext.Current.CancellationToken);
        foreach (var tool in list!["result"]!["tools"]!.AsArray())
        {
            Assert.Equal(modern, tool!.AsObject().ContainsKey("title"));
            Assert.Equal(modern, tool.AsObject().ContainsKey("annotations"));
            if (modern)
            {
                Assert.False(string.IsNullOrWhiteSpace((string?)tool["title"]));
                string name = (string)tool["name"]!;
                var annotations = tool["annotations"]!.AsObject();
                Assert.Equal(name is "observe" or "wait", (bool?)annotations["readOnlyHint"]);
                Assert.Equal(name == "act", (bool?)annotations["destructiveHint"]);
                Assert.Equal(name != "act", (bool?)annotations["idempotentHint"]);
                Assert.Equal(name != "game", (bool?)annotations["openWorldHint"]);
            }
            Assert.False((bool?)tool["inputSchema"]!["additionalProperties"]);
            Assert.Null(tool["outputSchema"]);
        }
        var result = await Call(server, "game");
        Assert.Equal(modern, result.ContainsKey("structuredContent"));
        if (modern)
            Assert.NotEmpty(Structured(result));
    }

    [Fact]
    public async Task RunAsyncRejectsMalformedLinesAndIgnoresIdlessCallsThenAnswersPing()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(game.Handle);
        await using var session = new AgentSession(() => [fake.Endpoint()]);
        var server = new McpServer(session, TextWriter.Null);
        const string idless = """{"jsonrpc":"2.0","method":"tools/call","params":{"name":"act","arguments":{"steps":[{"key":"ENTER"}]}}}""";
        using var input = new StringReader(string.Join('\n', Initialize().ToJsonString(), Initialized,
            "not json", """{"jsonrpc":"2.0","method":"ping","id":1,"id":2}""",
            """[{"jsonrpc":"2.0","id":1,"method":"ping"}]""",
            """{"jsonrpc":"2.0","id":3,"method":true}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":[]}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":1}}""",
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"observe","arguments":null}}""",
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"act"}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"wait","arguments":false}}""",
            """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"game","arguments":[]}}""",
            idless, Ping));
        using var output = new StringWriter();
        await server.RunAsync(input, output, TestContext.Current.CancellationToken);
        var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Obj).ToArray();
        Assert.Equal(0, (int?)replies[0]["id"]);
        Assert.Equal(new[] { -32700, -32700, -32600, -32600, -32602, -32602, -32602, -32602, -32602, -32602 },
            replies[1..^1].Select(r => (int)r["error"]!["code"]!));
        Assert.Equal(99, (int?)replies[^1]["id"]);
        Assert.NotNull(replies[^1]["result"]);
        Assert.Null(await server.HandleAsync(Obj(idless), TestContext.Current.CancellationToken));
        Assert.Empty(game.Ops());
    }

    [Fact]
    public async Task CancellationReleasesPendingToolAndAllowsIdReuse()
    {
        var ct = TestContext.Current.CancellationToken;
        var game = new FakeGame { WaitStarted = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var pending = server.HandleAsync(Obj(PendingWait), ct);
        await game.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull((await server.HandleAsync(Obj(Ping), ct))!["result"]);
        Assert.Equal(-32600, (int?)(await server.HandleAsync(Obj(PendingWait), ct))!["error"]!["code"]);
        Assert.Null(await server.HandleAsync(Obj("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}"""), ct));
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.False(IsError(await Call(server, "game")));
    }

    private const string PendingWait = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"wait","arguments":{"ms":30000,"timeoutMs":60000}}}""";

    private sealed class EofAfterRequest(Task started) : TextReader
    {
        private readonly StringReader _input = new(string.Join('\n', Initialize().ToJsonString(), Initialized, PendingWait) + "\n");

        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            int count = await _input.ReadAsync(buffer, cancellationToken);
            if (count == 0)
                await started.WaitAsync(cancellationToken);
            return count;
        }
    }

    [Fact]
    public async Task EofCancelsAnInFlightWaitWithoutReplyingToIt()
    {
        var game = new FakeGame { WaitStarted = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var fake = new FakeGameServer(game.Handle);
        await using var session = new AgentSession(() => [fake.Endpoint()]);
        var server = new McpServer(session, TextWriter.Null);
        using var input = new EofAfterRequest(game.WaitStarted.Task);
        using var output = new StringWriter();
        var ct = TestContext.Current.CancellationToken;
        await server.RunAsync(input, output, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(game.WaitStarted.Task.IsCompletedSuccessfully);
        Assert.Equal(0, (int?)Obj(Assert.Single(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)))["id"]);
    }

    [Fact]
    public async Task ObserveShowsTheWholeViewOnceThenOnlyChanges()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;

        var result = await Call(server, "observe");
        var first = Text(result);
        Assert.Equal("r1", (string?)Structured(result)["ui"]!["revision"]);
        Assert.Equal(7, (int?)Structured(result)["world"]!["tick"]);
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
    public async Task AClippedViewDoesNotHideUnreadControlsOnTheNextObservation()
    {
        var game = new FakeGame { View = "screen start_screen\n" + new string('x', 5000) + "\n- button \"Hidden\" [e7]\n" };
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var clipped = await Call(server, "observe");
        Assert.True((bool?)Structured(clipped)["ui"]!["truncated"]);
        Assert.DoesNotContain("Hidden", Text(clipped));
        game.View = "screen start_screen\n- button \"Hidden\" [e7]\n";
        var recovered = await Call(server, "observe");
        Assert.Contains("Hidden", Text(recovered));
        Assert.Equal("r2", (string?)Structured(recovered)["ui"]!["revision"]);
        Assert.Contains("no change", Text(await Call(server, "observe")));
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
        Assert.True((bool?)Structured(result)["actionOk"]);
        Assert.Equal(4, (int?)Structured(result)["executed"]);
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
        Assert.False((bool?)Structured(result)["actionOk"]);
        Assert.Equal(1, (int?)Structured(result)["executed"]);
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
        Assert.All(game.Ops(), op => Assert.Equal("ping", op));
    }

    [Fact]
    public async Task InvalidToolArgumentsAndStepsNeverExecuteEvenAValidPrefix()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        foreach (var (tool, args) in new[]
        {
            ("game", """{"select":false}"""), ("observe", """{"world":"true"}"""), ("observe", """{"fields":[1]}"""),
            ("observe", """{"ui":null}"""), ("wait", """{"ticks":"2"}"""), ("wait", """{"ms":1,"timeoutMs":-1}"""),
            ("observe", """{"screenshot":true,"region":{"rx":0.5,"ry":0,"rw":1,"rh":1}}"""), ("wait", """{"timeoutMs":1}"""),
            ("act", """{"steps":[]}"""), ("act", """{"steps":[{"key":"ENTER"}],"delayMs":2001}"""),
        })
            Assert.True(IsError(await Call(server, tool, Obj(args))), $"{tool}: {args}");
        foreach (string step in new[]
        {
            """{"dig":false}""", """{"attack":false}""", """{"use":false}""", """{"dig":{"x":1}}""",
            """{"look":{"yaw":"north","pitch":0}}""", """{"slot":9}""", """{"click":{"ref":42}}""",
            """{"type":{"text":"ok","submit":1}}""", """{"move":{"forward":"yes"}}""", """{"op":false}""",
            """{"move":{"to":{"x":1,"z":2,"within":0}}}""", """{"move":{"forward":1,"timeoutMs":0}}""", """{"dig":{"timeoutMs":99}}""",
            """{"op":"key","key":"A","action":"invalid"}""", """{"op":"ui","action":"setText"}""", """{"attack":true,"use":true}""",
        })
            Assert.True(IsError(await Call(server, "act", new JsonObject { ["steps"] = new JsonArray(Obj("""{"key":"ENTER"}"""), Obj(step)) })), step);
        Assert.All(game.Ops(), op => Assert.Equal("ping", op));
    }

    [Theory]
    [InlineData(true, McpServer.LatestProtocol)]
    [InlineData(false, McpServer.LatestProtocol)]
    [InlineData(false, "2024-11-05")]
    public async Task FailedObservationPreservesSuccessfulActionAndExecutionCount(bool batch, string version)
    {
        var game = new FakeGame { FailWorld = true };
        if (!batch)
            game.Features = [];
        await using var fake = new FakeGameServer(game.Handle);
        await using var session = new AgentSession(() => [fake.Endpoint()]);
        var server = await Ready(session, version);
        var result = await Call(server, "act", Obj("""{"steps":[{"key":"ENTER"}]}"""));
        Assert.True(IsError(result));
        Assert.Contains("ok: 1/1 steps", Text(result));
        if (version != "2024-11-05")
        {
            Assert.True((bool?)Structured(result)["actionOk"]);
            Assert.Equal(1, (int?)Structured(result)["executed"]);
        }
        Assert.Single(game.Ops(), op => op == "key");
        Assert.Equal(batch, game.Ops().Contains("steps"));
    }

    [Fact]
    public async Task FailedUiReadReturnsOnlySafeErrorTextAlongsideProjectedWorldFields()
    {
        var game = new FakeGame();
        await using var fake = new FakeGameServer(req => (string?)req["op"] == "ui"
            ? new JsonObject { ["ok"] = false, ["code"] = "unavailable", ["error"] = "cannot read\n   at Sample.Internal()" }
            : game.Handle(req));
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "observe", Obj("""{"fields":["player.eye.y","tick"]}"""));
        Assert.True(IsError(result));
        Assert.Contains("ui: unavailable: cannot read", Text(result));
        Assert.DoesNotContain("Sample.Internal", result.ToJsonString());
        Assert.True(JsonNode.DeepEquals(Structured(result)["world"], Obj("""{"player":{"eye":{"y":65.62}},"tick":7}""")));
        Assert.True(JsonNode.DeepEquals(Structured(result)["fields"], game.Last("world")["fields"]));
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
        Assert.Equal("/9j/2Q==", (string?)content[1]!["data"]);
        var shot = game.Last("screenshot");
        Assert.True((bool?)shot["compact"]);
        Assert.Equal(("jpeg", 640), ((string?)shot["format"], (int?)shot["maxWidth"]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-base64!")]
    [InlineData("AAAA")]
    public async Task MissingOrInvalidScreenshotDataIsAnError(string? data)
    {
        var game = new FakeGame { ShotData = data };
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "observe", Obj("""{"world":false,"ui":false,"screenshot":true}"""));
        Assert.True(IsError(result));
        Assert.DoesNotContain(result["content"]!.AsArray(), block => (string?)block!["type"] == "image");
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
    public async Task FailedReselectionKeepsTheOriginalGameAndItsBaseline()
    {
        var game = new FakeGame();
        await using var good = new FakeGameServer(game.Handle);
        await using var bad = new FakeGameServer(_ => new JsonObject { ["ok"] = false, ["platform"] = "android" });
        var (server, session) = await Start(good.Endpoint() with { Label = "a" }, bad.Endpoint() with { Label = "b" });
        await using var _ = session;
        Assert.False(IsError(await Call(server, "game", Obj("""{"select":"a"}"""))));
        Assert.Contains("Play", Text(await Call(server, "observe")));
        Assert.True(IsError(await Call(server, "game", Obj("""{"select":"b"}"""))));
        Assert.Equal("a", session.Selected?.Label);
        Assert.Contains("no change", Text(await Call(server, "observe")));
        Assert.Equal("r1", (string?)game.Last("ui")["since"]);
        Assert.Single(game.Ops(), op => op == "ping");
    }

    [Fact]
    public async Task LosingTheSelectedGameNeverRedirectsActionsToTheOnlyRemainingGame()
    {
        var other = new FakeGame();
        await using var first = new FakeGameServer(new FakeGame().Handle);
        await using var second = new FakeGameServer(other.Handle);
        GameEndpoint[] games = [first.Endpoint()];
        await using var session = new AgentSession(() => games);
        var server = await Ready(session);
        Assert.False(IsError(await Call(server, "observe")));
        games = [second.Endpoint() with { Label = "second" }];
        for (int i = 0; i < 2; i++)
            Assert.True(IsError(await Call(server, "act", Obj("""{"steps":[{"key":"ENTER"}]}"""))));
        Assert.Empty(other.Ops());
        Assert.False(IsError(await Call(server, "game", Obj("""{"select":"second"}"""))));
        Assert.False(IsError(await Call(server, "act", Obj("""{"steps":[{"key":"ENTER"}]}"""))));
        Assert.Single(other.Ops(), op => op == "key");
    }

    [Fact]
    public async Task AndroidViewsAreDiffedByTheServer()
    {
        var game = FakeGame.Android();
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "observe");
        Assert.False(IsError(result), Text(result));
        foreach (var part in new[] { "screen hud_screen", "pos 1 2 3", "yaw 90 pitch 5", "slot 2", "dimension 0", "tick 7",
            "holding minecraft:stone x3", "target block 4 6 8", "- button \"Play\" [json-1]" })
            Assert.Contains(part, Text(result));
        var world = Structured(result)["world"]!;
        Assert.Equal(7, (int?)world["levelTick"]);
        Assert.Equal(2, (int?)world["slot"]);
        Assert.Equal(90, (int?)world["rot"]![1]);
        Assert.Null(game.Last("ui")["since"]);
        game.Nodes.Add(("json-2", "Quit"));
        var focused = Text(await Call(server, "observe", Obj("""{"world":false,"ref":"json-2"}""")));
        Assert.Contains("Quit", focused);
        Assert.DoesNotContain("Play", focused);
        var second = Text(await Call(server, "observe", new JsonObject { ["world"] = false }));
        Assert.Equal("ui: changes since your last look:\n+ - button \"Quit\" [json-2]", second);
    }

    [Theory]
    [InlineData("json-1")]
    [InlineData("ore-2")]
    [InlineData("n3")]
    public async Task AndroidBareRefsClickAndFocusBeforeTyping(string reference)
    {
        var game = FakeGame.Android();
        game.Nodes[0] = (reference, "Name");
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        Assert.Contains($"[{reference}]", Text(await Call(server, "observe")));
        var result = await Call(server, "act", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["click"] = reference },
                new JsonObject { ["type"] = new JsonObject { ["text"] = "Test", ["into"] = reference, ["submit"] = true } }),
        });
        Assert.False(IsError(result), Text(result));
        Assert.Equal(1, fake.Connections);
        var steps = game.Last("steps")["steps"]!.AsArray();
        Assert.Equal(new[] { "ui", "ui", "text", "key" }, steps.Select(s => (string?)s!["op"] ?? ""));
        foreach (var click in steps.Take(2))
        {
            Assert.Equal("click", (string?)click!["action"]);
            Assert.Equal(reference, (string?)click["ref"]);
            Assert.Null(click["find"]);
        }
        Assert.Equal("Test", (string?)steps[2]!["text"]);
        Assert.Equal("ENTER", (string?)steps[3]!["key"]);
        Assert.Contains("pos 1 2 3", Text(result));
    }

    [Fact]
    public async Task AndroidScrollUsesRefsAndOnlySendsFindWhenSupported()
    {
        var game = FakeGame.Android();
        game.Features = ["steps", "uiFind"];
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "act", Obj("""
            {"steps":[{"scroll":{"into":"ore-2","notches":-2}},{"click":{"text":"Play","role":"button"}}],"observe":false}
            """));
        Assert.False(IsError(result), Text(result));
        var steps = game.Last("steps")["steps"]!.AsArray();
        Assert.True(JsonNode.DeepEquals(steps[0], Obj("""{"op":"ui","action":"scroll","ref":"ore-2","notches":-2}""")));
        Assert.True(JsonNode.DeepEquals(steps[1], Obj("""{"op":"ui","action":"click","find":"Play","role":"button"}""")));
    }

    [Fact]
    public async Task AndroidRejectsUnsupportedActionsBeforeExecutingAnyStep()
    {
        var game = FakeGame.Android();
        game.Features = ["steps"];
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        foreach (string step in new[] { """{"dig":true}""", """{"move":{"forward":1}}""", """{"action":"fly"}""",
            """{"click":"Play"}""", """{"wait":{"ticks":1}}""", """{"slot":2}""", """{"type":{"text":"ok","into":"Name"}}""" })
            Assert.True(IsError(await Call(server, "act", new JsonObject { ["steps"] = new JsonArray(Obj("""{"key":"ENTER"}"""), Obj(step)) })), step);
        Assert.All(game.Ops(), op => Assert.Equal("ping", op));
        Assert.True(IsError(await Call(server, "observe", Obj("""{"ui":false,"fields":["slot"]}"""))));
    }

    [Theory]
    [InlineData("player.heldItem")]
    [InlineData("player.target")]
    public async Task AndroidFieldProjectionChecksNativeCapabilitiesBeforeReading(string field)
    {
        var game = FakeGame.Android();
        game.Features = ["worldFields", "canWorld"];
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        Assert.True(IsError(await Call(server, "observe", new JsonObject { ["fields"] = new JsonArray(field) })));
        Assert.DoesNotContain("world", game.Ops());
    }

    [Theory]
    [InlineData("pos")]
    [InlineData("slot")]
    public async Task WorldProjectionReportsMissingFieldForNonObjectParent(string parent)
    {
        var game = FakeGame.Android();
        game.Features = ["worldFields", "canWorld"];
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "observe", new JsonObject
        {
            ["ui"] = false, ["fields"] = new JsonArray(parent, $"{parent}.x"),
        });
        Assert.True(IsError(result));
        Assert.Equal($"world: missing requested field {parent}.x", Text(result));
    }

    [Theory]
    [InlineData(true, """{"inLevel":true}""")]
    [InlineData(true, """{"ticks":1}""")]
    [InlineData(false, """{"screen":"hud_screen"}""")]
    public async Task AndroidStandaloneWaitRequiresWorldBeforeDispatch(bool nativeWait, string args)
    {
        var game = FakeGame.Android();
        game.Features = nativeWait ? ["wait"] : [];
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "wait", Obj(args));
        Assert.True(IsError(result));
        Assert.Equal("unsupported: the selected game does not advertise canWorld", Text(result));
        Assert.All(game.Ops(), op => Assert.Equal("ping", op));
    }

    [Fact]
    public async Task AndroidFallbackWaitChecksEveryConditionAndCountsRelativeLevelTicks()
    {
        var game = FakeGame.Android();
        game.Features = ["canWorld", "levelTick", "worldTarget", "hasHeldItem"];
        game.AdvanceTicks = true;
        await using var fake = new FakeGameServer(game.Handle);
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "wait", Obj("""{"screen":"hud_screen","inLevel":true,"text":"Play","ticks":2,"timeoutMs":3000}"""));
        Assert.False(IsError(result), Text(result));
        Assert.True(game.Ops().Count(op => op == "world") >= 3);
        Assert.Contains("ui", game.Ops());
        Assert.True(IsError(await Call(server, "wait", Obj("""{"screen":"pause_screen","timeoutMs":0}"""))));
        Assert.True(IsError(await Call(server, "wait", Obj("""{"inLevel":false,"timeoutMs":0}"""))));
        Assert.DoesNotContain("wait", game.Ops());
    }

    [Fact]
    public async Task FallbackStepsHonorDelayAndPollForWaitSteps()
    {
        var game = FakeGame.Android();
        game.Features = ["canWorld", "levelTick"];
        game.AdvanceTicks = true;
        var times = new List<long>();
        await using var fake = new FakeGameServer(req =>
        {
            if ((string?)req["op"] == "key")
                times.Add(Environment.TickCount64);
            return game.Handle(req);
        });
        var (server, session) = await Start(fake.Endpoint());
        await using var _ = session;
        var result = await Call(server, "act", Obj("""
            {"steps":[{"key":"A"},{"key":"B"},{"wait":{"ticks":1,"timeoutMs":3000}}],"observe":false,"delayMs":100}
            """));
        Assert.False(IsError(result), Text(result));
        Assert.Equal(3, (int?)Structured(result)["executed"]);
        Assert.True(times[1] - times[0] >= 75);
        Assert.True(game.Ops().Count(op => op == "world") >= 2);
        Assert.DoesNotContain("wait", game.Ops());
        Assert.DoesNotContain("steps", game.Ops());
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
