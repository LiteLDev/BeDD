using BeDD.Cli;

namespace BeDD;

// A supported Minecraft Bedrock line and the LeviLamina version BeDD is built against for it.
public sealed record GameVersionTarget(string GameVersion, string LeviLaminaVersion)
{
    // "26.60." for LeviLamina 26.60.x: the loader line made for GameVersion.
    public string LoaderLine
    {
        get
        {
            var parts = LeviLaminaVersion.Split('.');
            return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}." : LeviLaminaVersion;
        }
    }

    public bool MatchesGame(string gameVersion) =>
        gameVersion == GameVersion || gameVersion.StartsWith(GameVersion + ".", StringComparison.Ordinal);

    public bool MatchesLoader(string? loaderVersion) =>
        !string.IsNullOrWhiteSpace(loaderVersion) && loaderVersion.StartsWith(LoaderLine, StringComparison.Ordinal);
}

// The game and LeviLamina this build of BeDD is made for. CI checks LeviLaminaVersion against the
// levilamina package in xmake.lua; keep both lines in this exact form.
public static class BuildInfo
{
    public const string GameVersion = "1.26.60";
    public const string LeviLaminaVersion = "26.60.7";
    // The WebSocket protocol the mod speaks (ping's "protocol").
    public const int Protocol = 2;

    // Supported Minecraft Bedrock release lines, newest first. Keep DefaultTarget in sync with
    // GameVersion / LeviLaminaVersion and xmake.lua's mc_ll_versions table.
    public static IReadOnlyList<GameVersionTarget> SupportedTargets { get; } =
    [
        new(GameVersion, LeviLaminaVersion),
        new("1.26.51", "26.51.9"),
        new("1.26.40", "26.40.5"),
        new("1.26.32", "26.32.2"),
        new("1.26.20", "26.20.7"),
        new("1.26.10", "26.10.14"),
    ];

    public static GameVersionTarget DefaultTarget => SupportedTargets[0];

    public static string Version { get; } =
        typeof(BuildInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    // Normalizes "1.26.40", "1.26.40.05", or "26.40" to its supported target, or null when unsupported.
    public static GameVersionTarget? FindTarget(string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion))
            return null;
        string v = gameVersion.Trim();
        if (!v.StartsWith("1.", StringComparison.Ordinal) && v.Length > 0 && char.IsAsciiDigit(v[0]))
            v = "1." + v;
        return SupportedTargets.FirstOrDefault(t => t.MatchesGame(v));
    }

    // Matches a LeviLamina version (e.g. "26.40.5", "v26.40.5", or "26.40") by its major.minor prefix.
    public static GameVersionTarget? FindTargetByLoader(string? loaderVersion)
    {
        if (string.IsNullOrWhiteSpace(loaderVersion))
            return null;
        string v = loaderVersion.Trim().TrimStart('v', 'V');
        var parts = v.Split('.');
        if (parts.Length < 2 || !IsAsciiDigits(parts[0]) || !IsAsciiDigits(parts[1]))
            return null;
        string line = $"{parts[0]}.{parts[1]}.";
        return SupportedTargets.FirstOrDefault(t => string.Equals(t.LoaderLine, line, StringComparison.Ordinal));
    }

    // Resolves a user-supplied --mc-version value; null/blank means "no version filter".
    public static GameVersionTarget? ResolveTarget(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return null;
        return FindTarget(requested)
            ?? throw CliError.Usage(
                $"unsupported Minecraft version '{requested.Trim()}' (supported: {string.Join(", ", SupportedTargets.Select(t => t.GameVersion))})");
    }

    // Maps "1.26.40.05" or "26.40" to its game line "1.26.40", or null when gameVersion is blank or malformed.
    public static string? GameLine(string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion))
            return null;
        var known = FindTarget(gameVersion);
        if (known is not null)
            return known.GameVersion;
        string v = gameVersion.Trim();
        if (!v.StartsWith("1.", StringComparison.Ordinal) && v.Length > 0 && char.IsAsciiDigit(v[0]))
            v = "1." + v;
        var parts = v.Split('.');
        if (parts.Length < 3 || !IsAsciiDigits(parts[0]) || !IsAsciiDigits(parts[1]) || !IsAsciiDigits(parts[2]))
            return null;
        return $"{parts[0]}.{parts[1]}.{parts[2]}";
    }

    private static bool IsAsciiDigits(string segment)
    {
        if (segment.Length == 0)
            return false;
        foreach (char c in segment)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }
        return ulong.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);
    }
}
