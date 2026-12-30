using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Cli;

internal static class CglCommands
{
    internal static readonly Flag[] LocationFlags = [
        Flag.String("source","","<levi|cgl>","instance provider (default levi)"),
        Flag.String("cglctl","","<exe>","path of cglctl.exe"),
        Flag.String("cgl-profile","","<dir>","CGL profile root")
    ];
    internal static readonly Flag[] Flags = [.. LocationFlags,
        Flag.String("account","","<id|system|default>","CGL saved account ID or login mode"),
        Flag.String("runtime","","<dir>","trusted matching CGL client runtime for a vanilla base")
    ];

    internal static bool IsCgl(Ctx ctx) => ctx.String("source") switch
    {
        "cgl" => true,
        null or "levi" => false,
        _ => throw CliError.Usage("--source expects levi or cgl")
    };

    internal static ICglClient? Open(Ctx ctx, InstanceInfo? named = null)
    {
        if (named != null && ctx.Has("source") && IsCgl(ctx) != (named.Cgl != null))
            throw CliError.Usage("--source does not match the clone");
        if (IsCgl(ctx) || named?.Cgl != null)
            return new CglClient(ctx.String("cglctl"), ctx.String("cgl-profile"));
        if (ctx.Has("account") || ctx.Has("runtime") || ctx.Has("cglctl") || ctx.Has("cgl-profile"))
            throw CliError.Usage("CGL options need --source cgl or a CGL clone name");
        return null;
    }

    internal static IEnumerable<string> Forward(Ctx ctx, bool cloning)
    {
        foreach (string name in new[] { "source", "cglctl", "cgl-profile", "runtime", "account", "base" })
            if ((cloning || name != "base") && ctx.String(name) is { } value)
            { yield return "--" + name; yield return value; }
    }

    [ModuleInitializer]
    internal static void Register() => Registry.Register(new Command
    {
        Path = "account list",
        Summary = "list saved CGL accounts (no credentials)",
        MaxArgs = 0,
        Flags = LocationFlags,
        Run = ctx =>
        {
            var client = Open(ctx) ?? throw CliError.Usage("use account list --source cgl");
            var result = client.Request(new JsonObject { ["action"] = "accounts.list" });
            result["source"] = "cgl";
            var accounts = result["accounts"]!.AsArray();
            return ctx.Render(result, accounts.Select(a => (string)a!["id"]!), w =>
                Ctx.Table(w, ["ID", "GAMERTAG", "SELECTED", "STATUS"], accounts.Select(a => (IReadOnlyList<string>)[
                    (string)a!["id"]!,(string)a["gamertag"]!, (bool)a["selected"]! ? "*" : "",
                    (bool)a["needsLogin"]! ? "login_required" : (string)a["availability"]!])));
        }
    });

    internal static int Bases(Ctx ctx, ICglClient cgl, string? version)
    {
        var rows = new CglClones(cgl, ctx.String("runtime")).Bases(version, ctx.Bool("all"));
        return ctx.Render(rows, rows.Select(i => (string)i!["id"]!), w =>
            Ctx.Table(w, ["ID", "NAME", "GAME", "LOADER", "NOTE"], rows.Select(i => (IReadOnlyList<string>)[
                (string)i!["id"]!, (string)i["name"]!, (string)i["gameVersion"]!, (string?)i["loaderVersion"]??"-",
                (string?)i["reason"]??""])));
    }
}
