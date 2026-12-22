using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// Keeps one in-memory watch per (user, item, play session) and feeds it to <see cref="WatchEvaluator"/>. A watch
/// ends at its stop, or after <see cref="IdleLimit"/> without a report, and is never stored; only the completion the
/// listener records from its verdict is.
/// </summary>
public sealed class WatchTracker(TimeProvider clock, IServerConfigurationManager configuration, IUserDataManager userData) {
    /// <summary>Jellyfin's own watched percentage, the highest completion percentage a user can choose.</summary>
    public int MaxResumePct => configuration.Configuration.MaxResumePct;

    /// <summary>A watch with no report for this long is dropped.</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromHours(6);

    /// <summary>A stopped watch is remembered this long, so late reports and a repeated stop are recognised.</summary>
    public static readonly TimeSpan StoppedMemory = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<(Guid User, Guid Item, string Cycle), Entry> _watches = new();
    private readonly object _sweepLock = new();
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

    /// <summary>How many watches are held, stopped ones included.</summary>
    public int Count => _watches.Count;

    /// <summary>Adds a start or progress report. Reports with no position, and reports after the stop, are ignored.</summary>
    /// <param name="thresholdPercent">The user's chosen completion percentage (D3), or null for none; a choice the
    /// server's <c>MaxResumePct</c> no longer allows is ignored.</param>
    /// <returns>What the report meant; <see cref="PlaybackDecision.Crossed"/> the one time it takes the watch past the user's percentage.</returns>
    public PlaybackDecision Observe(User user, BaseItem item, string cycle, long? positionTicks, bool isPaused, bool isProgress, int? thresholdPercent = null) {
        DateTimeOffset now = clock.GetUtcNow();
        Sweep(now);
        int? percent = item.RunTimeTicks is > 0 ? TrackerThreshold.Effective(thresholdPercent, configuration.Configuration.MaxResumePct) : null;
        if (positionTicks is not long position)
            return new PlaybackDecision(Guid.Empty, DecisionReason.NoPosition) { IsPaused = isPaused, AppliedPercent = percent };
        var report = new WatchReport(position, isPaused, now);
        var entry = _watches.GetOrAdd((user.Id, item.Id, cycle), _ => new Entry { LastSeen = now });
        lock (entry) {
            WatchState? before = entry.State;
            if (entry.Verdict != null)
                return Explain(entry, before, before, DecisionReason.AfterStop, item, percent) with { PositionTicks = position, IsPaused = isPaused };
            entry.LastSeen = now;
            bool crossed = false;
            if (entry.State == null)
                entry.State = WatchEvaluator.Begin(report, SavedPosition(user, item), isProgress);
            else if (isProgress)
                (entry.State, crossed) = WatchEvaluator.Report(entry.State, report, item.RunTimeTicks, percent);
            DecisionReason reason = crossed ? DecisionReason.ReachedTarget
                : entry.State.ThresholdCrossed ? DecisionReason.AlreadyCounted
                : before == null ? DecisionReason.Began
                : percent == null ? DecisionReason.WaitingForExit
                : DecisionReason.BelowTarget;
            return Explain(entry, before, entry.State, reason, item, percent) with { PositionTicks = position, IsPaused = isPaused };
        }
    }

    /// <summary>Ends the watch and judges its stop. A repeated stop for the same watch gets the first verdict again.</summary>
    /// <param name="cycle">The play session, or null when the client sent none; the stop is then judged on its own.</param>
    public StopDecision Stop(User user, BaseItem item, string? cycle, long? positionTicks, bool playedToCompletion) {
        DateTimeOffset now = clock.GetUtcNow();
        Sweep(now);
        if (cycle == null)
            return Judge(new Entry());
        var entry = _watches.GetOrAdd((user.Id, item.Id, cycle), _ => new Entry { LastSeen = now });
        lock (entry) {
            entry.LastSeen = now;
            return Judge(entry);
        }

        StopDecision Judge(Entry watch) {
            WatchState? state = watch.State;
            WatchState? ended = state == null ? null : WatchEvaluator.End(state, positionTicks, now);
            if (watch.Verdict is { } first)
                return new StopDecision(first, Explain(watch, state, ended, DecisionReason.RepeatedStop, item, null, first) with { PositionTicks = positionTicks });
            WatchVerdict verdict = WatchEvaluator.Stop(state, positionTicks, now, playedToCompletion, Rules(item));
            watch.Verdict = verdict;
            DecisionReason reason = state is { ThresholdCrossed: true } ? DecisionReason.AlreadyCounted
                : verdict.Counts ? DecisionReason.Counted
                : verdict.Rule == WatchRule.NotPlayedToCompletion ? DecisionReason.Unfinished
                : DecisionReason.BelowTarget;
            return new StopDecision(verdict, Explain(watch, state, ended, reason, item, null, verdict) with { PositionTicks = positionTicks });
        }
    }

    /// <summary>The numbers behind a decision, from the watch as it was before the event and as it is after it.</summary>
    /// <param name="verdict">A stop's verdict. Its credit replaces the measured one when the stop position stood in for it.</param>
    private PlaybackDecision Explain(Entry entry, WatchState? before, WatchState? after, DecisionReason reason, BaseItem item, int? percent, WatchVerdict? verdict = null) {
        long? runtime = item.RunTimeTicks is long ticks and > 0 ? ticks : null;
        return new PlaybackDecision(entry.Id, reason) {
            LastPositionTicks = before?.LastTicks,
            ProgressReports = after?.ProgressReports ?? 0,
            PlayedTicks = after?.PlayedTicks ?? 0,
            SkippedTicks = after?.SkippedTicks ?? 0,
            RestoredTicks = after?.StartTicks ?? 0,
            AllowanceTicks = runtime is long allowed ? WatchEvaluator.Allowance(allowed) : 0,
            CreditedTicks = verdict is { Rule: WatchRule.StopPosition } ? verdict.CreditedTicks
                : after != null && runtime is long whole ? WatchEvaluator.Credited(after, whole) : 0,
            TargetTicks = runtime is long needed ? WatchEvaluator.Required(needed, percent ?? configuration.Configuration.MaxResumePct) : 0,
            AppliedPercent = percent
        };
    }

    private WatchRules Rules(BaseItem item) {
        var server = configuration.Configuration;
        return new WatchRules(item.RunTimeTicks, server.MaxResumePct, server.MinResumeDurationSeconds);
    }

    private long? SavedPosition(User user, BaseItem item) => userData.GetUserData(user, item)?.PlaybackPositionTicks;

    private void Sweep(DateTimeOffset now) {
        lock (_sweepLock) {
            if (now < _nextSweep)
                return;
            _nextSweep = now + SweepInterval;
        }
        foreach (KeyValuePair<(Guid User, Guid Item, string Cycle), Entry> pair in _watches) {
            Entry entry = pair.Value;
            bool expired;
            lock (entry)
                expired = now - entry.LastSeen >= (entry.Verdict != null ? StoppedMemory : IdleLimit);
            if (expired)
                _watches.TryRemove(pair);
        }
    }

    private sealed class Entry {
        /// <summary>Ties the watch's log lines together; made up here, so it says nothing about the session.</summary>
        public readonly Guid Id = Guid.NewGuid();
        public WatchState? State;
        public WatchVerdict? Verdict;
        public DateTimeOffset LastSeen;
    }
}
