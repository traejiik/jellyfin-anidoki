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
    private readonly PlaybackLibraries _libraries = new(libraryManager, animeList, loggerFactory.CreateLogger<PlaybackListener>());
    private readonly ConcurrentDictionary<Task, byte> _settling = new();
    private readonly ConcurrentDictionary<Guid, Refusal> _refused = new();
    private int _retrying;
    private bool _started;

    /// <summary>How long a stop waits for the item's segments, when they could make it count.</summary>
    internal TimeSpan SegmentWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The wait after the first refusal to record a watch. It doubles each time, so all the tries take about 85 minutes.</summary>
    internal static readonly TimeSpan RefusalWait = TimeSpan.FromSeconds(10);

    internal const int MaxRefusals = 10;

    /// <summary>The most watches kept waiting for the database.</summary>
    internal const int MaxRefused = 100;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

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
            await Settled().WaitAsync(cancellationToken);
            await watches.Flush().WaitAsync(cancellationToken);
        } catch (OperationCanceledException) {
            using IDisposable? label = _logger.Label("Shutdown");
            _logger.LogDebug("Jellyfin stopped before every unfinished episode was saved");
        }
    }

    /// <summary>Completes when the stops and refused watches being worked on have been judged or tried.</summary>
    internal Task Settled() => Task.WhenAll(_settling.Keys);

    private void PlaybackStarted(object? sender, PlaybackProgressEventArgs e) => Observe(e, PlaybackEventKind.Start);

    /// <summary>
    /// Says what began and when it counts: at the user's completion percentage, or at the stop and why, so a percentage that never
    /// fires can be traced from the log. The full watch ID and the user are only here; the lines after it carry the short ID.
    /// </summary>
    private void LogStart(BaseItem item, Guid userId, long? positionTicks, WatchIdentitySource client, Guid watchId, TrackerTarget target) {
        if (!_logger.IsEnabled(LogLevel.Debug))
            return;
        int? choice = Plugin.Instance?.PluginConfiguration?.UserConfig?.FirstOrDefault(config => config.UserId == userId)?.TrackerThresholdPercent;
        _logger.LogDebug("\"{ItemName}\" started at {Position}, {CountsAt} (ID {WatchId}, user {UserId})", item.Name, LogText.Position(positionTicks ?? 0),
            PlaybackDecisionText.CountsAt(target, client, item.RunTimeTicks is > 0, choice, watches.MaxResumePct), watchId, userId);
    }

    private void PlaybackProgressed(object? sender, PlaybackProgressEventArgs e) {
        Observe(e, PlaybackEventKind.Progress);
    }

    /// <summary>Feeds a start or progress report to each user's watch. A failure here never reaches Jellyfin.</summary>
    private void Observe(PlaybackProgressEventArgs e, PlaybackEventKind kind) {
        try {
            if (e.Item is BaseItem item && _libraries.Include(item, kind == PlaybackEventKind.Start, Clock.GetUtcNow()))
                Measure(e, item, kind);
        } catch (Exception exception) {
            _logger.LogDebug(exception, "Could not measure \"{ItemName}\", leaving the decision to Jellyfin", e.Item?.Name);
        }
        RetryRefused();
    }

    private void Measure(PlaybackProgressEventArgs e, BaseItem item, PlaybackEventKind kind) {
        var seen = PlaybackObservation.From(e, kind);
        foreach (User user in e.Users) {
            TrackerTarget target = ChosenTarget(user.Id);
            PlaybackDecision decision = watches.Observe(user, item, seen, target);
            using IDisposable? label = Label(decision.WatchId);
            if (kind == PlaybackEventKind.Start)
                LogStart(item, user.Id, e.PlaybackPositionTicks, seen.Strongest, decision.WatchId, decision.Target ?? target);
            if (kind == PlaybackEventKind.Progress)
                LogProgress(e, item, user.Id, decision);
            if (decision.Crossed)
                Crossed(e, item, user.Id, decision);
        }
    }

    /// <summary>Puts the watch's short ID before every line written until the result is disposed.</summary>
    private IDisposable? Label(Guid watchId) => _logger.Label("Playback", watchId);

    /// <summary>Where the watch is and why it counted or not yet: when that changes, and once a minute while it plays.</summary>
    private void LogProgress(PlaybackProgressEventArgs e, BaseItem item, Guid userId, PlaybackDecision decision) {
        if (!_logger.IsEnabled(LogLevel.Debug) || !_progressLines.ShouldLog(ProgressSession(e, userId), decision))
            return;
        _logger.LogDebug("\"{ItemName}\" at {Position}{Paused}, credited {Credited} of {Required} needed, {Reason}", item.Name, LogText.Position(decision.PositionTicks),
            decision.IsPaused ? ", paused" : "", LogText.Position(decision.CreditedTicks), LogText.Position(decision.TargetTicks), PlaybackDecisionText.Reason(decision.Reason));
    }

    /// <summary>One line for every stop, finished or not, so a watch never ends in the log without a reason. What was measured is stacked under it.</summary>
    private void LogStop(BaseItem item, Guid userId, StopDecision stop) {
        if (!_logger.IsEnabled(LogLevel.Debug))
            return;
        PlaybackDecision decision = stop.Decision;
        _logger.LogDebug("\"{ItemName}\" stopped at {Position}, {Reason}{Details}", item.Name, LogText.Position(decision.PositionTicks),
            PlaybackDecisionText.Reason(decision.Reason, stop.Verdict.Counts), PlaybackDecisionText.Details(stop, decision.Target ?? ChosenTarget(userId)));
    }

    private TrackerTarget ChosenTarget(Guid userId) {
        var configuration = Plugin.Instance?.PluginConfiguration;
        int? chosen = configuration?.UserConfig?.FirstOrDefault(config => config.UserId == userId)?.TrackerThresholdPercent;
        return TrackerThreshold.Resolve(chosen, configuration?.DefaultTrackerThresholdPercent, watches.MaxResumePct);
    }

    /// <summary>The watch passed the user's completion percentage: the trackers are updated now, while it plays.</summary>
    private void Crossed(PlaybackProgressEventArgs e, BaseItem item, Guid userId, PlaybackDecision decision) {
        if (SyncHelper.MediaShouldBeIgnored(item)) {
            LogIgnored(item);
            watches.MarkRecorded(userId, item.Id, decision.WatchId);
            return;
        }
        Start(item, userId, decision, CompletionTrigger.Threshold, PlaybackNotificationContext.Capture(item, e.Session));
    }

    private void LogIgnored(BaseItem item) => _logger.LogDebug("Ignoring \"{ItemName}\": has the ignore tag", item.Name);

    /// <summary>
    /// The playing user's run takes the toast's ID, so Undo on the toast names the stored operation. Anyone else in the
    /// same session gets a run of their own, because a stop shares one context across its users.
    /// </summary>
    internal static Guid RunId(PlaybackNotificationContext context, Guid userId) =>
        context.UserId == userId && context.OperationId != Guid.Empty ? context.OperationId : Guid.NewGuid();

    private void Start(BaseItem item, Guid userId, PlaybackDecision decision, CompletionTrigger trigger, PlaybackNotificationContext shared) =>
        Admit(new CountedWatch(item, userId, decision.WatchId, decision.LedgerKey ?? decision.WatchId.ToString("N"), trigger, shared with { WatchId = decision.WatchId },
            decision.PositionTicks, decision.AppliedPercent));

    /// <summary>
    /// Starts the update for a watch that counted, unless the ledger already has it. The ledger decides, so tries that overlap start
    /// one update. A watch the database refused stays unrecorded and is tried again (<see cref="RetryRefused"/>).
    /// </summary>
    private void Admit(CountedWatch watch) {
        (BaseItem item, Guid userId, Guid watchId, string cycle, CompletionTrigger trigger, PlaybackNotificationContext context, long? position, int? percent) = watch;
        using IDisposable? label = Label(watchId);
        var admission = runner.EnqueueOnce(userId, OperationKind.Playback, OperationSources.Describe(item), operation => RunPlayback(item, userId, context, operation),
            ledger.Once(userId, item.Id, cycle, trigger, watchId: watchId), RunId(context, userId), new RetrySubject(item.Id, OperationKind.Playback),
            LogLabel.Text("Playback", watchId));
        if (admission is OperationRunner.Admission.Unavailable(var error)) {
            Refuse(watch, error);
            return;
        }
        if (admission is OperationRunner.Admission.Duplicate)
            LogDuplicate(item, percent);
        else
            _logger.LogDebug("\"{ItemName}\" counted at {Position}", item.Name, LogText.Position(position));
        watches.MarkRecorded(userId, item.Id, watchId);
        if (_refused.TryRemove(watchId, out Refusal? refusal))
            _logger.LogInformation("Saved that \"{ItemName}\" counted, after {Count} tries", item.Name, refusal.Count + 1);
    }

    /// <summary>
    /// Keeps a watch the database refused, in memory only, and says so once. A stored watch is also found at the next start
    /// (<see cref="CompletionRequeue"/>); one the database never took cannot survive a restart.
    /// </summary>
    private void Refuse(CountedWatch watch, string error) {
        bool kept = _refused.ContainsKey(watch.WatchId);
        if (!kept && (_refused.Count >= MaxRefused || !watches.AwaitsRecording(watch.UserId, watch.Item.Id, watch.WatchId))) {
            _logger.LogWarning("Did not update {Subject}: AniDoki database unavailable ({ErrorMessage})", OperationSources.Quoted(watch.Item), error);
            return;
        }
        DateTimeOffset now = Clock.GetUtcNow();
        Refusal refusal = _refused.AddOrUpdate(watch.WatchId, _ => new Refusal(watch, 1, now + RefusalWait),
            (_, before) => new Refusal(watch, before.Count + 1, now + RefusalWait * (1 << Math.Min(before.Count, MaxRefusals))));
        if (refusal.Count >= MaxRefusals) {
            _refused.TryRemove(watch.WatchId, out _);
            _logger.LogWarning("Gave up saving that \"{ItemName}\" counted after {Count} tries: {ErrorMessage}", watch.Item.Name, refusal.Count, error);
        } else if (refusal.Count == 1)
            _logger.LogWarning("Could not save that \"{ItemName}\" counted, trying again during playback: {ErrorMessage}", watch.Item.Name, error);
        else
            _logger.LogDebug("Could not save that \"{ItemName}\" counted on try {Count}: {ErrorMessage}", watch.Item.Name, refusal.Count, error);
    }

    /// <summary>
    /// Tries the refused watches that are due, whichever item's event this is, since the user may have gone on to the next episode.
    /// On another thread, because a busy database can hold a try up for seconds and playback events must not wait.
    /// </summary>
    private void RetryRefused() {
        if (_refused.IsEmpty)
            return;
        DateTimeOffset now = Clock.GetUtcNow();
        List<CountedWatch> due = [.. _refused.Values.Where(refusal => refusal.DueUtc <= now).Select(refusal => refusal.Watch)];
        if (due.Count == 0 || Interlocked.Exchange(ref _retrying, 1) == 1)
            return;
        Track(Task.Run(() => {
            try {
                due.ForEach(RetryRefused);
            } finally {
                Volatile.Write(ref _retrying, 0);
            }
        }));
    }

    private void RetryRefused(CountedWatch watch) {
        try {
            if (watches.AwaitsRecording(watch.UserId, watch.Item.Id, watch.WatchId))
                Admit(watch);
            else
                _refused.TryRemove(watch.WatchId, out _);
        } catch (Exception exception) {
            using IDisposable? label = Label(watch.WatchId);
            LogNotStarted(exception, watch.Item);
        }
    }

    private void LogNotStarted(Exception exception, BaseItem? item) =>
        _logger.LogError(exception, "Could not start the tracker update for \"{ItemName}\"", item?.Name);

    /// <summary>A watch that counted, with what its update needs.</summary>
    /// <param name="PositionTicks">Where it counted, for the log.</param>
    /// <param name="Percent">The completion percentage it counted at; null when it counted at the stop.</param>
    private sealed record CountedWatch(BaseItem Item, Guid UserId, Guid WatchId, string Cycle, CompletionTrigger Trigger, PlaybackNotificationContext Context,
        long? PositionTicks, int? Percent);

    /// <param name="Count">How often the database refused it.</param>
    private sealed record Refusal(CountedWatch Watch, int Count, DateTimeOffset DueUtc);

    private void PlaybackStopped(object? sender, PlaybackStopEventArgs e) {
        try {
            foreach (User user in e.Users)
                _progressLines.Forget(ProgressSession(e, user.Id));
            if (e.Item is BaseItem item && e.Users.Count > 0 && _libraries.Include(item, false, Clock.GetUtcNow()))
                JudgeStop(e, item);
        } catch (Exception exception) {
            LogNotStarted(exception, e.Item);
        }
        RetryRefused();
    }

    private void JudgeStop(PlaybackStopEventArgs e, BaseItem item) {
        var context = PlaybackNotificationContext.Capture(item, e.Session);
        long stopped = Stopwatch.GetTimestamp();
        foreach (User user in e.Users) {
            StopDecision stop = Judge(user, item, e);
            if (stop.Unsettled is { } unsettled)
                Track(Settle(item, user, stop, unsettled, e.PlayedToCompletion, context, stopped));
            else
                Conclude(item, user.Id, stop, e.PlayedToCompletion, context);
        }
    }

    /// <summary>
    /// Waits a moment for the item's segments, on its own, so neither Jellyfin nor the next episode waits with it. Then the stop is
    /// judged with whatever is known. The notification context was taken at the stop, so it stays with this item.
    /// </summary>
    private async Task Settle(BaseItem item, User user, StopDecision stop, UnsettledStop unsettled, bool completed, PlaybackNotificationContext context, long stopped) {
        using IDisposable? label = Label(stop.Decision.WatchId);
        try {
            try {
                await unsettled.Segments.WaitAsync(SegmentWait);
            } catch (TimeoutException) {
                _logger.LogDebug("No skip markers for \"{ItemName}\" after {Duration}, judging the stop without them", item.Name, LogText.Since(stopped));
            }
            if (watches.Settle(user, item, stop) is { } settled)
                Conclude(item, user.Id, settled, completed, context);
            else
                _logger.LogDebug("Ignored a stop of \"{ItemName}\": still playing or already counted", item.Name);
        } catch (Exception exception) {
            LogNotStarted(exception, item);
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
    private void Conclude(BaseItem item, Guid userId, StopDecision stop, bool completed, PlaybackNotificationContext context) {
        using IDisposable? label = Label(stop.Decision.WatchId);
        LogStop(item, userId, stop);
        // Leaving early is not worth a line for everyone.
        if (!completed && !stop.Verdict.Counts)
            return;
        CompletionTrigger trigger = stop.Verdict.Percent != null ? CompletionTrigger.Threshold : CompletionTrigger.Stop;
        if (SyncHelper.MediaShouldBeIgnored(item)) {
            LogIgnored(item);
            if (stop.Verdict.Counts)
                watches.MarkRecorded(userId, item.Id, stop.Decision.WatchId);
        } else if (!stop.Decision.Recorded && Counts(item, stop)) // a recorded one said so in its stop line
            Start(item, userId, stop.Decision, trigger, context);
    }

    /// <summary>The watch's verdict. If measuring fails, Jellyfin's own completion decides, as it did before measuring.</summary>
    private StopDecision Judge(User user, BaseItem item, PlaybackStopEventArgs e) {
        try {
            return watches.Stop(user, item, PlaybackObservation.From(e, PlaybackEventKind.Stop), ChosenTarget(user.Id));
        } catch (Exception exception) {
            _logger.LogDebug(exception, "Could not measure \"{ItemName}\", leaving the decision to Jellyfin", item.Name);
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
            _logger.LogInformation("Did not count \"{ItemName}\": credited {Credited} of {Required} needed",
                item.Name, LogText.Position(verdict.CreditedTicks), LogText.Position(verdict.RequiredTicks));
        }
        return false;
    }

    /// <param name="percent">The completion percentage that was passed; null for a stop.</param>
    private void LogDuplicate(BaseItem item, int? percent) {
        if (percent is int passed)
            _logger.LogDebug("\"{ItemName}\" reached {ThresholdPercent}% again, already counted", item.Name, passed);
        else
            _logger.LogDebug("\"{ItemName}\" stopped again, already counted", item.Name);
    }

    private async Task RunPlayback(BaseItem item, Guid userId, PlaybackNotificationContext context, OperationContext operation) {
        var collector = new PlaybackOutcomeCollector(operation.Record, OperationKind.Playback);
        var pipeline = new SyncPipeline(libraryManager, loggerFactory, httpContextAccessor, serverApplicationHost, httpClientFactory, arm, animeList, memoryCache, _delayer) {
            WatchState = watchState,
            ClientOverride = ClientOverride,
            TrackerProgress = operation.NoteTracker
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
        }
    }

    /// <summary>The user on the play session, or on the item and device when the client sent none.</summary>
    private static string ProgressSession(PlaybackProgressEventArgs e, Guid userId) =>
        $"{userId:N}/{(string.IsNullOrEmpty(e.PlaySessionId) ? $"{e.Item?.Id:N}/{e.DeviceId}" : e.PlaySessionId)}";
}
