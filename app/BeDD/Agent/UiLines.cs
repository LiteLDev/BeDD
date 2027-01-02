using System.Text;
using System.Text.Json.Nodes;

namespace BeDD.Agent;

// The `ui` view as lines, and what changed between two views: the same "+ line" / "- line" /
// "~ line" the Windows mod answers to `since`, for targets that do not (the Android proxy).
internal static class UiLines
{
    public static List<string> Split(string? view) =>
        string.IsNullOrEmpty(view) ? [] : view.TrimEnd('\n').Split('\n').ToList();

    // The ref a line ends with ("... [e12]"), or "" (a fold line " x6 [in e3]" is keyed by its text).
    public static string RefIn(string line)
    {
        if (line.Length < 4 || line[^1] != ']')
            return "";
        int open = line.LastIndexOf(" [", StringComparison.Ordinal);
        if (open < 0)
            return "";
        string r = line[(open + 2)..^1];
        return r.Length == 0 || r.Contains(' ') ? "" : r;
    }

    public static List<string> Diff(IReadOnlyList<string> was, IReadOnlyList<string> now)
    {
        var wasByRef = new Dictionary<string, string>(StringComparer.Ordinal);
        var wasPlain = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string l in was)
        {
            string r = RefIn(l);
            if (r.Length > 0)
                wasByRef[r] = l;
            else
                wasPlain[l] = wasPlain.GetValueOrDefault(l) + 1;
        }
        var output = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string l in now)
        {
            string r = RefIn(l);
            if (r.Length > 0)
            {
                seen.Add(r);
                if (!wasByRef.TryGetValue(r, out string? old))
                    output.Add("+ " + l.TrimStart(' '));
                else if (old != l)
                    output.Add("~ " + l.TrimStart(' '));
            }
            else if (wasPlain.TryGetValue(l, out int n) && n > 0)
            {
                wasPlain[l] = n - 1;
            }
            else
            {
                output.Add("+ " + l.TrimStart(' '));
            }
        }
        foreach (string l in was)
        {
            string r = RefIn(l);
            if (r.Length > 0)
            {
                if (!seen.Contains(r))
                    output.Add("- " + l.TrimStart(' '));
            }
            else if (wasPlain.TryGetValue(l, out int n) && n > 0)
            {
                wasPlain[l] = n - 1;
                output.Add("- " + l.TrimStart(' '));
            }
        }
        return output;
    }

    // The Android proxy's `ui` read ({source, screen|url, nodes:[{ref, role, text, name, ...}]}) in
    // the Windows mod's line form: "- role \"text\" [ref]".
    public static List<string> FromNodes(JsonObject reply)
    {
        var lines = new List<string>();
        string screen = (string?)reply["screen"] ?? (string?)reply["url"] ?? (string?)reply["title"] ?? "";
        string source = (string?)reply["source"] ?? "";
        lines.Add("screen " + (screen.Length > 0 ? screen : "?") + (source.Length > 0 ? $" ({source})" : ""));
        if (reply["nodes"] is not JsonArray nodes)
            return lines;
        foreach (var n in nodes.OfType<JsonObject>())
        {
            string role = (string?)n["role"] ?? ((bool?)n["clickable"] == true ? "button" : "text");
            string label = First(n, "text", "ariaLabel", "desc", "name", "id");
            var sb = new StringBuilder("- ").Append(role.Length > 0 ? role : "node");
            if (label.Length > 0)
                sb.Append(" \"").Append(label.Replace("\"", "\\\"")).Append('"');
            if ((string?)n["ref"] is { Length: > 0 } r)
                sb.Append(" [").Append(r).Append(']');
            lines.Add(sb.ToString());
        }
        return lines;
    }

    private static string First(JsonObject n, params string[] keys)
    {
        foreach (string k in keys)
            if (n[k] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                return s.Trim();
        return "";
    }

    public static string Join(IEnumerable<string> lines) => string.Join('\n', lines);
}
