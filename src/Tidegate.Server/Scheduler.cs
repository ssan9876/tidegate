using System.Globalization;
using Tidegate.Core;

namespace Tidegate.Server;

/// <summary>Starts the daily sync, if one is set.</summary>
public class Scheduler(Store store, SyncEngine sync) : BackgroundService
{
    public int? Hour
    {
        get => int.TryParse(store.GetMeta("sync.hour"), out var h) ? h : null;
        set => store.SetMeta("sync.hour", value?.ToString(CultureInfo.InvariantCulture));
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                var now = DateTime.UtcNow;
                var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (Hour == now.Hour && store.GetMeta("sync.lastday") != today && sync.Start(stop)) store.SetMeta("sync.lastday", today);
            }
        }
        catch (OperationCanceledException) { }
        sync.Cancel();
        await sync.Current;
    }
}
