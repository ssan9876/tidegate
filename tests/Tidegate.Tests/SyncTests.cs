using Tidegate.Contracts;
using Tidegate.Core;

namespace Tidegate.Tests;

public sealed class SyncTests : IDisposable
{
    static readonly Guid Family = Guid.NewGuid(), Product = Guid.NewGuid(), Class = Guid.NewGuid();
    readonly string _dir = Directory.CreateTempSubdirectory("tidegate").FullName;
    readonly Store _store;
    readonly FakeUpstream _up = new();
    readonly SyncEngine _sync;

    public SyncTests()
    {
        _store = new Store(Path.Combine(_dir, "t.db"));
        _sync = new SyncEngine(_store, _up);
        _up.Categories[Family] = Doc(Family, 1, "Category", "Servers", category: "ProductFamily");
        _up.Categories[Product] = Doc(Product, 1, "Category", "Server One", category: "Product", needs: [Family]);
        _up.Categories[Class] = Doc(Class, 1, "Category", "Security", category: "UpdateClassification");
    }
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    static string Doc(Guid id, int revision, string type, string title, string? category = null, Guid[]? needs = null, Guid[]? bundles = null, Guid[]? supersedes = null, string state = "Published")
    {
        string Ids(string tag, Guid[]? ids) => ids is null ? "" : $"<{tag}>{string.Concat(ids.Select(i => $"<AtLeastOne><UpdateIdentity UpdateID=\"{i}\"/></AtLeastOne>"))}</{tag}>";
        return $"""
            <Update xmlns="http://schemas.microsoft.com/msus/2002/12/Update"><UpdateIdentity UpdateID="{id}" RevisionNumber="{revision}"/>
            <Properties UpdateType="{type}" PublicationState="{state}" CreationDate="2026-01-0{Math.Min(9, revision)}T00:00:00Z" DefaultPropertiesLanguage="en"><KBArticleID>500{revision}</KBArticleID></Properties>
            <LocalizedPropertiesCollection><LocalizedProperties><Language>de</Language><Title>Falsch</Title></LocalizedProperties><LocalizedProperties><Language>en</Language><Title>{title}</Title></LocalizedProperties></LocalizedPropertiesCollection>
            <Relationships>{Ids("Prerequisites", needs)}{Ids("SupersededUpdates", supersedes)}{Ids("BundledUpdates", bundles)}</Relationships>
            {(category is null ? "" : $"<HandlerSpecificData><CategoryInformation CategoryType=\"{category}\"/></HandlerSpecificData>")}
            <Files><File Digest="D{id}" FileName="{title}.cab" Size="1000"/></Files></Update>
            """;
    }
    Guid Update(string title, int revision = 1, Guid? id = null, Guid[]? bundles = null, Guid[]? supersedes = null, string state = "Published")
    {
        var g = id ?? Guid.NewGuid();
        _up.Updates[g] = Doc(g, revision, "Software", title, needs: [Product, Class], bundles: bundles, supersedes: supersedes, state: state);
        return g;
    }
    async Task<SyncRun> SyncAsync() { Assert.True(_sync.Start()); await _sync.Current; return _store.History(1)[0]; }
    async Task<SyncRun> SyncScopedAsync() { await SyncAsync(); _store.SetScope([Product.ToString(), Class.ToString()]); return await SyncAsync(); }
    UpdatePage All(string? q = null, string? state = null, bool current = false) => _store.Search(q, null, null, state, current, 1);

    [Fact]
    public async Task First_sync_fetches_only_categories()
    {
        Update("A");
        var run = await SyncAsync();
        Assert.Equal("succeeded", run.Result);
        Assert.Equal(0, All().Total);
        Assert.Equal("Servers", _store.Categories().Single(c => c.Type == "Product").ParentTitle);
    }

    [Fact]
    public async Task Bundle_parts_are_hidden_and_counted_in_the_bundle()
    {
        var part = Update("Part");
        var bundle = Update("Bundle", bundles: [part]);
        await SyncScopedAsync();
        var row = Assert.Single(All().Items);
        Assert.Equal((bundle.ToString(), 2000L, "Security"), (row.Id, row.Size, row.Classification));
        var detail = _store.GetUpdate(row.Id)!;
        Assert.Equal(["Bundle.cab", "Part.cab"], detail.Files.Select(f => f.Name));
        Assert.All(detail.Files, f => Assert.StartsWith("http://files/", f.Url));
    }

    [Fact]
    public async Task Second_sync_fetches_only_changes_and_keeps_decisions()
    {
        var a = Update("A"); Update("B");
        Assert.Equal(2, (await SyncScopedAsync()).Added);
        _store.Decide(new DecisionRequest([a.ToString()], "approve", 1));
        Update("A new", 2, a);
        _up.Requested.Clear();
        Assert.Equal(1, (await SyncAsync()).Added);
        Assert.Equal(new RevisionId(a, 2), Assert.Single(_up.Requested));
        var row = All("A new").Items.Single();
        Assert.Equal(("approved", 2), (row.State, row.Revision));
    }

    [Fact]
    public async Task Superseded_and_expired_updates_are_recognised()
    {
        var old = Update("Old");
        var next = Update("New", supersedes: [old]);
        Update("Gone", state: "Expired");
        await SyncScopedAsync();
        Assert.Equal(2, All().Total);
        Assert.Equal(next.ToString(), Assert.Single(All(current: true).Items).Id);
        _store.Decide(new DecisionRequest([next.ToString()], "decline", null));
        Assert.Contains(All(current: true).Items, i => i.Id == old.ToString() && !i.Superseded);
    }

    [Fact]
    public async Task Failure_keeps_finished_batches_and_the_next_sync_resumes()
    {
        for (int i = 0; i < 40; i++) Update("U" + i);
        await SyncAsync();
        _store.SetScope([Product.ToString(), Class.ToString()]);
        _up.FailAfter = 3;
        var run = await SyncAsync();
        Assert.Equal(("failed", "boom"), (run.Result, run.Message));
        int kept = All().Total;
        Assert.InRange(kept, 1, 39);
        _up.FailAfter = int.MaxValue;
        Assert.Equal(40 - kept, (await SyncAsync()).Added);
        Assert.Equal(40, All().Total);
    }

    [Fact]
    public async Task Sync_can_be_stopped()
    {
        Update("A");
        await SyncAsync();
        _store.SetScope([Product.ToString(), Class.ToString()]);
        _up.Hang = true;
        Assert.True(_sync.Start());
        Assert.False(_sync.Start());
        _sync.Cancel();
        await _sync.Current.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("stopped", _store.History(1)[0].Result);
        Assert.False(_sync.Status.Running);
    }

    [Fact]
    public async Task Decisions_and_groups()
    {
        var a = Update("A 100%").ToString();
        await SyncScopedAsync();
        _store.AddGroup("Pilot");
        Assert.Throws<ArgumentException>(() => _store.AddGroup("pilot"));
        var pilot = _store.Groups().Single(g => g.Name == "Pilot").Id;
        _store.Decide(new DecisionRequest([a], "approve", pilot));
        Assert.Equal(1, All(state: "approved").Total);
        Assert.False(_store.DeleteGroup(1));
        Assert.True(_store.DeleteGroup(pilot));
        Assert.Equal(1, All(state: "undecided").Total);
        Assert.Throws<ArgumentException>(() => _store.Decide(new DecisionRequest([a], "approve", 99)));
        Assert.Equal(1, All("100%").Total);
        Assert.Equal(0, All("1%0").Total);
        Assert.Equal(1, All("kb5001").Total);
        Assert.Contains("A 100%", _store.GetDocument(a));
    }

    [Fact]
    public void Passwords_verify()
    {
        var h = Passwords.Hash("correct horse");
        Assert.True(Passwords.Verify("correct horse", h));
        Assert.False(Passwords.Verify("Correct horse", h));
    }

    sealed class FakeUpstream : IUpstream
    {
        public readonly Dictionary<Guid, string> Categories = [], Updates = [];
        public readonly List<RevisionId> Requested = [];
        public int FailAfter = int.MaxValue;
        public bool Hang;
        int _calls;
        static List<RevisionId> List(Dictionary<Guid, string> d) => [.. d.Values.Select(UpdateDocument.Parse).Select(x => new RevisionId(x.Id, x.Revision))];
        public Task<int> GetBatchSizeAsync(CancellationToken ct) => Task.FromResult(4);
        public Task<List<RevisionId>> ListCategoriesAsync(CancellationToken ct) => Task.FromResult(List(Categories));
        public Task<List<RevisionId>> ListUpdatesAsync(IEnumerable<Guid> p, IEnumerable<Guid> c, CancellationToken ct) => Task.FromResult(List(Updates));
        public async Task<MetadataBatch> GetMetadataAsync(IReadOnlyCollection<RevisionId> ids, CancellationToken ct)
        {
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            lock (Requested) { if (++_calls > FailAfter) throw new UpstreamException("boom"); Requested.AddRange(ids); }
            var docs = ids.Select(i => Categories.GetValueOrDefault(i.Id) ?? Updates[i.Id]).ToList();
            return new MetadataBatch(docs, docs.Select(UpdateDocument.Parse).SelectMany(d => d.Files).ToDictionary(f => f.Digest, f => "http://files/" + f.Name));
        }
    }
}
