using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Operations;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// At startup, enqueues once more every completion whose operation the last restart interrupted, and every watch that counted
/// while the database could not record it. Running an update again asks only the trackers that had not finished, plans from what
/// they hold now, and never repeats a rewatch that may have been counted. Registered after <see cref="OperationRunner"/>, which
/// marks those operations interrupted when it starts.
/// </summary>
public sealed class CompletionRequeue(
    CompletionLedger ledger,
    OperationRunner runner,
    TriggerReplay replay,
    ILibraryManager libraryManager,
    ILoggerFactory loggerFactory) : IHostedService {
    private readonly ILogger<CompletionRequeue> _logger = loggerFactory.CreateLogger<CompletionRequeue>();

    public Task StartAsync(CancellationToken cancellationToken) {
        try {
            int interrupted = ledger.Interrupted().Count(Requeue);
            if (interrupted > 0)
                _logger.LogInformation("Continuing {Count} {Noun} the last restart interrupted", interrupted, LogText.Plural(interrupted, "update"));
            int unrecorded = ledger.Unrecorded().Count(Recover);
            if (unrecorded > 0)
                _logger.LogInformation("Continuing {Count} {Noun} that could not be saved before the last restart", unrecorded, LogText.Plural(unrecorded, "update"));
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            _logger.LogWarning("Could not continue the updates the last restart interrupted: {ErrorMessage}", error.Message);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private bool Requeue(WatchCompletion completion) {
        if (Find(completion.ItemId) is not { } item) {
            // Not looked at again on every start.
            ledger.Abandon(completion.Id);
            return false;
        }
        OperationKind kind = completion.Trigger switch {
            CompletionTrigger.Toggle => OperationKind.WatchedToggle,
            CompletionTrigger.ConfirmedManual => OperationKind.ConfirmedManual,
            _ => OperationKind.Playback,
        };
        return Enqueue(item, completion.UserId, kind, ledger.Again(completion), ledger.Earlier(completion));
    }

    private bool Recover(UnrecordedWatch watch) {
        if (Find(watch.ItemId) is { } item)
            return Enqueue(item, watch.UserId, OperationKind.Playback, ledger.Late(watch), EarlierRuns.None, () => ledger.Close(watch.WatchId));
        ledger.Close(watch.WatchId);
        return false;
    }

    private BaseItem? Find(Guid itemId) {
        BaseItem? item = libraryManager.GetItemById(itemId);
        if (item != null && !SyncHelper.MediaShouldBeIgnored(item))
            return item;
        _logger.LogDebug("Dropped an update: episode is gone or ignored");
        return null;
    }

    /// <summary>As the trigger ran it, without a toast: the player session it belonged to ended with the restart.</summary>
    private bool Enqueue(BaseItem item, Guid userId, OperationKind kind, OperationClaim claim, EarlierRuns earlier, Action? duplicate = null) {
        switch (runner.EnqueueOnce(userId, kind, OperationSources.Describe(item), operation => replay.Run(item, userId, kind, null, operation, earlier), claim,
            retry: new RetrySubject(item.Id, kind), origin: "before the restart")) {
            case OperationRunner.Admission.Started:
                _logger.LogDebug("Continuing the update of {Subject}", OperationSources.Quoted(item));
                return true;
            case OperationRunner.Admission.Unavailable(var error):
                _logger.LogWarning("Could not continue the update of {Subject}, trying again at the next restart: AniDoki database unavailable ({ErrorMessage})", OperationSources.Quoted(item), error);
                return false;
            default:
                duplicate?.Invoke();
                return false;
        }
    }
}
