namespace Tidegate.Core;

/// <summary>One update, detection rule or category as it is deployed to a group. Changed grows whenever Action or IsLeaf changes.</summary>
public sealed record Deployed(int RevisionId, Guid Id, int Revision, string Action, bool IsLeaf, bool IsBundlePart, long Changed, string Date, Guid[][] Prerequisites);

public record NodeInfo(int Revision, string Type, Guid[][] Prerequisites, Guid[] Bundled);

/// <summary>Everything a group's computers may see, and the rules for what to send next (MS-WUSP 3.1.5.7).</summary>
public sealed class Deployments
{
    public const int MaxPerResponse = 200;
    readonly Dictionary<int, Deployed> _byRevision;
    readonly Dictionary<Guid, Deployed> _byId;
    public long Latest { get; }

    public Deployments(IEnumerable<Deployed> items)
    {
        _byRevision = items.ToDictionary(d => d.RevisionId);
        _byId = _byRevision.Values.ToDictionary(d => d.Id);
        Latest = _byRevision.Count == 0 ? 0 : _byRevision.Values.Max(d => d.Changed);
    }

    public Deployed? Find(int revisionId) => _byRevision.GetValueOrDefault(revisionId);
    public Deployed? Find(Guid id, int revision) => _byId.TryGetValue(id, out var d) && d.Revision == revision ? d : null;

    public (List<Deployed> New, List<Deployed> Changed, List<int> OutOfScope, bool Truncated) Next(
        IReadOnlyCollection<int> installedNonLeaf, IReadOnlyCollection<int> otherCached, long seen)
    {
        var installed = installedNonLeaf.Select(Find).OfType<Deployed>().Select(d => d.Id).ToHashSet();
        var needed = _byRevision.Values.Where(d => d.Prerequisites.All(any => any.Any(installed.Contains))).ToDictionary(d => d.RevisionId);
        var cached = installedNonLeaf.Concat(otherCached).ToHashSet();
        // Rules that others depend on go first, then parts of bundles, then the bundles themselves.
        var fresh = needed.Values.Where(d => !cached.Contains(d.RevisionId))
            .OrderBy(d => !d.IsLeaf ? 0 : d.IsBundlePart ? 1 : 2).ThenBy(d => d.RevisionId).ToList();
        return (fresh.Take(MaxPerResponse).ToList(),
            needed.Values.Where(d => cached.Contains(d.RevisionId) && d.Changed > seen).ToList(),
            cached.Where(id => !needed.ContainsKey(id)).ToList(),
            fresh.Count > MaxPerResponse);
    }

    /// <summary>Adds the bundle parts and prerequisites that the given updates need.</summary>
    public static Dictionary<Guid, (string Action, bool Part)> Close(IReadOnlyDictionary<Guid, string> chosen, Func<Guid, NodeInfo?> load)
    {
        var all = new Dictionary<Guid, (string Action, bool Part)>();
        foreach (var (id, action) in chosen) if (load(id) is { } n && n.Type != "Driver") all[id] = (action, false);
        var queue = new Queue<Guid>(all.Keys);
        while (queue.TryDequeue(out var id))
        {
            var node = load(id)!;
            foreach (var part in node.Bundled)
            {
                if (all.TryGetValue(part, out var known)) { if (known.Action == "Evaluate") all[part] = ("Bundle", true); }
                else if (load(part) is not null) { all[part] = ("Bundle", true); queue.Enqueue(part); }
            }
            foreach (var rule in node.Prerequisites.SelectMany(g => g))
                if (!all.ContainsKey(rule) && load(rule) is not null) { all[rule] = ("Evaluate", false); queue.Enqueue(rule); }
        }
        return all;
    }
}
