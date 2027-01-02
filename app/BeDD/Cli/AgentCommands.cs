using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using BeDD.Agent;
using BeDD.Core;
using Microsoft.Win32.SafeHandles;

namespace BeDD.Cli;

internal static partial class AgentCommands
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
        try { return ServeAsync(ctx).GetAwaiter().GetResult(); }
        catch (CliError e) { return (int)e.Exit; }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return (int)ExitCode.Ok;
        }
        catch (Exception)
        {
            // The dispatcher may otherwise put a CLI error document on the protocol stream.
            return (int)ExitCode.Failure;
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int kind);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFileType(nint handle);

    private static Stream OpenOutput()
    {
        // Console streams suppress broken pipe errors on Windows. Detect a closed peer even
        // when its stdin writer is still open. The process retains ownership of stdout.
        const int StdOutput = -11;
        const uint FileTypePipe = 3;
        nint handle = GetStdHandle(StdOutput);
        return GetFileType(handle) == FileTypePipe
            ? new AnonymousPipeClientStream(PipeDirection.Out, new SafePipeHandle(handle, ownsHandle: false))
            : Console.OpenStandardOutput();
    }

    private static async Task<int> ServeAsync(Ctx ctx)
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
        void OnCancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        Console.CancelKeyPress += OnCancel;
        try
        {
            using var input = Console.OpenStandardInput();
            await using var output = new StreamWriter(OpenOutput(), new UTF8Encoding(false, true)) { NewLine = "\n" };
            await using var session = new AgentSession(() => Discovery.List(prune: true), preferred);
            await new McpServer(session, ctx.Err).RunAsync(input, output, stop.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
        }
        return (int)ExitCode.Ok;
    }
}
