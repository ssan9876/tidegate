using System.Collections.Concurrent;
using Tidegate.Contracts;

namespace Tidegate.Core;

public record StatusReport(Dictionary<Guid, (string Status, string? Error)> Updates, bool Complete, bool Scanned, string? ScanError);

/// <summary>What update clients read and report.</summary>
public partial class Store
{
    public const int MaxComputers = 50_000;
    long _version;
    readonly ConcurrentDictionary<Guid, NodeInfo> _nodes = new();
    readonly ConcurrentDictionary<long, (long Version, Deployments Value)> _deployments = new();
    readonly Lock _building = new();

    /// <summary>The group's current deployments. While a sync runs, the previous result is reused.</summary>
    public Deployments DeploymentsFor(long group, bool syncing)
    {
        if (Current() is { } ready) return ready;
        lock (_building)
        {
            if (Current() is { } built) return built;
            var version = DeploymentVersion;
            var value = Build(group);
            _deployments[group] = (version, value);
            return value;
        }
        Deployments? Current() => _deployments.TryGetValue(group, out var c) && (syncing || c.Version == DeploymentVersion) ? c.Value : null;
    }

    // Raised by changes to updates, decisions and groups; not by computers checking in.
    long DeploymentVersion => Interlocked.Read(ref _version) - Interlocked.Read(ref _unrelated);
    long _unrelated;
    T WriteClient<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, T> work)
    {
        lock (_writing)
        {
            var result = Write(work);
            Interlocked.Increment(ref _unrelated);
            return result;
        }
    }

    Deployments Build(long group)
    {
        using var read = Open();
        var chosen = new Dictionary<Guid, string>();
        // Undecided updates are only checked, so that the console can show who needs them.
        foreach (var id in List(read, $"SELECT u.id FROM updates u WHERE {Visible} AND {Undecided} AND NOT {Superseded}", r => r.GetString(0))) chosen[Guid.Parse(id)] = "PreDeploymentCheck";
        foreach (var id in List(read, $"SELECT u.id FROM updates u WHERE {Visible} AND u.declined=0 AND {Approved} AND NOT EXISTS(SELECT 1 FROM approvals a WHERE a.update_id=u.id AND a.group_id IN (1,$g))",
            r => r.GetString(0), ("$g", group))) chosen[Guid.Parse(id)] = "PreDeploymentCheck";
        foreach (var id in List(read, $"SELECT u.id FROM updates u WHERE {Visible} AND u.declined=0 AND EXISTS(SELECT 1 FROM approvals a WHERE a.update_id=u.id AND a.group_id IN (1,$g))",
            r => r.GetString(0), ("$g", group))) chosen[Guid.Parse(id)] = "Install";

        var revisions = KnownRevisions();
        NodeInfo? Load(Guid id)
        {
            if (!revisions.TryGetValue(id, out var revision)) return null;
            if (_nodes.TryGetValue(id, out var n) && n.Revision == revision) return n;
            return GetDocument(id.ToString()) is { } xml ? _nodes[id] = UpdateDocument.ParseNode(xml) : null;
        }
        var closed = Deployments.Close(chosen, Load);
        var depended = closed.Keys.SelectMany(id => Load(id)!.Prerequisites.SelectMany(g => g)).ToHashSet();

        var items = WriteClient(c =>
        {
            var old = List(c, "SELECT rev, action, leaf, changed, date FROM deployments WHERE group_id=$g",
                r => (Rev: r.GetInt32(0), Action: r.GetString(1), Leaf: r.GetBoolean(2), Changed: r.GetInt64(3), Date: r.GetString(4)), ("$g", group)).ToDictionary(x => x.Rev);
            var ids = List(c, "SELECT rev, id, revision FROM revisions", r => (r.GetInt32(0), r.GetString(1), r.GetInt32(2))).ToDictionary(x => (Guid.Parse(x.Item2), x.Item3), x => x.Item1);
            long next = Count(c, "SELECT COALESCE(MAX(CAST(value AS INTEGER)),0) FROM meta WHERE key='deploy.seq'") + 1;
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var result = new List<Deployed>();
            foreach (var (id, (action, part)) in closed)
            {
                var node = Load(id)!;
                if (!ids.TryGetValue((id, node.Revision), out var rev)) continue;
                bool leaf = !depended.Contains(id);
                if (old.Remove(rev, out var o) && o.Action == action && o.Leaf == leaf) { result.Add(new(rev, id, node.Revision, action, leaf, part, o.Changed, o.Date, node.Prerequisites)); continue; }
                Run(c, "INSERT OR REPLACE INTO deployments VALUES($g,$r,$a,$l,$c,$d)", ("$g", group), ("$r", rev), ("$a", action), ("$l", leaf ? 1 : 0), ("$c", next), ("$d", today));
                result.Add(new(rev, id, node.Revision, action, leaf, part, next, today, node.Prerequisites));
            }
            foreach (var gone in old.Keys) Run(c, "DELETE FROM deployments WHERE group_id=$g AND rev=$r", ("$g", group), ("$r", gone));
            Run(c, "INSERT INTO meta VALUES('deploy.seq',$n) ON CONFLICT(key) DO UPDATE SET value=$n", ("$n", next.ToString()));
            return result;
        });
        return new Deployments(items);
    }

    public Dictionary<string, string> FileUrls(IEnumerable<Guid> updates)
    {
        using var c = Open();
        var urls = new Dictionary<string, string>();
        foreach (var id in updates.Distinct())
            foreach (var (digest, url) in List(c, "SELECT digest, url FROM files WHERE update_id=$id AND url IS NOT NULL", r => (r.GetString(0), r.GetString(1)), ("$id", id.ToString()))) urls[digest] = url;
        return urls;
    }
    public string? FileUrl(string digest)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT url FROM files WHERE digest=$d AND url IS NOT NULL LIMIT 1", ("$d", digest));
        return cmd.ExecuteScalar() as string;
    }

    // ---- computers ----

    /// <summary>Records contact. A new computer joins the group it asks for, if that exists; later only an administrator moves it.</summary>
    public bool TouchComputer(string id, string? name, string? wantedGroup) => WriteClient(c =>
    {
        if (Run(c, "UPDATE computers SET last_seen=$t, name=COALESCE($n,name) WHERE id=$id", ("$id", id), ("$t", Now()), ("$n", name)) == 1) return true;
        if (Count(c, "SELECT COUNT(*) FROM computers") >= MaxComputers) return false;
        Run(c, "INSERT INTO computers(id,name,group_id,first_seen,last_seen) VALUES($id,$n,COALESCE((SELECT id FROM groups WHERE name=$g),1),$t,$t)", ("$id", id), ("$n", name ?? id), ("$g", wantedGroup), ("$t", Now()));
        return true;
    });
    public long? GroupOf(string id) { using var c = Open(); using var cmd = Cmd(c, "SELECT group_id FROM computers WHERE id=$id", ("$id", id)); return cmd.ExecuteScalar() as long?; }
    public void DescribeComputer(string id, string? os, string? model) =>
        WriteClient(c => Run(c, "UPDATE computers SET os=COALESCE($o,os), model=COALESCE($m,model), last_seen=$t WHERE id=$id", ("$id", id), ("$o", os), ("$m", model), ("$t", Now())));

    /// <summary>Records that a computer has fetched everything it needs to scan. Its own report can come much later.</summary>
    public void Scanned(string id, string? version) =>
        WriteClient(c => Run(c, "UPDATE computers SET last_scan=$t, last_seen=$t, os_version=COALESCE($v,os_version) WHERE id=$id", ("$id", id), ("$t", Now()), ("$v", version)));

    public void ReportStatus(string id, StatusReport r) => WriteClient(c =>
    {
        if (r.Scanned || r.ScanError is not null)
            Run(c, "UPDATE computers SET last_scan=CASE WHEN $ok THEN $t ELSE last_scan END, last_error=$e, last_seen=$t WHERE id=$id", ("$id", id), ("$ok", r.Scanned ? 1 : 0), ("$t", Now()), ("$e", r.ScanError));
        if (r.Complete) Run(c, "DELETE FROM computer_updates WHERE computer_id=$id", ("$id", id));
        foreach (var (update, (status, error)) in r.Updates)
            Run(c, "INSERT INTO computer_updates SELECT $id,$u,$s,$e WHERE EXISTS(SELECT 1 FROM computers WHERE id=$id) AND EXISTS(SELECT 1 FROM updates WHERE id=$u) ON CONFLICT(computer_id,update_id) DO UPDATE SET status=$s, error=$e",
                ("$id", id), ("$u", update.ToString()), ("$s", status), ("$e", error));
        return 0;
    });

    public List<Computer> Computers()
    {
        using var c = Open();
        return List(c, $"""
            SELECT p.id, p.name, p.group_id, g.name, p.os, p.model, p.last_seen, p.last_scan, p.last_error,
                COALESCE(SUM(s.status IN ('needed','downloaded')),0), COALESCE(SUM(s.status IN ('installed','restart')),0), COALESCE(SUM(s.status='failed'),0)
            FROM computers p JOIN groups g ON g.id=p.group_id
            LEFT JOIN (SELECT x.computer_id, x.status FROM computer_updates x JOIN updates u ON u.id=x.update_id WHERE u.declined=0 AND {Visible}) s ON s.computer_id=p.id
            GROUP BY p.id ORDER BY p.name COLLATE NOCASE
            """, r => new Computer(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3), Text(r, 4), Text(r, 5), r.GetString(6), Text(r, 7), Text(r, 8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11)));
    }
    public int MoveComputers(MoveRequest m) => WriteClient(c =>
    {
        if (Count(c, "SELECT COUNT(*) FROM groups WHERE id=$g", ("$g", m.GroupId)) == 0) throw new ArgumentException("That group does not exist.");
        return m.Ids.Distinct().Sum(id => Run(c, "UPDATE computers SET group_id=$g WHERE id=$id", ("$g", m.GroupId), ("$id", id)));
    });
    public bool RemoveComputer(string id) => WriteClient(c => Run(c, "DELETE FROM computers WHERE id=$id", ("$id", id))) == 1;
}
