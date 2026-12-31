using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using Tidegate.Contracts;

namespace Tidegate.Core;

/// <summary>All server state, in one SQLite file.</summary>
public partial class Store
{
    public const int PageSize = 100;
    readonly string _connection;
    readonly Lock _writing = new();

    public Store(string path)
    {
        _connection = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, DefaultTimeout = 30 }.ToString();
        using var c = Open();
        Run(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS documents(id TEXT PRIMARY KEY, revision INTEGER NOT NULL, xml BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS categories(id TEXT PRIMARY KEY, type TEXT NOT NULL, title TEXT NOT NULL, parent TEXT);
            CREATE TABLE IF NOT EXISTS scope(category_id TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS updates(id TEXT PRIMARY KEY, revision INTEGER NOT NULL, title TEXT NOT NULL, description TEXT,
                kb TEXT, severity TEXT, url TEXT, created TEXT NOT NULL, expired INTEGER NOT NULL, declined INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS updates_created ON updates(created);
            CREATE TABLE IF NOT EXISTS prerequisites(update_id TEXT NOT NULL, target TEXT NOT NULL, PRIMARY KEY(update_id, target)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS prerequisites_target ON prerequisites(target);
            CREATE TABLE IF NOT EXISTS bundles(update_id TEXT NOT NULL, target TEXT NOT NULL, PRIMARY KEY(update_id, target)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS bundles_target ON bundles(target);
            CREATE TABLE IF NOT EXISTS supersedes(update_id TEXT NOT NULL, target TEXT NOT NULL, PRIMARY KEY(update_id, target)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS supersedes_target ON supersedes(target);
            CREATE TABLE IF NOT EXISTS files(update_id TEXT NOT NULL, digest TEXT NOT NULL, name TEXT NOT NULL, size INTEGER NOT NULL, url TEXT,
                PRIMARY KEY(update_id, digest)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS groups(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, builtin INTEGER NOT NULL DEFAULT 0);
            INSERT OR IGNORE INTO groups(id, name, builtin) VALUES(1, 'All computers', 1);
            CREATE TABLE IF NOT EXISTS approvals(update_id TEXT NOT NULL REFERENCES updates(id) ON DELETE CASCADE,
                group_id INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE, at TEXT NOT NULL, PRIMARY KEY(update_id, group_id)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS sync_runs(id INTEGER PRIMARY KEY, started TEXT NOT NULL, finished TEXT, result TEXT NOT NULL,
                added INTEGER NOT NULL DEFAULT 0, message TEXT);
            CREATE TABLE IF NOT EXISTS revisions(rev INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL, revision INTEGER NOT NULL, UNIQUE(id, revision));
            CREATE TABLE IF NOT EXISTS computers(id TEXT PRIMARY KEY, name TEXT NOT NULL, group_id INTEGER NOT NULL DEFAULT 1 REFERENCES groups(id) ON DELETE SET DEFAULT,
                os TEXT, model TEXT, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL, last_scan TEXT, last_error TEXT);
            CREATE TABLE IF NOT EXISTS computer_updates(computer_id TEXT NOT NULL REFERENCES computers(id) ON DELETE CASCADE, update_id TEXT NOT NULL,
                status TEXT NOT NULL, error TEXT, PRIMARY KEY(computer_id, update_id)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS computer_updates_update ON computer_updates(update_id, status);
            CREATE TABLE IF NOT EXISTS deployments(group_id INTEGER NOT NULL, rev INTEGER NOT NULL, action TEXT NOT NULL, leaf INTEGER NOT NULL,
                changed INTEGER NOT NULL, date TEXT NOT NULL, PRIMARY KEY(group_id, rev)) WITHOUT ROWID;
            UPDATE sync_runs SET result='interrupted', finished=started WHERE result='running';
            """);
        if (Count(c, "SELECT COUNT(*) FROM pragma_table_info('computers') WHERE name='os_version'") == 0) Run(c, "ALTER TABLE computers ADD COLUMN os_version TEXT");
        // Only for databases from before this table existed. It reads every document, which on a slow disk outlasts the time Windows gives a service to start.
        if (Count(c, "SELECT EXISTS(SELECT 1 FROM revisions)") == 0) Run(c, "INSERT INTO revisions(id, revision) SELECT id, revision FROM documents");
    }

    static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

    SqliteConnection Open() { var c = new SqliteConnection(_connection); c.Open(); return c; }

    static SqliteCommand Cmd(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
    static int Run(SqliteConnection c, string sql, params (string, object?)[] args) { using var cmd = Cmd(c, sql, args); return cmd.ExecuteNonQuery(); }
    static long Count(SqliteConnection c, string sql, params (string, object?)[] args) { using var cmd = Cmd(c, sql, args); return Convert.ToInt64(cmd.ExecuteScalar()); }
    static List<T> List<T>(SqliteConnection c, string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, sql, args);
        using var r = cmd.ExecuteReader();
        var items = new List<T>();
        while (r.Read()) items.Add(map(r));
        return items;
    }
    static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    T Write<T>(Func<SqliteConnection, T> work)
    {
        lock (_writing)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            var result = work(c);
            tx.Commit();
            Interlocked.Increment(ref _version);
            return result;
        }
    }

    public string? GetMeta(string key) { using var c = Open(); using var cmd = Cmd(c, "SELECT value FROM meta WHERE key=$k", ("$k", key)); return cmd.ExecuteScalar() as string; }
    public void SetMeta(string key, string? value) => Write(c => value is null
        ? Run(c, "DELETE FROM meta WHERE key=$k", ("$k", key))
        : Run(c, "INSERT INTO meta VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v", ("$k", key), ("$v", value)));

    // ---- metadata ----

    public Dictionary<Guid, int> KnownRevisions()
    {
        using var c = Open();
        return List(c, "SELECT id, revision FROM documents", r => (Guid.Parse(r.GetString(0)), r.GetInt32(1))).ToDictionary(x => x.Item1, x => x.Item2);
    }

    /// <summary>Saves a batch and returns how many entries are updates, as opposed to categories and detection rules.</summary>
    public int Save(MetadataBatch batch)
    {
        var docs = batch.Documents.Select(x => (Xml: x, Doc: UpdateDocument.Parse(x))).ToList();
        return Write(c => docs.Sum(d => SaveOne(c, d.Xml, d.Doc, batch.FileUrls)));
    }

    static int SaveOne(SqliteConnection c, string xml, UpdateDocument d, Dictionary<string, string> urls)
    {
        var id = d.Id.ToString();
        if (Run(c, "INSERT INTO documents VALUES($id,$r,$x) ON CONFLICT(id) DO UPDATE SET revision=$r, xml=$x WHERE revision<$r",
                ("$id", id), ("$r", d.Revision), ("$x", Zip(xml))) == 0) return 0;

        Run(c, "INSERT OR IGNORE INTO revisions(id, revision) VALUES($id,$r)", ("$id", id), ("$r", d.Revision));
        foreach (var (table, targets) in new[] { ("prerequisites", d.Prerequisites), ("bundles", d.Bundled), ("supersedes", d.Supersedes) })
        {
            Run(c, $"DELETE FROM {table} WHERE update_id=$id", ("$id", id));
            foreach (var t in targets) Run(c, $"INSERT INTO {table} VALUES($id,$t)", ("$id", id), ("$t", t.ToString()));
        }
        if (d.Type == "Category")
        {
            Run(c, "INSERT INTO categories VALUES($id,$type,$title,$p) ON CONFLICT(id) DO UPDATE SET type=$type, title=$title, parent=$p",
                ("$id", id), ("$type", d.CategoryType ?? "Other"), ("$title", d.Title), ("$p", d.Prerequisites.Count > 0 ? d.Prerequisites[0].ToString() : null));
            return 0;
        }
        if (d.Type == "Detectoid") return 0;

        Run(c, """
            INSERT INTO updates(id,revision,title,description,kb,severity,url,created,expired) VALUES($id,$r,$t,$d,$kb,$s,$u,$c,$e)
            ON CONFLICT(id) DO UPDATE SET revision=$r,title=$t,description=$d,kb=$kb,severity=$s,url=$u,created=$c,expired=$e
            """, ("$id", id), ("$r", d.Revision), ("$t", d.Title), ("$d", d.Description), ("$kb", d.Kb), ("$s", d.Severity),
            ("$u", d.MoreInfoUrl), ("$c", d.Created), ("$e", d.Expired ? 1 : 0));
        Run(c, "DELETE FROM files WHERE update_id=$id", ("$id", id));
        foreach (var f in d.Files.DistinctBy(f => f.Digest))
            Run(c, "INSERT INTO files VALUES($id,$g,$n,$s,$u)", ("$id", id), ("$g", f.Digest), ("$n", f.Name), ("$s", f.Size), ("$u", urls.GetValueOrDefault(f.Digest)));
        return 1;
    }

    static byte[] Zip(string s)
    {
        using var m = new MemoryStream();
        using (var z = new BrotliStream(m, CompressionLevel.Fastest)) z.Write(Encoding.UTF8.GetBytes(s));
        return m.ToArray();
    }

    /// <summary>The original metadata document, which update clients will need in full.</summary>
    public string? GetDocument(string id)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT xml FROM documents WHERE id=$id", ("$id", id));
        if (cmd.ExecuteScalar() is not byte[] b) return null;
        return Unzip(b);
    }
    static string Unzip(byte[] b)
    {
        using var z = new StreamReader(new BrotliStream(new MemoryStream(b), CompressionMode.Decompress), Encoding.UTF8);
        return z.ReadToEnd();
    }

    // ---- updates ----

    // Parts of a bundle are not listed: administrators decide on the bundle.
    const string Visible = "u.expired=0 AND NOT EXISTS(SELECT 1 FROM bundles b WHERE b.target=u.id)";
    const string Superseded = "EXISTS(SELECT 1 FROM supersedes s JOIN updates n ON n.id=s.update_id WHERE s.target=u.id AND n.declined=0 AND n.expired=0)";
    const string Approved = "EXISTS(SELECT 1 FROM approvals a WHERE a.update_id=u.id)";
    const string Undecided = $"u.declined=0 AND NOT {Approved}";
    const string Columns = $"""
        u.id, u.revision, u.title, u.kb, u.severity,
        COALESCE((SELECT c.title FROM prerequisites p JOIN categories c ON c.id=p.target WHERE p.update_id=u.id AND c.type='UpdateClassification' LIMIT 1),''),
        u.created,
        (SELECT COALESCE(SUM(f.size),0) FROM files f WHERE f.update_id=u.id) +
        (SELECT COALESCE(SUM(f.size),0) FROM bundles b JOIN files f ON f.update_id=b.target WHERE b.update_id=u.id),
        CASE WHEN u.declined=1 THEN 'declined' WHEN {Approved} THEN 'approved' ELSE 'undecided' END, {Superseded}
        """;
    static UpdateRow Row(SqliteDataReader r) => new(r.GetString(0), r.GetInt32(1), r.GetString(2), Text(r, 3), Text(r, 4), r.GetString(5),
        r.GetString(6), r.GetInt64(7), r.GetString(8), r.GetBoolean(9));

    public UpdatePage Search(string? text, string? classification, string? product, string? state, bool hideSuperseded, int page)
    {
        var where = Visible;
        var args = new List<(string, object?)>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            var t = text.Trim();
            if (t.StartsWith("KB", StringComparison.OrdinalIgnoreCase) && t.Length > 2 && t[2..].All(char.IsAsciiDigit)) t = t[2..];
            where += " AND (u.title LIKE $q ESCAPE '\\' OR u.kb LIKE $q ESCAPE '\\')";
            args.Add(("$q", "%" + t.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"));
        }
        foreach (var (name, value) in new[] { ("$c", classification), ("$p", product) })
            if (!string.IsNullOrEmpty(value))
            {
                where += $" AND EXISTS(SELECT 1 FROM prerequisites p WHERE p.update_id=u.id AND p.target={name})";
                args.Add((name, value));
            }
        where += state switch { "approved" => $" AND u.declined=0 AND {Approved}", "declined" => " AND u.declined=1", "undecided" => " AND " + Undecided, _ => "" };
        if (hideSuperseded) where += $" AND NOT {Superseded}";
        page = Math.Max(1, page);
        using var c = Open();
        var total = (int)Count(c, $"SELECT COUNT(*) FROM updates u WHERE {where}", [.. args]);
        var items = List(c, $"SELECT {Columns} FROM updates u WHERE {where} ORDER BY u.created DESC, u.id LIMIT {PageSize} OFFSET {(long)(page - 1) * PageSize}", Row, [.. args]);
        return new UpdatePage(total, page, PageSize, items);
    }

    public UpdateDetail? GetUpdate(string id)
    {
        using var c = Open();
        var a = ("$id", (object?)id);
        var row = List(c, $"SELECT {Columns} FROM updates u WHERE u.id=$id", Row, a).FirstOrDefault();
        if (row is null) return null;
        var (description, url) = List(c, "SELECT description, url FROM updates WHERE id=$id", r => (Text(r, 0), Text(r, 1)), a)[0];
        return new UpdateDetail(row, description, url,
            List(c, "SELECT c.title FROM prerequisites p JOIN categories c ON c.id=p.target WHERE p.update_id=$id AND c.type='Product' ORDER BY 1", r => r.GetString(0), a),
            List(c, "SELECT DISTINCT name, size, url FROM files WHERE update_id=$id OR update_id IN (SELECT target FROM bundles WHERE update_id=$id) ORDER BY name",
                r => new UpdateFile(r.GetString(0), r.GetInt64(1), Text(r, 2)), a),
            List(c, "SELECT n.title FROM supersedes s JOIN updates n ON n.id=s.update_id WHERE s.target=$id AND n.expired=0 AND n.declined=0 ORDER BY n.created DESC LIMIT 20", r => r.GetString(0), a),
            List(c, "SELECT g.id, g.name, a.update_id IS NOT NULL FROM groups g LEFT JOIN approvals a ON a.group_id=g.id AND a.update_id=$id ORDER BY g.builtin DESC, g.name",
                r => new GroupDecision(r.GetInt64(0), r.GetString(1), r.GetBoolean(2)), a),
            List(c, "SELECT status, COUNT(*) FROM computer_updates WHERE update_id=$id GROUP BY status ORDER BY status", r => new StatusCount(r.GetString(0), r.GetInt32(1)), a),
            Explain(c, id));
    }

    public int Decide(DecisionRequest d) => Write(c =>
    {
        if (d.Action is "approve" or "unapprove" && Count(c, "SELECT COUNT(*) FROM groups WHERE id=$g", ("$g", d.GroupId)) == 0)
            throw new ArgumentException("That group does not exist.");
        int n = 0;
        foreach (var id in d.Ids.Distinct())
        {
            (string, object?)[] a = [("$id", id), ("$g", d.GroupId), ("$at", Now())];
            switch (d.Action)
            {
                case "approve":
                    if (Run(c, "UPDATE updates SET declined=0 WHERE id=$id", a) == 1)
                    { Run(c, "INSERT OR IGNORE INTO approvals VALUES($id,$g,$at)", a); n++; }
                    break;
                case "unapprove": n += Run(c, "DELETE FROM approvals WHERE update_id=$id AND group_id=$g", a); break;
                case "decline":
                    Run(c, "DELETE FROM approvals WHERE update_id=$id", a);
                    n += Run(c, "UPDATE updates SET declined=1 WHERE id=$id", a);
                    break;
                case "restore": n += Run(c, "UPDATE updates SET declined=0 WHERE id=$id AND declined=1", a); break;
                default: throw new ArgumentException("Unknown action.");
            }
        }
        return n;
    });

    public Overview GetOverview(SyncStatus sync, bool mustChange)
    {
        using var c = Open();
        int N(string sql) => (int)Count(c, sql);
        var review = List(c, $"SELECT {Columns} FROM updates u WHERE {Visible} AND {Undecided} AND NOT {Superseded} ORDER BY u.created DESC, u.id LIMIT 8", Row);
        return new Overview(N($"SELECT COUNT(*) FROM updates u WHERE {Visible}"), N($"SELECT COUNT(*) FROM updates u WHERE {Visible} AND {Undecided} AND NOT {Superseded}"),
            N($"SELECT COUNT(*) FROM updates u WHERE {Visible} AND u.declined=0 AND {Approved}"), N($"SELECT COUNT(*) FROM updates u WHERE {Visible} AND u.declined=1"),
            N("SELECT COUNT(*) FROM scope s JOIN categories c ON c.id=s.category_id WHERE c.type='Product'"),
            N("SELECT COUNT(*) FROM scope s JOIN categories c ON c.id=s.category_id WHERE c.type='UpdateClassification'"),
            mustChange, History(1).FirstOrDefault(), sync, review);
    }

    // ---- products, classifications, groups ----

    public List<Category> Categories()
    {
        using var c = Open();
        return List(c, """
            SELECT c.id, c.title, c.type, c.parent, p.title, s.category_id IS NOT NULL FROM categories c
            LEFT JOIN categories p ON p.id=c.parent LEFT JOIN scope s ON s.category_id=c.id
            WHERE c.type IN ('Product','UpdateClassification') ORDER BY p.title COLLATE NOCASE, c.title COLLATE NOCASE
            """, r => new Category(r.GetString(0), r.GetString(1), r.GetString(2), Text(r, 3), Text(r, 4), r.GetBoolean(5)));
    }

    public int SetScope(IEnumerable<string> ids) => Write(c =>
    {
        Run(c, "DELETE FROM scope");
        return ids.Distinct().Sum(id => Run(c, "INSERT INTO scope SELECT id FROM categories WHERE id=$id AND type IN ('Product','UpdateClassification')", ("$id", id)));
    });

    public List<Group> Groups()
    {
        using var c = Open();
        return List(c, "SELECT g.id, g.name, g.builtin, (SELECT COUNT(*) FROM approvals a WHERE a.group_id=g.id), (SELECT COUNT(*) FROM computers p WHERE p.group_id=g.id) FROM groups g ORDER BY g.builtin DESC, g.name COLLATE NOCASE",
            r => new Group(r.GetInt64(0), r.GetString(1), r.GetBoolean(2), r.GetInt32(3), r.GetInt32(4)));
    }
    public void AddGroup(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 100) throw new ArgumentException("A group name must have 1 to 100 characters.");
        if (Write(c => Run(c, "INSERT OR IGNORE INTO groups(name) VALUES($n)", ("$n", name))) == 0) throw new ArgumentException("A group with that name already exists.");
    }
    public bool DeleteGroup(long id) => Write(c => Run(c, "DELETE FROM groups WHERE id=$id AND builtin=0", ("$id", id))) == 1;

    // ---- sync history ----

    public long StartRun() => Write(c => Count(c, "INSERT INTO sync_runs(started,result) VALUES($s,'running') RETURNING id", ("$s", Now())));
    public void FinishRun(long id, string result, int added, string? message) => Write(c =>
        Run(c, "UPDATE sync_runs SET finished=$f, result=$r, added=$a, message=$m WHERE id=$id", ("$f", Now()), ("$r", result), ("$a", added), ("$m", message), ("$id", id)));
    public List<SyncRun> History(int limit)
    {
        using var c = Open();
        return List(c, $"SELECT id, started, finished, result, added, message FROM sync_runs ORDER BY id DESC LIMIT {limit}",
            r => new SyncRun(r.GetInt64(0), r.GetString(1), Text(r, 2), r.GetString(3), r.GetInt32(4), Text(r, 5)));
    }
}
