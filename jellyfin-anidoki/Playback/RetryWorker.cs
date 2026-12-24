using System;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Operations;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// D6: at startup and every minute, runs the retries that are due. Each is a fresh <see cref="OperationKind.Retry"/> for one
/// tracker, queued behind the user's other updates, that re-plans from the tracker's current state. Registered after
/// <see cref="OperationRunner"/>, as a singleton so Retry now (Phase 8 D9) reaches the same instance.
/// </summary>
public sealed class RetryWorker(RetryQueue retries, OperationRunner runner, TriggerReplay replay, ILibraryManager libraryManager,
    ILogger<RetryWorker> logger) : IHostedService, IDisposable {
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private Timer? _timer;
    // One runner at a time: a tick skips while it is held, Retry now waits for it.
    private readonly Lock _gate = new();

    /// <summary>The season an item belongs to, which a newer completion's retry replaces; a movie, or an item that is gone, is its own.</summary>
    public static string SeriesKey(ILibraryManager libraryManager, Guid itemId) => libraryManager.GetItemById(itemId) switch {
        Episode { SeasonId: var season } when season != Guid.Empty => season.ToString("N"),
        Episode { SeriesId: var series } when series != Guid.Empty => series.ToString("N"),
        _ => itemId.ToString("N"),
    };

    public Task StartAsync(CancellationToken cancellationToken) {
        _timer = new Timer(_ => RunDue(), null, TimeSpan.Zero, Interval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    /// <summary>Starts every due retry. A tick that finds the last one still going does nothing.</summary>
    /// <returns>How many retries were started.</returns>
    internal int RunDue() {
        if (!_gate.TryEnter())
            return 0;
        try {
            int started = 0;
            foreach (RetryRow row in retries.Due()) {
                if (Start(row) is RetryRun.Started)
                    started++;
            }
            return started;
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            logger.LogWarning("Could not read or save the waiting retries: {ErrorMessage}", error.Message);
            return 0;
        } finally {
            _gate.Exit();
        }
    }

    /// <summary>
    /// Phase 8 D9: starts <paramref name="userId"/>'s retry <paramref name="retryId"/> at once, at the attempt it was going to
    /// run, unless <see cref="RetryQueue.CheckRunNow"/> refuses it. Never returns <see cref="RetryRun.Ready"/>.
    /// Throws <see cref="InvalidOperationException"/> or <see cref="SqliteException"/> when storage is unavailable.
    /// </summary>
    public RetryRun RunNow(Guid retryId, Guid userId) {
        using (_gate.EnterScope()) {
            RetryRun check = retries.CheckRunNow(retryId, userId);
            if (check is not RetryRun.Ready ready)
                return check;
            RetryRun run = Start(ready.Row);
            if (run is RetryRun.Started started)
                LogStartedByUser(ready.Row, started.OperationId);
            return run;
        }
    }

    private void LogStartedByUser(RetryRow row, Guid operationId) {
        using IDisposable? label = logger.Label("Sync", operationId);
        string subject = libraryManager.GetItemById(row.SourceItem) is { } item ? OperationSources.Quoted(item) : "an update";
        logger.LogInformation("({Provider}) Trying {Subject} again now: started by the user", row.Provider, subject);
    }

    private RetryRun Start(RetryRow row) {
        BaseItem? item = libraryManager.GetItemById(row.SourceItem);
        if (item == null || SyncHelper.MediaShouldBeIgnored(item)) {
            retries.Remove(row.Id);
            logger.LogDebug("({Provider}) Dropped an update: episode is gone or ignored", row.Provider);
            return new RetryRun.Refused(RetryRun.Gone);
        }
        Guid operationId = Guid.NewGuid();
        EarlierRuns earlier = retries.Earlier(row);
        // Before enqueuing, so the next tick does not start it twice. The row read before the lease still names the
        // operation this retry follows.
        retries.Lease(row.Id, operationId);
        var subject = new RetrySubject(row.SourceItem, row.Trigger, row.Attempt, row.Provider, row.LastOperationId);
        var handle = runner.Enqueue(row.UserId, OperationKind.Retry, OperationSources.Describe(item),
            operation => replay.Run(item, row.UserId, row.Trigger, row.Provider, operation, earlier), operationId, retry: subject);
        if (handle == null) {
            logger.LogWarning("({Provider}) Could not try {Subject} again: AniDoki database unavailable", row.Provider, OperationSources.Quoted(item));
            return new RetryRun.Unavailable();
        }
        return new RetryRun.Started(operationId);
    }
}
