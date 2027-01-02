using System.Runtime.CompilerServices;
using System.Text;
using BeDD.Agent;
using BeDD.Core;

namespace BeDD.Cli;

internal static class AgentCommands
{
    [ModuleInitializer]
    internal static void Register() => Registry.Register(new Command
    {
        Path = "agent mcp",
        Summary = "serve the running games to an AI agent as an MCP server on stdio",
        Description =
            "A Model Context Protocol server over stdin/stdout for agents (Claude Code, Cursor, Codex, ...).\n" +
            "It offers four tools on the running BeDD games: game (list, select), observe (a world line and\n" +
            "the UI of the screen in front, then only what changed; a screenshot on request), act (several\n" +
            "steps in one call, then what changed) and wait (until a screen, a text, a world or a tick).\n" +
            "The only running game is selected by itself; --pid, --instance or --label pick one up front.\n" +
            "Register it with your agent as the command `BeDD.exe agent mcp`.",
        Flags =
        [
            Flag.Int("pid", "", "<pid>", "drive this game"),
            Flag.String("instance", "", "<name>", "drive the game of this instance"),
            Flag.String("label", "", "<text>", "drive the game with this label"),
        ],
        Examples = ["agent mcp", "agent mcp --label player-a"],
        Run = Run,
    });

    private static int Run(Ctx ctx)
    {
        int? pid = ctx.Int("pid");
        string? instance = ctx.String("instance");
        string? label = ctx.String("label");
        Func<GameEndpoint, bool>? preferred = null;
        if (pid is not null || instance is not null || label is not null)
        {
            preferred = e => (pid is null || e.Pid == pid) &&
                (instance is null || string.Equals(e.Instance, instance, StringComparison.OrdinalIgnoreCase)) &&
                (label is null || string.Equals(e.Label, label, StringComparison.OrdinalIgnoreCase));
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = false, NewLine = "\n" };
        var session = new AgentSession(() => Discovery.List(prune: true), preferred);
        try
        {
            new McpServer(session, ctx.Err).RunAsync(input, output, stop.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        return (int)ExitCode.Ok;
    }
}
