using System.Text.Json.Nodes;

namespace BeDD.Core;

// One history per socket. Keep the actual returned nodes (including any read filters),
// so applying a diff to that reply reconstructs the current ordered view.
internal sealed class AndroidUiHistory
{
    private sealed record Snapshot(long Revision, string Source, string? Scene, JsonObject[] Nodes);
    private readonly Queue<Snapshot> _snapshots = new();
    private const int MaxChanges = 40;

    public void Read(JsonObject req, JsonObject reply, long revision, string? scene)
    {
        bool force = (bool?)req["full"] == true;
        var since = req["since"];
        Snapshot? baseline = null;
        if (!force && since is not null)
        {
            baseline = since.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? _snapshots.LastOrDefault()
                : _snapshots.FirstOrDefault(s => s.Revision == (long)since);
        }

        var current = Store(revision, (string)reply["source"]!, scene, reply["nodes"]!.AsArray().OfType<JsonObject>());
        if (baseline is null || baseline.Source != current.Source || baseline.Scene != scene)
        {
            if (force || since is not null)
                reply["full"] = true;
        }
        else
        {
            reply.Remove("nodes");
            AddChanges(reply, baseline.Nodes, current.Nodes);
        }
        reply["revision"] = revision;
    }

    public void Action(JsonObject reply, long revision, string source, string? scene,
        IReadOnlyList<JsonObject> before, IReadOnlyList<JsonObject> after, bool closed)
    {
        var current = Store(revision, source, scene, after);
        reply["revision"] = revision;
        if (closed)
            Full(reply, current.Nodes);
        else
            AddChanges(reply, before, current.Nodes);
    }

    private Snapshot Store(long revision, string source, string? scene, IEnumerable<JsonObject> nodes)
    {
        var current = new Snapshot(revision, source, scene, nodes.Select(n => (JsonObject)n.DeepClone()).ToArray());
        if (_snapshots.Count == 16)
            _snapshots.Dequeue();
        _snapshots.Enqueue(current);
        return current;
    }

    private static void Full(JsonObject reply, JsonObject[] nodes)
    {
        reply["full"] = true;
        reply["nodes"] = new JsonArray(nodes.Select(n => n.DeepClone()).ToArray());
    }

    private static void AddChanges(JsonObject reply, IReadOnlyList<JsonObject> before, JsonObject[] after)
    {
        var old = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var diff = new JsonArray();
        bool truncated = false;
        for (int i = 0; i < before.Count; i++)
        {
            if (!old.TryAdd((string)before[i]["ref"]!, i))
            {
                Full(reply, after);
                return;
            }
        }
        for (int i = 0; i < after.Length; i++)
        {
            string key = (string)after[i]["ref"]!;
            if (!seen.Add(key))
            {
                Full(reply, after);
                return;
            }
            bool exists = old.TryGetValue(key, out int j);
            if (exists && i == j && JsonNode.DeepEquals(before[j], after[i]))
                continue;
            if (diff.Count == MaxChanges)
            {
                truncated = true;
                break;
            }
            diff.Add((JsonNode)new JsonObject
            {
                ["op"] = exists ? "update" : "add", ["ref"] = key, ["index"] = i, ["node"] = after[i].DeepClone(),
            });
        }
        if (!truncated)
        {
            foreach (string key in old.Keys)
            {
                if (seen.Contains(key))
                    continue;
                if (diff.Count == MaxChanges)
                {
                    truncated = true;
                    break;
                }
                diff.Add((JsonNode)new JsonObject { ["op"] = "remove", ["ref"] = key });
            }
        }
        reply["changed"] ??= diff.Count != 0;
        reply["diff"] = diff;
        if (truncated)
        {
            reply["truncated"] = true;
            Full(reply, after);
        }
    }
}
