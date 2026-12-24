using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Trackers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Operations;

/// <summary>
/// Records every sync as an operation and runs it in the background, one at a time per user through
/// <see cref="SyncExecutionGate"/>. Work run here already holds the user's gate, and <c>SyncPipeline.Run</c> never takes it.
/// </summary>
/// <remarks>When an update that may be retried finishes, its outcomes go to <see cref="RetryQueue"/> (D6), through
/// <see cref="OperationContext.SettleRetries"/> so the update's messages can say what was queued.</remarks>
public sealed class OperationRunner(OperationStore store, ILogger<OperationRunner> logger, RetryQueue? retries = null) : IHostedService, IDisposable {
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private readonly ConcurrentDictionary<Guid, (CancellationTokenSource Cancellation, Task Completion)> _active = new();
    private readonly CancellationTokenSource _stopping = new();
    private Timer? _retention;

    public sealed record Handle(Guid OperationId, Task Completion);

    /// <summary>Records the operation as queued and starts it after any earlier operation for the same user.</summary>
    /// <returns>Null when it could not be recorded because storage is unavailable; nothing runs then.</returns>
    /// <param name="previewOf">The preview an apply writes the selected rows of.</param>
    /// <param name="retry">What a playback, watched-mark or confirmed-mark update was for, so a failure that may pass is
    /// retried. Manual syncs, previews and applies pass none: an admin is watching them.</param>
    public Handle? Enqueue(Guid userId, OperationKind kind, string source, Func<OperationContext, Task> run, Guid? operationId = null,
        Guid? previewOf = null, RetrySubject? retry = null) {
        Guid id = operationId ?? Guid.NewGuid();
        try {
            bool isRetry = kind == OperationKind.Retry;
            store.Create(id, userId, kind, source, previewOf, isRetry ? retry?.Attempt : null, isRetry ? retry?.RetryOf : null);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            using IDisposable? label = logger.Label(OperationLogText.Label(kind), id);
            logger.LogWarning("Did not start {Work}: AniDoki database unavailable ({ErrorMessage})", OperationLogText.Work(kind, source), error.Message);
            return null;
        }
        return Launch(id, userId, kind, source, run, retry);
    }

    /// <summary>What became of <see cref="EnqueueOnce"/>.</summary>
    public abstract record Admission {
        public sealed record Started(Handle Handle) : Admission;

        /// <summary>The claim refused: the work is already recorded.</summary>
        public sealed record Duplicate : Admission;

        /// <summary>Nothing was recorded, so it can be tried again.</summary>
        public sealed record Unavailable(string Error) : Admission;

        private Admission() { }
    }

    /// <summary>
    /// As <see cref="Enqueue"/>, but only if <paramref name="claim"/> allows it. What the operation is for and the operation itself are
    /// recorded in one transaction, so a crash or a busy database leaves both or neither. The caller logs a failure.
    /// </summary>
    /// <param name="origin">What started it, for its first log line: "Playback 2cf8caf9" or "a watched mark".</param>
    public Admission EnqueueOnce(Guid userId, OperationKind kind, string source, Func<OperationContext, Task> run, OperationClaim claim, Guid? operationId = null,
        RetrySubject? retry = null, string? origin = null) {
        Guid id = operationId ?? Guid.NewGuid();
        try {
            if (!store.CreateClaimed(id, userId, kind, source, claim))
                return new Admission.Duplicate();
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            return new Admission.Unavailable(error.Message);
        }
        return new Admission.Started(Launch(id, userId, kind, source, run, retry, origin));
    }

    private Handle Launch(Guid id, Guid userId, OperationKind kind, string source, Func<OperationContext, Task> run, RetrySubject? retry, string? origin = null) {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        // Joining the gate's queue here, before returning, keeps one user's operations in the order they were enqueued.
        Task<IDisposable> gate = SyncExecutionGate.Shared.Enter(userId, cancellation.Token);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _active[id] = (cancellation, completion.Task);
        _ = Execute(id, userId, kind, source, run, retry, origin, gate, cancellation, completion);
        return new Handle(id, completion.Task);
    }

    /// <summary>Cancels a queued or running operation. Writes already sent are kept.</summary>
    public bool Cancel(Guid operationId) {
        if (!_active.TryGetValue(operationId, out var active))
            return false;
        try {
            active.Cancellation.Cancel();
            return true;
        } catch (ObjectDisposedException) {
            return false;
        }
    }

    /// <summary>Completes when every operation started so far has finished.</summary>
    internal Task Drain() => Task.WhenAll(_active.Values.Select(active => active.Completion).ToArray());

    public Task StartAsync(CancellationToken cancellationToken) {
        using IDisposable? label = logger.Label("Startup");
        try {
            int interrupted = store.MarkInterrupted();
            if (interrupted > 0)
                logger.LogInformation("Marked {Count} unfinished {Noun} from before the restart as interrupted", interrupted, LogText.Plural(interrupted, "Sync"));
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            logger.LogWarning("Could not check for unfinished Syncs from before the restart: {ErrorMessage}", error.Message);
        }
        _retention = new Timer(_ => RemoveOldOperations(), null, TimeSpan.Zero, TimeSpan.FromDays(1));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        // DisposeAsync waits for a retention pass already running, so nothing writes to the database after stopping.
        if (_retention != null)
            await _retention.DisposeAsync();
        _stopping.Cancel();
        try {
            await Drain().WaitAsync(cancellationToken);
        } catch (OperationCanceledException) {
            using IDisposable? label = logger.Label("Shutdown");
            logger.LogWarning("Jellyfin stopped before every Sync had finished");
        }
    }

    public void Dispose() {
        _retention?.Dispose();
        _stopping.Dispose();
    }

    private async Task Execute(Guid id, Guid userId, OperationKind kind, string source, Func<OperationContext, Task> run, RetrySubject? retry, string? origin,
        Task<IDisposable> gate, CancellationTokenSource cancellation, TaskCompletionSource completion) {
        var context = new OperationContext(id, userId, store, logger, cancellation.Token,
            retry != null && retries != null ? outcomes => ScheduleRetries(id, userId, source, retry, outcomes) : null);
        string work = OperationLogText.Work(kind, source);
        IDisposable? lease = null;
        IDisposable? scope = null;
        try {
            // Return to the caller (often an event handler) before any work starts. The scope opens after this, so it never reaches the caller.
            await Task.Yield();
            // Every line written while this runs, by any class, carries these. AniDoki's own file shows the label; the stock
            // log templates do not print scopes, so the operation's started line still names it.
            scope = logger.BeginScope(new Dictionary<string, object> {
                ["OperationId"] = id,
                ["OperationKind"] = kind,
                ["UserId"] = userId,
                [LogLabel.Property] = LogLabel.Text(OperationLogText.Label(kind), id),
            });
            lease = await gate;
            cancellation.Token.ThrowIfCancellationRequested();
            LogStarted(id, userId, kind, work, retry, origin);
            long started = Stopwatch.GetTimestamp();
            store.MarkRunning(id);
            await run(context);
            OperationState state = context.Result ?? OperationStates.FromOutcomes(context.Outcomes);
            store.Finish(id, state, context.Message);
            string? result = OperationLogText.Result(kind, context.Outcomes, context.Message);
            if (result == OperationLogText.Nothing)
                logger.LogInformation("Finished {Work}: {Result}", work, result);
            else if (result != null && OperationLogText.IsOneUpdate(kind))
                logger.LogInformation("Finished {Work}: {Result} in {Duration}", work, result, LogText.Since(started));
            else if (result != null)
                // Its result can be several sentences, so the time goes first.
                logger.LogInformation("Finished {Work} in {Duration}: {Result}", work, LogText.Since(started), result);
            else
                logger.LogInformation("Finished {Work} in {Duration}", work, LogText.Since(started));
            // Usually settled already, by work that said whether each tracker will be retried before it finished.
            context.SettleRetries();
        } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
            bool stopping = _stopping.IsCancellationRequested;
            OperationState state = stopping ? OperationState.Interrupted : OperationState.Cancelled;
            TryFinish(id, state, context.Message ?? (stopping
                ? "Jellyfin stopped before this finished. Updates already sent were kept."
                : "Cancelled. Updates already sent were kept."));
            logger.LogInformation("Stopped {Work}: {Reason}, updates already sent were kept", work, stopping ? "Jellyfin is stopping" : "cancelled");
        } catch (Exception error) {
            logger.LogError(error, "Stopped unexpectedly during {Work}", work);
            TryFinish(id, OperationState.Failed, "Stopped unexpectedly. Updates already sent were kept; see the Jellyfin log.");
        } finally {
            lease?.Dispose();
            _active.TryRemove(id, out _);
            cancellation.Dispose();
            completion.TrySetResult();
            scope?.Dispose();
        }
    }

    /// <summary>The first line, and the only one with the full ID and the user; the stock log templates print no scopes.</summary>
    private void LogStarted(Guid id, Guid userId, OperationKind kind, string work, RetrySubject? retry, string? origin) {
        if (kind == OperationKind.Retry && retry?.Provider is { } provider)
            logger.LogDebug("({Provider}) Trying {Work} again, {Attempt} of {MaxAttempts} (ID {OperationId}, user {UserId})", provider, work, retry.Attempt, RetryQueue.MaxAttempts, id, userId);
        else if (OperationLogText.IsOneUpdate(kind))
            logger.LogDebug("Updating trackers for {Work}{Origin} (ID {OperationId}, user {UserId})", work, origin == null ? "" : $", from {origin}", id, userId);
        else
            logger.LogDebug("Started {Work} (ID {OperationId}, user {UserId})", work, id, userId);
    }

    /// <summary>
    /// Hands the outcomes to the retry queue. A storage failure here never fails the update that already ran.
    /// </summary>
    /// <returns>The trackers that will be retried; none when the queue could not be written.</returns>
    private IReadOnlySet<ApiName> ScheduleRetries(Guid id, Guid userId, string source, RetrySubject retry, IReadOnlyCollection<ProviderWriteOutcome> outcomes) {
        var scheduled = new HashSet<ApiName>();
        if (retries == null)
            return scheduled;
        IReadOnlyList<RetryDecision> decisions;
        try {
            decisions = retries.AfterOperation(id, userId, retry, outcomes);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            logger.LogWarning("Could not read or save the waiting retries: {ErrorMessage}", error.Message);
            return scheduled;
        }
        string subject = OperationSources.Quoted(source);
        foreach (var decision in decisions) {
            switch (decision.Kind) {
                case RetryDecisionKind.Scheduled:
                    scheduled.Add(decision.Provider);
                    logger.LogInformation("({Provider}) Could not update {Subject}, trying again in {Wait} ({Attempt} of {MaxAttempts})",
                        decision.Provider, subject, LogText.Wait((decision.DueUtc ?? DateTimeOffset.UtcNow) - DateTimeOffset.UtcNow), decision.Attempt, RetryQueue.MaxAttempts);
                    break;
                case RetryDecisionKind.Dropped:
                    logger.LogWarning("({Provider}) Gave up on {Subject} after {Count} tries", decision.Provider, subject, decision.Attempt + 1);
                    break;
                default:
                    logger.LogDebug("({Provider}) No more retries needed for {Subject}", decision.Provider, subject);
                    break;
            }
        }
        return scheduled;
    }

    private void TryFinish(Guid id, OperationState state, string message) {
        try {
            store.Finish(id, state, message);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            logger.LogWarning("Could not save the result to Sync History: {ErrorMessage}", error.Message);
        }
    }

    private void RemoveOldOperations() {
        try {
            int removed = store.DeleteFinishedBefore(Retention);
            if (removed > 0)
                logger.LogDebug("Removed {Count} {Noun} older than {RetentionDays} days from Sync History", removed, removed == 1 ? "entry" : "entries", Retention.TotalDays);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            logger.LogWarning("Could not remove old entries from Sync History: {ErrorMessage}", error.Message);
        }
    }
}
