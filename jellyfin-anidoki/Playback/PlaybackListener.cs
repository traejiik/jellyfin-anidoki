using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.ManualMarks;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Notifications.Discord;
using jellyfin_anidoki.Operations;
using Jellyfin.Database.Implementations.Entities;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// Listens to Jellyfin's playback events. Start and progress reports feed each user's watch (<see cref="WatchTracker"/>).
/// A watch that counts (<see cref="WatchEvaluator"/>) starts one Playback operation per user, once (see <see cref="CompletionLedger"/>).
/// For a user with a completion percentage (D3) it counts as soon as a report or the stop passes it, whatever Jellyfin makes
/// of the stop (D8). For anyone else it counts at a stop that Jellyfin reports as played to completion.
/// </summary>
public sealed class PlaybackListener(
    ISessionManager sessionManager,
    ILoggerFactory loggerFactory,
    IHttpClientFactory httpClientFactory,
    ILibraryManager libraryManager,
    IServerApplicationHost serverApplicationHost,
    IHttpContextAccessor httpContextAccessor,
    ArmClient arm,
    AnimeListSource animeList,
    IMemoryCache memoryCache,
    NotificationEventStore notifications,
    OperationRunner runner,
    CompletionLedger ledger,
    WatchTracker watches,
    ManualMarkStore? manualMarks = null,
    DiscordNotificationDispatcher? discord = null,
    ISeasonWatchState? watchState = null) : IHostedService {
    private readonly ILogger<PlaybackListener> _logger = loggerFactory.CreateLogger<PlaybackListener>();
    private readonly IAsyncDelayer _delayer = new Delayer();
    private readonly ProgressLogGate _progressLines = new();
    private readonly ConcurrentDictionary<Task, byte> _settling = new();
    private bool _started;

    /// <summary>How long a stop waits for the item's segments, when they could make it count.</summary>
    internal TimeSpan SegmentWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Test seam: the tracker clients the pipelines use.</summary>
    internal Func<ApiName, UserConfig, ITrackerClient>? ClientOverride { get; init; }

    public Task StartAsync(CancellationToken cancellationToken) {
        if (!_started) {
            sessionManager.PlaybackStart += PlaybackStarted;
            sessionManager.PlaybackProgress += PlaybackProgressed;
            sessionManager.PlaybackStopped += PlaybackStopped;
        }
        _started = true;
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        if (_started) {
            sessionManager.PlaybackStart -= PlaybackStarted;
            sessionManager.PlaybackProgress -= PlaybackProgressed;
            sessionManager.PlaybackStopped -= PlaybackStopped;
        }
        _started = false;
        try {
            await Task.WhenAll(_settling.Keys).WaitAsync(cancellationToken);
            await watches.Flush().WaitAsync(cancellationToken);
        } catch (OperationCanceledException) {
            _logger.LogDebug("Stopped before every unfinished watch was stored");
        }
    }

    private void PlaybackStarted(object? sender, PlaybackProgressEventArgs e) {
        if (e.Item != null && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Playback started for {ItemName} at {PositionSeconds} s", e.Item.Name, Seconds(e.PlaybackPositionTicks));
        Observe(e, PlaybackEventKind.Start);
    }

    /// <summary>
    /// Says when the user's trackers will be updated for this playback: at their completion percentage, or on player
    /// exit and why, so a percentage that never fires can be traced from the log.
    /// </summary>
    private void LogUpdateMoment(BaseItem item, Guid userId, WatchIdentitySource client, TrackerTarget target) {
        if (!_logger.IsEnabled(LogLevel.Debug))
            return;
        if (target.Percent is not int percent) {
            var configuration = Plugin.Instance?.PluginConfiguration;
            int? choice = configuration?.UserConfig?.FirstOrDefault(config => config.UserId == userId)?.TrackerThresholdPercent;
            _logger.LogDebug("Playback of {ItemName} updates the trackers for user {UserId} on player exit: their choice is {UserChoice}, the admin's default is {DefaultPercent} and Jellyfin's played percentage is {MaxResumePct}%",
                item.Name, userId, Describe(choice), Describe(configuration?.DefaultTrackerThresholdPercent ?? TrackerThreshold.PlayerExit), watches.MaxResumePct);
        } else if (client == WatchIdentitySource.None)
            _logger.LogDebug("Playback of {ItemName} updates the trackers for user {UserId} on player exit, not at {ThresholdPercent}%, because the client sent no session",
                item.Name, userId, percent);
        else if (item.RunTimeTicks is not > 0)
            _logger.LogDebug("Playback of {ItemName} updates the trackers for user {UserId} on player exit, not at {ThresholdPercent}%, because the item has no runtime",
                item.Name, userId, percent);
        else if (client == WatchIdentitySource.Device)
            _logger.LogDebug("Playback of {ItemName} updates the trackers for user {UserId} at {ThresholdPercent}%, but not before the player exits, because the client sent no session",
                item.Name, userId, percent);
        else
            _logger.LogDebug("Playback of {ItemName} updates the trackers for user {UserId} at {ThresholdPercent}%", item.Name, userId, percent);
    }

    /// <summary>A stored percentage choice in words: null follows the default, 0 is player exit.</summary>
    private static string Describe(int? percent) => percent switch {
        null => "the default",
        TrackerThreshold.PlayerExit => "player exit",
        int value => $"{value}%"
    };

    private void PlaybackProgressed(object? sender, PlaybackProgressEventArgs e) {
        Observe(e, PlaybackEventKind.Progress);
    }

    /// <summary>Feeds a start or progress report to each user's watch. A failure here never reaches Jellyfin.</summary>
    private void Observe(PlaybackProgressEventArgs e, PlaybackEventKind kind) {
        try {
            if (e.Item is not BaseItem item)
                return;
            var seen = PlaybackObservation.From(e, kind);
            foreach (User user in e.Users) {
                TrackerTarget target = ChosenTarget(user.Id);
                PlaybackDecision decision = watches.Observe(user, item, seen, target);
                if (kind == PlaybackEventKind.Start)
                    LogUpdateMoment(item, user.Id, seen.Strongest, decision.Target ?? target);
                if (kind == PlaybackEventKind.Progress)
                    LogProgress(e, item, user.Id, decision, target);
                if (decision.Crossed)
                    Crossed(e, item, user.Id, decision);
            }
        } catch (Exception exception) {
            _logger.LogDebug(exception, "Could not measure the playback report for {ItemName}", e.Item?.Name);
        }
    }

    /// <summary>Where the watch is and why it counted or not yet: when that changes, and once a minute while it plays.</summary>
    private void LogProgress(PlaybackProgressEventArgs e, BaseItem item, Guid userId, PlaybackDecision decision, TrackerTarget target) {
        if (!_logger.IsEnabled(LogLevel.Debug) || !_progressLines.ShouldLog(ProgressSession(e, userId), decision))
            return;
        _logger.LogDebug("Playback of {ItemName} is at {PositionSeconds} s, paused {IsPaused}, for user {UserId}: {Reason}; "
            + "credited {CreditedSeconds} s of the {RequiredSeconds} s needed (played {PlayedSeconds} s, skipped {SkippedSeconds} s with {AllowanceSeconds} s allowed, "
            + "recognised {RecognisedSeconds} s, restored {RestoredSeconds} s), {Count} progress reports, watch {WatchId} by {IdentitySource}, target {Target}, seek protection {SeekProtection}",
            item.Name, KnownSeconds(decision.PositionTicks), decision.IsPaused, userId, PlaybackDecisionText.Reason(decision.Reason),
            Seconds(decision.CreditedTicks), Seconds(decision.TargetTicks), Seconds(decision.PlayedTicks), Seconds(decision.SkippedTicks), Seconds(decision.AllowanceTicks),
            Seconds(decision.RecognisedTicks), Seconds(decision.RestoredTicks), decision.ProgressReports, decision.WatchId,
            PlaybackDecisionText.Identity(decision), PlaybackDecisionText.Target(decision, decision.Target ?? target), PlaybackDecisionText.Protection(decision));
    }

    /// <summary>One line for every stop, finished or not, so a watch never ends in the log without a reason.</summary>
    private void LogStop(BaseItem item, Guid userId, StopDecision stop) {
        if (!_logger.IsEnabled(LogLevel.Debug))
            return;
        PlaybackDecision decision = stop.Decision;
        _logger.LogDebug("Playback of {ItemName} stopped at {PositionSeconds} s, last reported at {LastPositionSeconds} s, for user {UserId}: {Reason}; "
            + "credited {CreditedSeconds} s of the {RequiredSeconds} s needed (played {PlayedSeconds} s, skipped {SkippedSeconds} s with {AllowanceSeconds} s allowed, "
            + "recognised {RecognisedSeconds} s, restored {RestoredSeconds} s), {Count} progress reports judged by {Rule}, watch {WatchId} by {IdentitySource}, target {Target}, seek protection {SeekProtection}",
            item.Name, KnownSeconds(decision.PositionTicks), KnownSeconds(decision.LastPositionTicks), userId, PlaybackDecisionText.Reason(decision.Reason, stop.Verdict.Counts),
            Seconds(decision.CreditedTicks), Seconds(decision.TargetTicks), Seconds(decision.PlayedTicks), Seconds(decision.SkippedTicks), Seconds(decision.AllowanceTicks),
            Seconds(decision.RecognisedTicks), Seconds(decision.RestoredTicks), decision.ProgressReports, stop.Verdict.Rule, decision.WatchId,
            PlaybackDecisionText.Identity(decision), PlaybackDecisionText.Target(decision, decision.Target ?? ChosenTarget(userId)), PlaybackDecisionText.Protection(decision));
    }

    private TrackerTarget ChosenTarget(Guid userId) {
        var configuration = Plugin.Instance?.PluginConfiguration;
        int? chosen = configuration?.UserConfig?.FirstOrDefault(config => config.UserId == userId)?.TrackerThresholdPercent;
        return TrackerThreshold.Resolve(chosen, configuration?.DefaultTrackerThresholdPercent, watches.MaxResumePct);
    }

    /// <summary>The watch passed the user's completion percentage: the trackers are updated now, while it plays.</summary>
    private void Crossed(PlaybackProgressEventArgs e, BaseItem item, Guid userId, PlaybackDecision decision) {
        if (SyncHelper.MediaShouldBeIgnored(item)) {
            _logger.LogDebug("Ignoring {ItemName}; it carries the ignore tag", item.Name);
            watches.MarkRecorded(userId, item.Id, decision.WatchId);
            return;
        }
        Start(item, userId, decision, CompletionTrigger.Threshold, PlaybackNotificationContext.Capture(item, e.Session), Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// The playing user's run takes the toast's ID, so Undo on the toast names the stored operation. Anyone else in the
    /// same session gets a run of their own, because a stop shares one context across its users.
    /// </summary>
    internal static Guid RunId(PlaybackNotificationContext context, Guid userId) =>
        context.UserId == userId && context.OperationId != Guid.Empty ? context.OperationId : Guid.NewGuid();

    /// <summary>Starts the update for a watch that counted, unless the ledger already has it.</summary>
    private void Start(BaseItem item, Guid userId, PlaybackDecision decision, CompletionTrigger trigger, PlaybackNotificationContext shared, long counted) {
        PlaybackNotificationContext context = shared with { WatchId = decision.WatchId };
        Guid operationId = RunId(context, userId);
        if (!Admit(userId, item, decision.LedgerKey ?? decision.WatchId.ToString("N"), trigger, operationId)) {
            watches.MarkRecorded(userId, item.Id, decision.WatchId);
            return;
        }
        var handle = runner.Enqueue(userId, OperationKind.Playback, OperationSources.Describe(item),
            operation => RunPlayback(item, userId, context, counted, operation), operationId, retry: new RetrySubject(item.Id, OperationKind.Playback));
        if (handle == null)
            _logger.LogWarning("Playback update for {ItemName} was not started because AniDoki storage is unavailable", item.Name);
        else
            watches.MarkRecorded(userId, item.Id, decision.WatchId);
    }

    private void PlaybackStopped(object? sender, PlaybackStopEventArgs e) {
        try {
            foreach (User user in e.Users)
                _progressLines.Forget(ProgressSession(e, user.Id));
            BaseItem? item = e.Item;
            if (item == null || e.Users.Count == 0)
                return;
            var context = PlaybackNotificationContext.Capture(item, e.Session);
            long stopped = Stopwatch.GetTimestamp();
            foreach (User user in e.Users) {
                StopDecision stop = Judge(user, item, e);
                if (stop.Unsettled is { } unsettled)
                    Track(Settle(item, user, stop, unsettled, e.PlayedToCompletion, context, stopped));
                else
                    Conclude(item, user.Id, stop, e.PlayedToCompletion, context, stopped);
            }
        } catch (Exception exception) {
            _logger.LogError(exception, "Could not start the playback update");
        }
    }

    /// <summary>
    /// Waits a moment for the item's segments, on its own, so neither Jellyfin nor the next episode waits with it. Then the stop is
    /// judged with whatever is known. The notification context was taken at the stop, so it stays with this item.
    /// </summary>
    private async Task Settle(BaseItem item, User user, StopDecision stop, UnsettledStop unsettled, bool completed, PlaybackNotificationContext context, long stopped) {
        try {
            try {
                await unsettled.Segments.WaitAsync(SegmentWait);
            } catch (TimeoutException) {
                _logger.LogDebug("Stopped waiting for the media segments of {ItemName} after {ElapsedMs} ms, so its skips are judged without them", item.Name, LogText.ElapsedMs(stopped));
            }
            if (watches.Settle(user, item, stop) is { } settled)
                Conclude(item, user.Id, settled, completed, context, stopped);
            else
                _logger.LogDebug("Dropped a stop for {ItemName} that waited for its media segments, because watch {WatchId} went on or was counted", item.Name, stop.Decision.WatchId);
        } catch (Exception exception) {
            _logger.LogError(exception, "Could not start the playback update");
        }
    }

    /// <summary>Remembers a stop that is waiting, so the server does not stop before it is judged.</summary>
    private void Track(Task settling) {
        if (settling.IsCompleted)
            return;
        _settling[settling] = 0;
        _ = settling.ContinueWith(done => _settling.TryRemove(done, out _), TaskScheduler.Default);
    }

    /// <summary>Logs a judged stop, finished or not, and starts the update if it counts.</summary>
    private void Conclude(BaseItem item, Guid userId, StopDecision stop, bool completed, PlaybackNotificationContext context, long stopped) {
        LogStop(item, userId, stop);
        // Leaving early is not worth a line for everyone.
        if (!completed && !stop.Verdict.Counts)
            return;
        CompletionTrigger trigger = stop.Verdict.Percent != null ? CompletionTrigger.Threshold : CompletionTrigger.Stop;
        if (SyncHelper.MediaShouldBeIgnored(item)) {
            _logger.LogDebug("Ignoring {ItemName}; it carries the ignore tag", item.Name);
            if (stop.Verdict.Counts)
                watches.MarkRecorded(userId, item.Id, stop.Decision.WatchId);
        } else if (stop.Decision.Recorded)
            LogDuplicate(item, CompletionTrigger.Stop);
        else if (Counts(item, stop))
            Start(item, userId, stop.Decision, trigger, context, stopped);
    }

    /// <summary>The watch's verdict. If measuring fails, Jellyfin's own completion decides, as it did before measuring.</summary>
    private StopDecision Judge(User user, BaseItem item, PlaybackStopEventArgs e) {
        try {
            return watches.Stop(user, item, PlaybackObservation.From(e, PlaybackEventKind.Stop), ChosenTarget(user.Id));
        } catch (Exception exception) {
            _logger.LogDebug(exception, "Could not measure the playback of {ItemName}; Jellyfin's completion decides", item.Name);
            return new StopDecision(new WatchVerdict(e.PlayedToCompletion, WatchRule.JellyfinNoPosition, 0, 0, 0),
                new PlaybackDecision(Guid.NewGuid(), e.PlayedToCompletion ? DecisionReason.Counted : DecisionReason.Unfinished) {
                    PositionTicks = e.PlaybackPositionTicks,
                    LedgerKey = PlaybackObservation.From(e, PlaybackEventKind.Stop).PlaySessionId
                });
        }
    }

    /// <summary>Whether the stop counts; one that does not is logged for everyone, not only with debug lines on, but once.</summary>
    private bool Counts(BaseItem item, StopDecision stop) {
        WatchVerdict verdict = stop.Verdict;
        if (verdict.Counts)
            return true;
        if (stop.Decision.Reason is not (DecisionReason.RepeatedStop or DecisionReason.HandedOff)) {
            _logger.LogInformation("Did not count {ItemName} as watched; playback reached {CreditedSeconds} s of the {RequiredSeconds} s needed",
                item.Name, Seconds(verdict.CreditedTicks), Seconds(verdict.RequiredTicks));
        }
        return false;
    }

    /// <summary>
    /// Asks the ledger; false drops a duplicate, such as the stop after the completion percentage was passed. Storage
    /// errors let it through, and enqueuing then reports them.
    /// </summary>
    private bool Admit(Guid userId, BaseItem item, string cycle, CompletionTrigger trigger, Guid operationId) {
        try {
            if (ledger.TryRecord(userId, item.Id, cycle, trigger, operationId))
                return true;
            LogDuplicate(item, trigger);
            return false;
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            _logger.LogDebug("Could not check the completion ledger for {ItemName}: {ErrorMessage}", item.Name, error.Message);
            return true;
        }
    }

    private void LogDuplicate(BaseItem item, CompletionTrigger trigger) {
        if (trigger == CompletionTrigger.Stop)
            _logger.LogDebug("Dropped a duplicate stop for {ItemName}, because this watch is already recorded", item.Name);
        else
            _logger.LogDebug("Dropped the update at the completion percentage for {ItemName}, because this watch is already recorded", item.Name);
    }

    /// <param name="counted">When the watch counted: the stop, or the report that passed the completion percentage.</param>
    private async Task RunPlayback(BaseItem item, Guid userId, PlaybackNotificationContext context, long counted, OperationContext operation) {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Started the playback update for {ItemName} {ElapsedMs} ms after watch {WatchId} counted", item.Name, LogText.ElapsedMs(counted), context.WatchId);
        var collector = new PlaybackOutcomeCollector(operation.Record, OperationKind.Playback);
        var pipeline = new SyncPipeline(libraryManager, loggerFactory, httpContextAccessor, serverApplicationHost, httpClientFactory, arm, animeList, memoryCache, _delayer) {
            WatchState = watchState,
            ClientOverride = ClientOverride
        };
        bool finished = false;
        try {
            await pipeline.Run(item, userId, true, collector, SyncUpdateSource.Playback, operation.CancellationToken);
            finished = true;
        } finally {
            // Only an update that finished queues retries, so a cancelled or failed one never says it will retry.
            if (finished)
                collector.NoteRetries(operation.SettleRetries());
            if (collector.HasConfirmedChange)
                manualMarks?.Supersede(userId, item.Id);
            discord?.Enqueue(SyncOperationSummary.Capture(item, userId, operation.OperationId, SyncNotificationTrigger.Playback, collector, context.SessionId));
            PlaybackNotificationPublisher.Publish(collector, context, userId, notifications, _logger);
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Finished the playback update for {ItemName} {ElapsedMs} ms after the watch counted; a toast is published only for a result worth showing", item.Name, LogText.ElapsedMs(counted));
        }
    }

    /// <summary>The user on the play session, or on the item and device when the client sent none.</summary>
    private static string ProgressSession(PlaybackProgressEventArgs e, Guid userId) =>
        $"{userId:N}/{(string.IsNullOrEmpty(e.PlaySessionId) ? $"{e.Item?.Id:N}/{e.DeviceId}" : e.PlaySessionId)}";

    /// <summary>Null stays null, so a position nobody reported is not logged as the start of the item.</summary>
    private static long? KnownSeconds(long? ticks) => ticks / TimeSpan.TicksPerSecond;

    private static long Seconds(long? ticks) => (ticks ?? 0) / TimeSpan.TicksPerSecond;
}
