using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// Keeps each user's watches of each item in memory and feeds them to <see cref="WatchEvaluator"/>. <see cref="WatchIdentity"/>
/// says which watch an event belongs to. An unfinished watch goes on after a stop and is dropped after <see cref="IdleLimit"/>
/// without a report. A watch that counted stays closed until playback really starts again (D14), so a player left paused cannot
/// count twice. Nothing here is stored; only the completion the listener records is.
/// </summary>
public sealed class WatchTracker(TimeProvider clock, IServerConfigurationManager configuration, IUserDataManager userData, PlaybackSegmentReader segments) {
    /// <summary>Jellyfin's own watched percentage, the highest completion percentage a user can choose.</summary>
    public int MaxResumePct => configuration.Configuration.MaxResumePct;

    /// <summary>An unfinished watch with no report for this long is dropped.</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromHours(6);

    /// <summary>
    /// How long a stop with nothing before it is remembered, so its repeat is recognised while the next watch of a client that
    /// only sends stops still counts. A closed watch is kept this long after its player has begun another.
    /// </summary>
    public static readonly TimeSpan StopMemory = TimeSpan.FromMinutes(10);

    /// <summary>A player that has sent nothing for this long is not playing (D13).</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(2);

    /// <summary>The most closed watches kept for one user; past it, the ones silent longest go.</summary>
    internal const int MaxClosedPerUser = 500;

    /// <summary>The most watches of one item kept for one user, so a client that keeps starting cannot fill the memory.</summary>
    internal const int MaxPerItem = 16;

    /// <summary>How a user's next watch treats skips. Everyone has the default until it is a setting (H8.8).</summary>
    internal Func<Guid, SeekPolicy> PolicyFor { get; init; } = _ => SeekPolicy.Default;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<(Guid User, Guid Item), ItemWatches> _items = new();
    private readonly object _sweepLock = new();
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

    /// <summary>How many watches are held, closed ones included.</summary>
    public int Count => _items.Values.Sum(item => {
        lock (item)
            return item.NewestFirst.Count;
    });

    /// <summary>Adds a start or progress report. A report with no position measures nothing, but a start still begins a new watch.</summary>
    /// <param name="thresholdPercent">The user's chosen completion percentage (D3), or null for none; a choice the
    /// server's <c>MaxResumePct</c> no longer allows is ignored, and so is any when only the device tells the player apart.</param>
    /// <returns>What the report meant; <see cref="PlaybackDecision.Crossed"/> the one time it takes the watch past the user's percentage.</returns>
    public PlaybackDecision Observe(User user, BaseItem item, PlaybackObservation seen, int? thresholdPercent = null) {
        DateTimeOffset now = clock.GetUtcNow();
        Sweep(now);
        if (seen.Strongest == WatchIdentitySource.None)
            return Unmeasured(DecisionReason.NoSession);
        if (seen.PositionTicks == null && seen.Kind != PlaybackEventKind.Start)
            return Unmeasured(DecisionReason.NoPosition);
        return Locked(user, item, now, watches => {
            WatchMatch match = WatchIdentity.Resolve(seen, now, watches.NewestFirst);
            Watch watch = match.Watch as Watch ?? Open(watches, PolicyFor(user.Id), seen, now, match.Reason);
            bool resumed = watch.Stopped && (seen.Kind == PlaybackEventKind.Start || seen.PlaySessionId is { } play && !watch.PlaySessions.Contains(play));
            watch.Learn(seen);
            watch.LastSeen = now;
            watch.StartSeen |= seen.Kind == PlaybackEventKind.Start;
            AskForSegments(watch, item, resumed);
            if (seen.PositionTicks is not long position)
                return Unmeasured(DecisionReason.NoPosition) with { WatchId = watch.Id, Identity = match.Source, Match = match.Reason };
            // Two players on one device could share a watch known only by that device, so its percentage waits for the stop.
            int? percent = item.RunTimeTicks is > 0 && match.Source != WatchIdentitySource.Device
                ? TrackerThreshold.Effective(thresholdPercent, configuration.Configuration.MaxResumePct) : null;
            WatchState? before = watch.State;
            SkipRules skips = watch.SkipsNow();
            DecisionReason reason = watch.CountedElsewhere ? DecisionReason.CountedElsewhere
                : watch is { Finished: true, Stopped: true } ? DecisionReason.AfterStop : Measure(position, percent);
            watch.ReportedSinceStop = true;
            return Explain(watch, before, watch.State, reason, item, skips, percent) with {
                PositionTicks = position,
                IsPaused = seen.IsPaused,
                Identity = match.Source,
                Match = match.Reason
            };

            DecisionReason Measure(long ticks, int? target) {
                var report = new WatchReport(ticks, seen.IsPaused, now);
                bool crossed = false;
                if (before == null)
                    // What was watched before an item counted is spent: the rest of it, or a replay, has to be watched itself.
                    watch.State = WatchEvaluator.Begin(report, watch.FollowsFinished ? null : SavedPosition(user, item), seen.Kind == PlaybackEventKind.Progress);
                else if (seen.Kind == PlaybackEventKind.Progress)
                    (watch.State, crossed) = WatchEvaluator.Report(before, report, item.RunTimeTicks, target, skips);
                watch.Moved |= before?.LastTicks != watch.State!.LastTicks;
                watch.LastTicks = watch.State.LastTicks;
                watch.LastPaused = seen.IsPaused;
                if (seen is { Kind: PlaybackEventKind.Progress, IsPaused: false })
                    watch.Stopped = false;
                if (crossed)
                    Finish(watches, watch, now);
                return crossed ? DecisionReason.ReachedTarget
                    : watch.State.ThresholdCrossed ? DecisionReason.AlreadyCounted
                    : before == null ? DecisionReason.Began
                    : target == null ? DecisionReason.WaitingForExit
                    : DecisionReason.BelowTarget;
            }
        });

        PlaybackDecision Unmeasured(DecisionReason reason) =>
            new(Guid.Empty, reason) { PositionTicks = seen.PositionTicks, IsPaused = seen.IsPaused, Identity = seen.Strongest };
    }

    /// <summary>
    /// Judges a stop. A repeated stop gets the first verdict again: always once the watch counted, and otherwise until the
    /// player has moved. A stop with no identifier at all is judged on its own, and remembered only to recognise its repeat.
    /// </summary>
    public StopDecision Stop(User user, BaseItem item, PlaybackObservation seen) {
        DateTimeOffset now = clock.GetUtcNow();
        Sweep(now);
        return Locked(user, item, now, watches => {
            WatchMatch match = WatchIdentity.Resolve(seen, now, watches.NewestFirst);
            Watch watch = match.Watch as Watch ?? Open(watches, PolicyFor(user.Id), seen, now, match.Reason);
            watch.Learn(seen);
            watch.LastSeen = now;
            WatchState? before = watch.State;
            SkipRules skips = watch.SkipsNow();
            WatchState? ended = before == null ? null : WatchEvaluator.End(before, seen.PositionTicks, now, skips);
            bool moved = watch.Moved || ended?.LastTicks > before?.LastTicks;
            bool repeats = watch.Verdict != null && (watch.Finished || !moved && watch.StoppedCompleted == seen.PlayedToCompletion);
            WatchVerdict verdict = repeats ? watch.Verdict!
                : WatchEvaluator.Stop(before, seen.PositionTicks, now, seen.PlayedToCompletion, Rules(item, skips), !watch.FollowsWatchOnPlayer);
            DecisionReason reason = watch.CountedElsewhere ? DecisionReason.CountedElsewhere
                : repeats ? DecisionReason.RepeatedStop
                : watch.Finished ? DecisionReason.AlreadyCounted
                : verdict.Counts ? DecisionReason.Counted
                : verdict.Rule == WatchRule.NotPlayedToCompletion ? DecisionReason.Unfinished
                : DecisionReason.BelowTarget;
            PlaybackDecision decision = Explain(watch, before, ended, reason, item, skips, null, verdict) with {
                PositionTicks = seen.PositionTicks,
                Identity = match.Source,
                Match = match.Reason
            };

            watch.Verdict = verdict;
            watch.StoppedCompleted = seen.PlayedToCompletion;
            // Nothing is known about the time until the next report, so it is treated as a pause. A stop behind the last
            // position is Jellyfin's, at the last place the client reported, and takes nothing back.
            if (before != null)
                watch.State = (ended!.LastTicks >= before.LastTicks ? ended : before) with { LastPaused = true, LastAt = now };
            watch.LastTicks = watch.State?.LastTicks ?? seen.PositionTicks;
            watch.LastPaused = true;
            watch.Stopped = true;
            watch.ReportedSinceStop = false;
            watch.Moved = false;
            if (verdict.Counts && !watch.Finished)
                Finish(watches, watch, now);
            return new StopDecision(verdict, decision);
        });
    }

    /// <summary>
    /// Notes that the watch's completion is in the ledger, so nothing later in it asks again. Not left to the ledger alone,
    /// because unplaying an item clears its rows while the old player may still be open.
    /// </summary>
    public void MarkRecorded(Guid userId, Guid itemId, Guid watchId) {
        if (!_items.TryGetValue((userId, itemId), out ItemWatches? watches))
            return;
        lock (watches) {
            if (watches.NewestFirst.Find(watch => watch.Id == watchId) is { } watch)
                watch.Recorded = true;
        }
    }

    /// <summary>Test seam: the watch's segments, or null when they were not asked for.</summary>
    internal Task<PlaybackSegments>? SegmentsOf(Guid userId, Guid itemId, Guid watchId) {
        if (!_items.TryGetValue((userId, itemId), out ItemWatches? watches))
            return null;
        lock (watches)
            return watches.NewestFirst.Find(watch => watch.Id == watchId)?.Segments;
    }

    /// <summary>
    /// Asks for the segments of what the watch plays: once, and again when it resumes or changes version. Another thread does the
    /// asking, because Jellyfin reads its database before it returns and playback events must not wait for that.
    /// </summary>
    /// <param name="resumed">The player had stopped, and this report starts it again or comes from a new play session.</param>
    private void AskForSegments(Watch watch, BaseItem item, bool resumed) {
        if (watch.Finished || !watch.Policy.RecogniseSegments || item is not Video || item.RunTimeTicks is not > 0)
            return;
        Guid? version = Guid.TryParse(watch.MediaSourceId, out Guid source) && source != item.Id ? source : null;
        if (watch.Segments != null && !resumed && watch.SegmentVersion == version)
            return;
        if (watch.SegmentVersion != version)
            watch.Marked = TickRanges.Empty;
        watch.SegmentVersion = version;
        watch.Segments = Task.Run(() => segments.ReadAsync(item, version));
    }

    private static Watch Open(ItemWatches watches, SeekPolicy policy, PlaybackObservation seen, DateTimeOffset now, WatchMatchReason reason) {
        List<Watch> known = watches.NewestFirst;
        // The play session is the key of its first watch, so a server restart in the middle of that watch still finds its row.
        string? play = reason == WatchMatchReason.StartedAgain ? null : seen.PlaySessionId;
        var opened = new Watch(now, play) {
            Policy = policy,
            FollowsFinished = known.Count > 0 && known[0].Finished && !watches.ForgotPartial,
            FollowsWatchOnPlayer = known.Exists(watch => watch is { Finished: true, State: not null } && WatchIdentity.SamePlayer(watch, seen))
        };
        known.Insert(0, opened);
        if (known.Count > MaxPerItem)
            known.Remove(known.Skip(1).MinBy(watch => watch.LastSeen)!);
        return opened;
    }

    /// <summary>The watch counted. The user's other watches of the item that are not playing are closed with it (D15).</summary>
    private static void Finish(ItemWatches watches, Watch counted, DateTimeOffset now) {
        counted.Finished = true;
        watches.ForgotPartial = false;
        foreach (Watch other in watches.NewestFirst) {
            if (other.Finished || !(other.Stopped || other.LastPaused || now - other.LastSeen >= QuietPeriod))
                continue;
            other.Finished = true;
            other.Stopped = true;
            other.Recorded = true;
            other.CountedElsewhere = true;
            other.Verdict ??= new WatchVerdict(false, WatchRule.NotPlayedToCompletion, 0, 0, other.State?.ProgressReports ?? 0);
        }
    }

    /// <summary>The numbers behind a decision, from the watch as it was before the event and as it is after it.</summary>
    /// <param name="verdict">A stop's verdict. Its credit replaces the measured one when the stop position stood in for it.</param>
    private PlaybackDecision Explain(Watch watch, WatchState? before, WatchState? after, DecisionReason reason, BaseItem item, SkipRules skips, int? percent, WatchVerdict? verdict = null) {
        long? runtime = item.RunTimeTicks is long ticks and > 0 ? ticks : null;
        return new PlaybackDecision(watch.Id, reason) {
            LedgerKey = watch.Key,
            Recorded = watch.Recorded,
            LastPositionTicks = before?.LastTicks,
            ProgressReports = after?.ProgressReports ?? 0,
            PlayedTicks = after?.Played.Length ?? 0,
            SkippedTicks = after?.Skipped.Except(skips.Marked).Length ?? 0,
            RecognisedTicks = after?.Skipped.Intersect(skips.Marked).Length ?? 0,
            RestoredTicks = after?.Restored.Length ?? 0,
            AllowanceTicks = runtime is long allowed ? skips.Policy.Allowance(allowed) : 0,
            CreditedTicks = verdict is { Rule: WatchRule.StopPosition } ? verdict.CreditedTicks
                : after != null && runtime is long whole ? WatchEvaluator.Credited(after, whole, skips) : 0,
            TargetTicks = runtime is long needed ? WatchEvaluator.Required(needed, percent ?? configuration.Configuration.MaxResumePct) : 0,
            AppliedPercent = percent
        };
    }

    private WatchRules Rules(BaseItem item, SkipRules skips) {
        var server = configuration.Configuration;
        return new WatchRules(item.RunTimeTicks, server.MaxResumePct, server.MinResumeDurationSeconds, skips);
    }

    private long? SavedPosition(User user, BaseItem item) => userData.GetUserData(user, item)?.PlaybackPositionTicks;

    /// <summary>Runs one event at a time for a user's watches of an item, after dropping the ones that have expired.</summary>
    private T Locked<T>(User user, BaseItem item, DateTimeOffset now, Func<ItemWatches, T> change) {
        while (true) {
            ItemWatches watches = _items.GetOrAdd((user.Id, item.Id), _ => new ItemWatches());
            lock (watches) {
                // The sweep removed it between the lookup and the lock.
                if (watches.Removed)
                    continue;
                watches.Expire(now);
                return change(watches);
            }
        }
    }

    private void Sweep(DateTimeOffset now) {
        lock (_sweepLock) {
            if (now < _nextSweep)
                return;
            _nextSweep = now + SweepInterval;
        }
        var closed = new Dictionary<Guid, List<(DateTimeOffset LastSeen, ItemWatches Item, Watch Watch)>>();
        foreach (KeyValuePair<(Guid User, Guid Item), ItemWatches> pair in _items) {
            ItemWatches watches = pair.Value;
            lock (watches) {
                watches.Expire(now);
                if (watches.NewestFirst.Count == 0) {
                    watches.Removed = true;
                    _items.TryRemove(pair);
                    continue;
                }
                foreach (Watch watch in watches.NewestFirst.Where(watch => watch.Finished)) {
                    if (!closed.TryGetValue(pair.Key.User, out var kept))
                        closed[pair.Key.User] = kept = [];
                    kept.Add((watch.LastSeen, watches, watch));
                }
            }
        }
        foreach (var kept in closed.Values.Where(kept => kept.Count > MaxClosedPerUser)) {
            foreach (var (_, watches, watch) in kept.OrderBy(entry => entry.LastSeen).Take(kept.Count - MaxClosedPerUser)) {
                lock (watches)
                    watches.NewestFirst.Remove(watch);
            }
        }
    }

    /// <summary>One user's watches of one item, the newest first. It is its own lock.</summary>
    private sealed class ItemWatches {
        public readonly List<Watch> NewestFirst = [];
        public bool Removed;

        /// <summary>An unfinished watch that began after the last one that counted has expired, so the position Jellyfin saved is its.</summary>
        public bool ForgotPartial;

        public void Expire(DateTimeOffset now) {
            for (int index = NewestFirst.Count - 1; index >= 0; index--) {
                Watch watch = NewestFirst[index];
                bool begunAgain = (watch.SessionId ?? watch.DeviceId) != null
                    && NewestFirst.Take(index).Any(newer => newer.SessionId == watch.SessionId && newer.DeviceId == watch.DeviceId);
                TimeSpan? limit = watch is { State: null, StartSeen: false } ? StopMemory
                    : !watch.Finished ? IdleLimit
                    : begunAgain ? StopMemory : null;
                if (!(now - watch.LastSeen >= limit))
                    continue;
                if (watch is { Finished: false, State.ShowsViewing: true } && !NewestFirst.Take(index).Any(newer => newer.Finished))
                    ForgotPartial = true;
                NewestFirst.RemoveAt(index);
            }
        }
    }

    private sealed class Watch : KnownWatch {
        public Watch(DateTimeOffset beganAt, string? key) : base(beganAt) => Key = key ?? Id.ToString("N");

        /// <summary>Ties the watch's log lines together; made up here, so it says nothing about the session.</summary>
        public Guid Id { get; } = Guid.NewGuid();

        /// <summary>What the ledger knows the watch by. It never changes, whatever identifiers the watch learns later.</summary>
        public string Key { get; }

        /// <summary>It began when the newest watch of the item had counted, so the position Jellyfin saved belongs to that one.</summary>
        public bool FollowsFinished { get; init; }

        /// <summary>This player has reported a finished watch before, so a stop with no reports proves nothing.</summary>
        public bool FollowsWatchOnPlayer { get; init; }

        public WatchState? State { get; set; }

        /// <summary>How this watch treats skips, from when it began.</summary>
        public required SeekPolicy Policy { get; init; }

        /// <summary>The policy with the markers known by now. Those from an earlier lookup stay until a newer one succeeds.</summary>
        public SkipRules SkipsNow() {
            if (Segments is { IsCompletedSuccessfully: true } read && !ReferenceEquals(read.Result, PlaybackSegments.Unread))
                Marked = read.Result.Ranges;
            return new SkipRules(Policy, Marked);
        }

        public TickRanges Marked { get; set; } = TickRanges.Empty;

        /// <summary>The segments of what is playing, or null before they were asked for.</summary>
        public Task<PlaybackSegments>? Segments { get; set; }

        /// <summary>The version <see cref="Segments"/> belongs to; null is the item itself.</summary>
        public Guid? SegmentVersion { get; set; }

        public WatchVerdict? Verdict { get; set; }

        /// <summary>Whether the last stop said Jellyfin counted the item as played.</summary>
        public bool StoppedCompleted { get; set; }

        /// <summary>The position changed since the last stop.</summary>
        public bool Moved { get; set; }

        /// <summary>Another watch of the item counted and closed this one.</summary>
        public bool CountedElsewhere { get; set; }

        /// <summary>The ledger has the watch's completion, or never needs it.</summary>
        public bool Recorded { get; set; }
    }
}
