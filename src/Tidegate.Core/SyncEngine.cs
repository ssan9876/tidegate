using Tidegate.Contracts;

namespace Tidegate.Core;

/// <summary>Runs one sync at a time. Every batch is saved as it arrives, so a stopped sync resumes where it left off.</summary>
public class SyncEngine(Store store, IUpstream upstream)
{
    const int Parallel = 3;
    readonly Lock _lock = new();
    CancellationTokenSource? _cancel;
    volatile SyncStatus _status = new(false, "Idle", 0, 0);

    public SyncStatus Status => _status;
    public Task Current { get; private set; } = Task.CompletedTask;

    public bool Start(CancellationToken shutdown = default)
    {
        lock (_lock)
        {
            if (_status.Running) return false;
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            _status = new(true, "Connecting", 0, 0);
            var ct = _cancel.Token;
            Current = Task.Run(() => RunAsync(ct), CancellationToken.None);
            return true;
        }
    }

    public void Cancel() { lock (_lock) if (_status.Running) _cancel?.Cancel(); }

    async Task RunAsync(CancellationToken ct)
    {
        var added = new int[1];
        long run = 0;
        try
        {
            run = store.StartRun();
            var size = await upstream.GetBatchSizeAsync(ct);
            await FetchAsync("Categories", await upstream.ListCategoriesAsync(ct), size, added, ct);
            var scope = store.Categories().Where(c => c.Selected).ToList();
            var products = scope.Where(c => c.Type == "Product").Select(c => Guid.Parse(c.Id)).ToList();
            var classes = scope.Where(c => c.Type != "Product").Select(c => Guid.Parse(c.Id)).ToList();
            string? note = null;
            if (products.Count > 0 && classes.Count > 0)
            {
                _status = new(true, "Listing updates", 0, 0);
                await FetchAsync("Updates", await upstream.ListUpdatesAsync(products, classes, ct), size, added, ct);
            }
            else note = "Categories only. Choose at least one product and one classification to sync updates.";
            store.FinishRun(run, "succeeded", added[0], note);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { store.FinishRun(run, "stopped", added[0], "Stopped before it finished. The next sync continues from here."); }
        catch (Exception e)
        { if (run != 0) store.FinishRun(run, "failed", added[0], e.Message); }
        finally { _status = new(false, "Idle", 0, 0); }
    }

    async Task FetchAsync(string stage, List<RevisionId> listed, int size, int[] added, CancellationToken ct)
    {
        var known = store.KnownRevisions();
        var missing = listed.Where(x => !known.TryGetValue(x.Id, out var r) || r < x.Revision).ToList();
        int done = 0;
        _status = new(true, stage, 0, missing.Count);
        await System.Threading.Tasks.Parallel.ForEachAsync(missing.Chunk(size), new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (chunk, token) =>
        {
            var batch = await upstream.GetMetadataAsync(chunk, token);
            Interlocked.Add(ref added[0], store.Save(batch));
            _status = new(true, stage, Interlocked.Add(ref done, chunk.Length), missing.Count);
        });
    }
}
