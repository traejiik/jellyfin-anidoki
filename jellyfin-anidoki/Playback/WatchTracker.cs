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
/// Keeps each user's watches of each item and feeds them to <see cref="WatchEvaluator"/>. <see cref="WatchIdentity"/> says which
/// watch an event belongs to. An unfinished watch goes on after a stop, and a later watch of the item takes over what it
/// covered, on any device (D13). A watch that counted stays closed until playback really starts again (D14), so a player left
/// paused cannot count twice. Both are stored (<see cref="WatchCheckpointWriter"/>), so they survive a restart; an item is
/// in memory only while its players report.
/// </summary>
public sealed class WatchTracker(TimeProvider clock, IServerConfigurationManager configuration, IUserDataManager userData, PlaybackSegmentReader segments,
    WatchCheckpointWriter checkpoints) {
    /// <summary>Jellyfin's own watched percentage, the highest completion percentage a user can choose.</summary>
    public int MaxResumePct => configuration.Configuration.MaxResumePct;

    /// <summary>An item none of whose players has reported for this long leaves the memory.</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromHours(6);

    /// <summary>
    /// How long a stop with nothing before it is remembered, so its repeat is recognised while the next watch of a client that
    /// only sends stops still counts. A closed watch is kept this long after its player has begun another.
    /// </summary>
    public static readonly TimeSpan StopMemory = TimeSpan.FromMinutes(10);

    /// <summary>A player that has sent nothing for this long is not playing (D13).</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(2);

    /// <summary>How often the progress of a playing watch is stored. A pause and a stop store it at once.</summary>
    public static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);

    /// <summary>The most watches of one item kept for one user, so a client that keeps starting cannot fill the memory.</summary>
    internal const int MaxPerItem = 16;

    /// <summary>How a user's next watch treats skips. A watch keeps the policy it began with.</summary>
    internal Func<Guid, SeekPolicy> PolicyFor { get; init; } = userId => SeekPolicy.ForUser(Plugin.Instance?.PluginConfiguration, userId);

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
    /// <param name="target">When the user's trackers are updated now. A watch keeps the one it began with, except that a percentage the
    /// server's <c>MaxResumePct</c> no longer allows is ignored. When only the device tells the player apart it waits for the stop.</param>
    /// <returns>What the report meant; <see cref="PlaybackDecision.Crossed"/> the one time it takes the watch past the user's percentage.</returns>
    public PlaybackDecision Observe(User user, BaseItem item, PlaybackObservation seen, TrackerTarget? target = null) {
        DateTimeOffset now = clock.GetUtcNow();
        Sweep(now);
        if (seen.Strongest == WatchIdentitySource.None)
            return Unmeasured(DecisionReason.NoSession);
        if (seen.PositionTicks == null && seen.Kind != PlaybackEventKind.Start)
            return Unmeasured(DecisionReason.NoPosition);
        return Locked(user, item, now, watches => {
            bool playing = !seen.IsPaused && !seen.IsAutomated;
            WatchMatch match = WatchIdentity.Resolve(seen, now, watches.NewestFirst);
            Watch watch = match.Watch as Watch ?? Open(watches, PolicyFor(user.Id), seen, now, match.Reason);
            // Another watch went on from here, and now this player plays again: that is a watch of its own, never joined back.
            if (playing && watch is { HandedOff: true, Finished: false })
                watch = Open(watches, PolicyFor(user.Id), seen, now, match.Reason);
            bool resumed = watch.Stopped && (seen.Kind == PlaybackEventKind.Start || seen.PlaySessionId is { } play && !watch.PlaySessions.Contains(play));
            watch.Learn(seen, item);
            watch.LastSeen = now;
            watch.StartSeen |= seen.Kind == PlaybackEventKind.Start;
            watch.Target ??= target ?? TrackerTarget.OnExit;
            AskForSegments(watch, item, resumed);
            if (seen.PositionTicks is not long position)
                return Unmeasured(DecisionReason.NoPosition) with { WatchId = watch.Id, Identity = match.Source, Match = match.Reason, Target = watch.Target };
            int? percent = item.RunTimeTicks is > 0 ? PercentOf(watch) : null;
            if (!seen.IsAutomated) {
                watch.DropGuesses();
                watch.EndSilence(playedOn: seen.PlaySessionId != null && !resumed);
            }
            WatchState? before = watch.State;
            SkipRules skips = watch.SkipsNow();
            DecisionReason reason = watch.CountedElsewhere ? DecisionReason.CountedElsewhere
                : watch is { Finished: true, Stopped: true } ? DecisionReason.AfterStop
                : watch.HandedOff ? DecisionReason.HandedOff : Measure(position);
            watch.ReportedSinceStop = true;
            return Explain(watch, before, watch.State, reason, item, skips, percent) with {
                PositionTicks = position,
                IsPaused = seen.IsPaused,
                Identity = match.Source,
                Match = match.Reason
            };

            DecisionReason Measure(long ticks) {
                // Two players on one device could share a watch known only by that device, so its percentage waits for the stop.
                int? live = match.Source != WatchIdentitySource.Device ? percent : null;
                var report = new WatchReport(ticks, seen.IsPaused, now);
                bool crossed = false;
                if (before == null) {
                    // What was watched before an item counted is spent: the rest of it, or a replay, has to be watched itself.
                    // And where it is known what an earlier watch covered, Jellyfin's position says nothing more.
                    bool useSaved = !watch.FollowsFinished && watch.Covered == null && !watches.Before(watch).Any();
                    watch.State = WatchEvaluator.Begin(report, useSaved ? SavedPosition(user, item) : null, seen.Kind == PlaybackEventKind.Progress);
                    if (watch.Covered is { } covered)
                        watch.State = WatchEvaluator.Restore(watch.State, covered);
                }
                WatchState state = watch.State!;
                if (playing)
                    state = TakeOver(watches, watch, state, now);
                if (before != null && seen.Kind == PlaybackEventKind.Progress)
                    (state, crossed) = WatchEvaluator.Report(state, report, item.RunTimeTicks, seen.IsAutomated ? null : live, skips);
                watch.State = state;
                watch.Moved |= before?.LastTicks != state.LastTicks;
                watch.LastTicks = state.LastTicks;
                watch.LastPaused = seen.IsPaused;
                if (!seen.IsAutomated)
                    Keep(watches, watch, state, playing, before is { LastPaused: false } && seen.IsPaused, now);
                // A report that crossed with the stop, or that Jellyfin made up, does not start the player again.
                bool late = watch.StoppedAt is { } stopped && now - stopped < WatchEvaluator.OutOfOrderWindow && ticks <= watch.StopTicks;
                if (playing && seen.Kind == PlaybackEventKind.Progress && !late) {
                    watch.Stopped = false;
                    watch.Unsettled = null;
                }
                if (crossed) {
                    // An earlier stop's verdict is out of date now that the watch counted.
                    watch.Verdict = null;
                    Finish(watches, watch, now);
                }
                return crossed ? DecisionReason.ReachedTarget
                    : state.ThresholdCrossed ? DecisionReason.AlreadyCounted
                    : before == null ? DecisionReason.Began
                    : live is not int needed ? DecisionReason.WaitingForExit
                    : seen.IsAutomated && WatchEvaluator.Reaches(state, item.RunTimeTicks!.Value, needed, skips) ? DecisionReason.Unconfirmed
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
    /// <param name="target">When the user's trackers are updated now, for a watch that only its stop shows.</param>
    /// <returns>The decision. One with <see cref="StopDecision.Unsettled"/> is final only after <see cref="Settle"/>.</returns>
    public StopDecision Stop(User user, BaseItem item, PlaybackObservation seen, TrackerTarget? target = null) {
        DateTimeOffset now = clock.GetUtcNow();
        Sweep(now);
        return Locked(user, item, now, watches => {
            WatchMatch match = WatchIdentity.Resolve(seen, now, watches.NewestFirst);
            Watch watch = match.Watch as Watch ?? Open(watches, PolicyFor(user.Id), seen, now, match.Reason);
            watch.Learn(seen, item);
            watch.LastSeen = now;
            watch.Target ??= target ?? TrackerTarget.OnExit;
            bool segmentsKnown = watch.Segments is { IsCompleted: true };
            SkipRules skips = watch.SkipsNow();
            if (watch is { HandedOff: true, Finished: false }) {
                watch.Stopped = true;
                watch.LastPaused = true;
                watch.ReportedSinceStop = false;
                var none = new WatchVerdict(false, WatchRule.NotPlayedToCompletion, 0, 0, watch.State?.ProgressReports ?? 0);
                return new StopDecision(none, Explain(watch, watch.State, watch.State, DecisionReason.HandedOff, item, skips, null, none) with {
                    PositionTicks = seen.PositionTicks,
                    Identity = match.Source,
                    Match = match.Reason
                });
            }
            watch.DropGuesses();
            if (watch.State is { } state && watch.LastPlayed != null)
                watch.State = TakeOver(watches, watch, state, now);
            else if (watch is { State: null, Finished: false, Covered: { } covered } && seen.PositionTicks is long final)
                watch.State = WatchEvaluator.Restore(WatchEvaluator.Begin(new WatchReport(final, true, now), null), covered);
            WatchState? before = watch.State;
            WatchState? ended = before == null ? null : WatchEvaluator.End(before, seen.PositionTicks, now, skips);
            bool moved = watch.Moved || ended?.LastTicks > before?.LastTicks;
            bool repeats = watch.Verdict != null && (watch.Finished || !moved && watch.StoppedCompleted == seen.PlayedToCompletion);
            bool trusts = !watch.FollowsWatchOnPlayer && !watch.GoesOnFromEarlier;
            WatchVerdict verdict = repeats ? watch.Verdict! : Judge(skips);
            if (!repeats) {
                watch.Unsettled = null;
                // Everything skipped may yet turn out to be an opening or ending. Ask only when that would make the difference.
                if (!verdict.Counts && !segmentsKnown && before != null && ended!.Skipped.Length > 0 && Judge(new SkipRules(watch.Policy, ended.Skipped)).Counts) {
                    AskForSegments(watch, item, false);
                    if (watch.Segments is { } reading)
                        watch.Unsettled = new UnsettledStop(reading, before, seen, now, trusts);
                }
            }
            DecisionReason reason = watch.CountedElsewhere ? DecisionReason.CountedElsewhere
                : repeats ? DecisionReason.RepeatedStop
                : watch.Finished ? DecisionReason.AlreadyCounted
                : Outcome(verdict);
            PlaybackDecision decision = Explain(watch, before, ended, reason, item, skips, verdict.Percent, verdict) with {
                PositionTicks = seen.PositionTicks,
                Identity = match.Source,
                Match = match.Reason
            };

            watch.Verdict = verdict;
            watch.StoppedCompleted = seen.PlayedToCompletion;
            // Jellyfin itself stops a player it has not heard from, and only then leaves out the play session. It may still be playing.
            watch.SilentSince = seen.PlaySessionId == null && watch.PlaySessions.Count > 0 && before is { LastPaused: false } ? before.LastAt : null;
            // Nothing is known about the time until the next report, so it is treated as a pause. A stop behind the last
            // position is Jellyfin's, at the last place the client reported, and takes nothing back.
            if (before != null) {
                bool reached = ended!.LastTicks >= before.LastTicks;
                watch.State = (reached ? ended : before) with { LastPaused = true, LastAt = now };
                watch.Confirmed = watch.State;
                watch.ConfirmedTicks = watch.State.LastTicks;
                if (reached)
                    watch.Cover(watch.State);
            }
            watch.LastTicks = watch.State?.LastTicks ?? seen.PositionTicks;
            watch.LastPaused = true;
            watch.Stopped = true;
            watch.StoppedAt = now;
            watch.StopTicks = watch.LastTicks;
            watch.ReportedSinceStop = false;
            watch.Moved = false;
            if (verdict.Counts && !watch.Finished)
                Finish(watches, watch, now);
            else if (watch.Unsaved)
                Save(watches, watch, now);
            return new StopDecision(verdict, decision, repeats ? null : watch.Unsettled);

            WatchVerdict Judge(SkipRules rules) => WatchEvaluator.Stop(before, seen.PositionTicks, now, seen.PlayedToCompletion, Rules(watch, item, rules), trusts);
        });
    }

    /// <summary>
    /// Judges an unsettled stop for good, with the segments that are known by now. What the player did since does not matter,
    /// unless the watch went on, was counted or was handed over: then this stop decides nothing any more.
    /// </summary>
    /// <returns>The final decision, or null when the stop no longer decides.</returns>
    public StopDecision? Settle(User user, BaseItem item, StopDecision stop) {
        DateTimeOffset now = clock.GetUtcNow();
        return Locked(user, item, now, watches => {
            if (stop.Unsettled is not { } end || watches.NewestFirst.Find(known => ReferenceEquals(known.Unsettled, end)) is not { } watch)
                return null;
            watch.Unsettled = null;
            SkipRules skips = watch.SkipsNow();
            WatchVerdict verdict = WatchEvaluator.Stop(end.Before, end.Seen.PositionTicks, end.At, end.Seen.PlayedToCompletion, Rules(watch, item, skips), end.TrustsPosition);
            WatchState ended = WatchEvaluator.End(end.Before, end.Seen.PositionTicks, end.At, skips);
            watch.Verdict = verdict;
            if (verdict.Counts)
                Finish(watches, watch, now);
            return new StopDecision(verdict, Explain(watch, end.Before, ended, Outcome(verdict), item, skips, verdict.Percent, verdict) with {
                PositionTicks = end.Seen.PositionTicks,
                Identity = stop.Decision.Identity,
                Match = stop.Decision.Match
            });
        });
    }

    private static DecisionReason Outcome(WatchVerdict verdict) => verdict.Counts ? DecisionReason.Counted
        : verdict.Rule == WatchRule.NotPlayedToCompletion ? DecisionReason.Unfinished
        : DecisionReason.BelowTarget;

    /// <summary>The percentage the watch began with, or null when there was none or the server no longer allows it.</summary>
    private int? PercentOf(Watch watch) => TrackerThreshold.Effective(watch.Target?.Percent, configuration.Configuration.MaxResumePct);

    /// <summary>
    /// Notes that the watch's completion is in the ledger, so nothing later in it asks again. Not left to the ledger alone,
    /// because unplaying an item clears its rows while the old player may still be open.
    /// </summary>
    public void MarkRecorded(Guid userId, Guid itemId, Guid watchId) {
        if (!_items.TryGetValue((userId, itemId), out ItemWatches? watches))
            return;
        lock (watches) {
            if (watches.NewestFirst.Find(watch => watch.Id == watchId) is not { } watch)
                return;
            watch.Recorded = true;
            Save(watches, watch, clock.GetUtcNow());
        }
    }

    /// <summary>
    /// Whether the watch counted and its completion is still not in the ledger. False once the user marked the item unwatched, or
    /// when the watch is no longer in memory.
    /// </summary>
    public bool AwaitsRecording(Guid userId, Guid itemId, Guid watchId) {
        if (!_items.TryGetValue((userId, itemId), out ItemWatches? watches))
            return false;
        lock (watches)
            return watches.NewestFirst.Exists(watch => watch.Id == watchId && watch is { Finished: true, Recorded: false });
    }

    /// <summary>The user marked the item unwatched: what they had seen of it is forgotten, except by a player that is playing it now.</summary>
    public void ForgetUnfinished(Guid userId, Guid itemId) {
        var change = new CheckpointChange.ForgetUnfinished(userId, itemId);
        if (!_items.TryGetValue((userId, itemId), out ItemWatches? watches)) {
            checkpoints.Add(change);
            return;
        }
        DateTimeOffset now = clock.GetUtcNow();
        lock (watches) {
            watches.NewestFirst.RemoveAll(watch => !watch.Finished && !watch.IsPlaying(now));
            checkpoints.Add(change);
            // One that counted but could not be recorded yet must not update the trackers after this.
            foreach (Watch watch in watches.NewestFirst.Where(watch => watch is { Finished: true, Recorded: false })) {
                watch.Recorded = true;
                Save(watches, watch, now);
            }
            foreach (Watch watch in watches.NewestFirst.Where(watch => watch is { Finished: false, Covered: not null }))
                Save(watches, watch, now);
        }
    }

    /// <summary>The user was deleted.</summary>
    public void ForgetUser(Guid userId) => Forget(key => key.User == userId, new CheckpointChange.ForgetUser(userId));

    /// <summary>The item left the library.</summary>
    public void ForgetItem(Guid itemId) => Forget(key => key.Item == itemId, new CheckpointChange.ForgetItem(itemId));

    private void Forget(Func<(Guid User, Guid Item), bool> which, CheckpointChange change) {
        foreach (var pair in _items.Where(pair => which(pair.Key))) {
            lock (pair.Value) {
                pair.Value.Removed = true;
                _items.TryRemove(pair);
            }
        }
        checkpoints.Add(change);
    }

    /// <summary>Stores what is not stored yet, before the server stops.</summary>
    public Task Flush() {
        DateTimeOffset now = clock.GetUtcNow();
        foreach (ItemWatches watches in _items.Values) {
            lock (watches) {
                foreach (Watch watch in watches.NewestFirst.Where(watch => watch.Unsaved))
                    Save(watches, watch, now);
            }
        }
        return checkpoints.Flush();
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
        if (watch.Finished || watch.HandedOff || !watch.Policy.RecogniseSegments || item is not Video || item.RunTimeTicks is not > 0)
            return;
        Guid? version = Guid.TryParse(watch.MediaSourceId, out Guid source) && source != item.Id ? source : null;
        if (watch.Segments != null && !resumed && watch.SegmentVersion == version)
            return;
        if (watch.SegmentVersion != version)
            watch.Marked = TickRanges.Empty;
        watch.SegmentVersion = version;
        watch.Segments = Task.Run(() => segments.ReadAsync(item, version, watch.Id));
    }

    private static Watch Open(ItemWatches watches, SeekPolicy policy, PlaybackObservation seen, DateTimeOffset now, WatchMatchReason reason) {
        List<Watch> known = watches.NewestFirst;
        var opened = new Watch(now) {
            Policy = policy,
            FollowsFinished = known.Find(watch => watch.Finished || watch.ShowsViewing) is { } last && (last.Finished || last.Pending),
            FollowsWatchOnPlayer = known.Exists(watch => (watch.Finished || watch.Pending) && (watch.State != null || watch.WasStored) && WatchIdentity.SamePlayer(watch, seen))
        };
        // The play session is the key of its first watch, so a server restart in the middle of that watch still finds its row.
        if (reason == WatchMatchReason.StartedAgain)
            opened.Key = opened.Id.ToString("N");
        known.Insert(0, opened);
        if (known.Count > MaxPerItem)
            known.Remove(known.Skip(1).MinBy(watch => watch.LastSeen)!);
        return opened;
    }

    /// <summary>
    /// Gives the watch what the last unfinished watch of the same version covered, once (D13). On the same player that watch must
    /// have stopped or paused. On another it must not have played for <see cref="QuietPeriod"/>, so two people on one account are
    /// kept apart; a watch that began sooner gets it when that time is up, unless the other goes on playing.
    /// </summary>
    private static WatchState TakeOver(ItemWatches watches, Watch watch, WatchState state, DateTimeOffset now) {
        if (watch.TookOver || watch.Finished)
            return state;
        Watch? earlier = watches.Before(watch).Where(other => other.Player.Length > 0 && other.Player == watch.Player && (other.Stopped || other.LastPaused)
            || now - other.PlayedLast >= QuietPeriod && other.PlayedLast - watch.BeganAt < QuietPeriod).MaxBy(other => other.PlayedLast);
        if (earlier?.Covered is not { } covered)
            return state;
        state = WatchEvaluator.Restore(state, covered);
        watch.TookOver = true;
        watch.TookFrom = earlier.Id;
        watch.Covered = WatchCoverage.Of(state);
        watch.Unsaved = true;
        earlier.HandedOff = true;
        earlier.Unsettled = null;
        earlier.Covered = null;
        earlier.Unsaved = false;
        return state;
    }

    /// <summary>
    /// Notes what the client's own report confirmed, and stores it when it is time to. Jellyfin's automatic reports are left out,
    /// because they go on after a client has vanished. Paused reports at one position change nothing (D15).
    /// </summary>
    private void Keep(ItemWatches watches, Watch watch, WatchState state, bool playing, bool pausedNow, DateTimeOffset now) {
        bool moved = Math.Abs(state.LastTicks - (watch.ConfirmedTicks ?? state.LastTicks)) > TimeSpan.TicksPerSecond;
        watch.Confirmed = state;
        watch.ConfirmedTicks = state.LastTicks;
        if (playing)
            watch.LastPlayed = now;
        if (playing || moved)
            watch.Cover(state);
        if (watch.Unsaved && (pausedNow || watch.TookFrom != null || now - watch.LastSaved >= SaveInterval))
            Save(watches, watch, now);
    }

    /// <summary>Stores the watch as it is now, if there is anything worth storing.</summary>
    private void Save(ItemWatches watches, Watch watch, DateTimeOffset now) {
        watch.Unsaved = false;
        // A paused tab, or a client that only sends stops, leaves nothing behind.
        if (!watches.IsVideo || (watch.Finished ? !(watch.StartSeen || watch.ShowsViewing) || watch.State == null && !watch.WasStored : watch.Covered == null))
            return;
        WatchCoverage covered = watch.Recorded ? WatchCoverage.Empty : (watch.Covered ?? WatchCoverage.Empty).Trimmed();
        if (!watch.Recorded && watch.Covered != null && !ReferenceEquals(covered, watch.Covered)) {
            checkpoints.LogTrimmed(watch.Id);
            watch.Covered = covered;
            watch.State = covered.Limit(watch.State);
            watch.Confirmed = covered.Limit(watch.Confirmed);
        }
        watch.LastSaved = now;
        watch.Revision++;
        var row = new CheckpointChange.Save(new WatchCheckpoint(watch.Id, watches.UserId, watches.ItemId, watch.Player, watch.Source, watch.Runtime,
            watch.ConfirmedTicks ?? watch.LastTicks ?? 0, covered, watch.PlayedLast,
            watch.Recorded ? CheckpointState.Closed : watch.Finished ? CheckpointState.Finished : CheckpointState.Partial, watch.Revision));
        if (watch.TookFrom is { } earlier)
            checkpoints.Add(new CheckpointChange.Forget(earlier), row);
        else
            checkpoints.Add(row);
        watch.TookFrom = null;
    }

    /// <summary>Brings back the user's stored watches of an item. One of a file that has since been replaced is forgotten.</summary>
    private void Read(ItemWatches watches, BaseItem item) {
        foreach (WatchCheckpoint row in checkpoints.Load(watches.UserId, watches.ItemId)) {
            bool closed = row.State == CheckpointState.Closed;
            if (!closed && row.RuntimeTicks != null && item.RunTimeTicks != null && row.RuntimeTicks != item.RunTimeTicks)
                checkpoints.Add(new CheckpointChange.Forget(row.Id));
            else if (watches.NewestFirst.Count < MaxPerItem)
                watches.NewestFirst.Add(new Watch(row) { Policy = PolicyFor(watches.UserId) });
        }
    }

    /// <summary>The watch counted. The user's other watches of the item that are not playing are closed with it (D15).</summary>
    private void Finish(ItemWatches watches, Watch counted, DateTimeOffset now) {
        counted.Finished = true;
        counted.Unsettled = null;
        Save(watches, counted, now);
        foreach (Watch other in watches.NewestFirst) {
            if (other.Finished || !(other.Stopped || other.LastPaused || now - other.LastSeen >= QuietPeriod))
                continue;
            other.Finished = true;
            other.Unsettled = null;
            other.Stopped = true;
            other.Recorded = true;
            other.CountedElsewhere = true;
            other.Verdict ??= new WatchVerdict(false, WatchRule.NotPlayedToCompletion, 0, 0, other.State?.ProgressReports ?? 0);
            Save(watches, other, now);
        }
    }

    /// <summary>The numbers behind a decision, from the watch as it was before the event and as it is after it.</summary>
    /// <param name="verdict">A stop's verdict. Its credit replaces the measured one when the stop position stood in for it.</param>
    private PlaybackDecision Explain(Watch watch, WatchState? before, WatchState? after, DecisionReason reason, BaseItem item, SkipRules skips, int? percent, WatchVerdict? verdict = null) {
        long? runtime = item.RunTimeTicks is long ticks and > 0 ? ticks : null;
        return new PlaybackDecision(watch.Id, reason) {
            LedgerKey = watch.Key,
            Target = watch.Target,
            Policy = watch.Policy,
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

    private WatchRules Rules(Watch watch, BaseItem item, SkipRules skips) {
        var server = configuration.Configuration;
        return new WatchRules(item.RunTimeTicks, server.MaxResumePct, server.MinResumeDurationSeconds, skips, PercentOf(watch));
    }

    private long? SavedPosition(User user, BaseItem item) => userData.GetUserData(user, item)?.PlaybackPositionTicks;

    /// <summary>Runs one event at a time for a user's watches of an item, after dropping the ones that have expired.</summary>
    private T Locked<T>(User user, BaseItem item, DateTimeOffset now, Func<ItemWatches, T> change) {
        while (true) {
            ItemWatches watches = _items.GetOrAdd((user.Id, item.Id), _ => new ItemWatches(user.Id, item.Id, item is Video));
            lock (watches) {
                // The sweep removed it between the lookup and the lock.
                if (watches.Removed)
                    continue;
                if (!watches.WasRead) {
                    watches.WasRead = true;
                    if (watches.IsVideo)
                        Read(watches, item);
                }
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
        foreach (KeyValuePair<(Guid User, Guid Item), ItemWatches> pair in _items) {
            ItemWatches watches = pair.Value;
            lock (watches) {
                watches.Expire(now);
                if (!watches.NewestFirst.TrueForAll(watch => now - watch.LastSeen >= IdleLimit))
                    continue;
                List<Watch> unsaved = watches.NewestFirst.FindAll(watch => watch.Unsaved);
                foreach (Watch watch in unsaved)
                    Save(watches, watch, now);
                // One that was only now stored goes at the next sweep, so its row is there when it is read back.
                if (unsaved.Count > 0)
                    continue;
                watches.Removed = true;
                _items.TryRemove(pair);
            }
        }
    }

    /// <summary>One user's watches of one item, the newest first. It is its own lock.</summary>
    private sealed class ItemWatches(Guid userId, Guid itemId, bool isVideo) {
        public readonly List<Watch> NewestFirst = [];
        public bool Removed;

        /// <summary>The stored watches were read.</summary>
        public bool WasRead;

        public Guid UserId { get; } = userId;
        public Guid ItemId { get; } = itemId;

        /// <summary>Only videos are stored; music never reaches a tracker.</summary>
        public bool IsVideo { get; } = isVideo;

        /// <summary>The unfinished watches older than <paramref name="watch"/>, of the same version of the item, that it could go on from.</summary>
        public IEnumerable<Watch> Before(Watch watch) => NewestFirst.SkipWhile(other => other != watch).Skip(1).Where(other =>
            other is { Finished: false, Pending: false, Covered: not null } && other.Source == watch.Source && other.Runtime == watch.Runtime);

        public void Expire(DateTimeOffset now) {
            for (int index = NewestFirst.Count - 1; index >= 0; index--) {
                Watch watch = NewestFirst[index];
                bool begunAgain = (watch.SessionId ?? watch.DeviceId) != null
                    && NewestFirst.Take(index).Any(newer => newer.ShowsViewing && newer.SessionId == watch.SessionId && newer.DeviceId == watch.DeviceId);
                TimeSpan? limit = watch is { State: null, StartSeen: false } ? StopMemory
                    : watch.Finished ? begunAgain ? StopMemory : null
                    : watch.Covered == null ? IdleLimit : null;
                if (now - watch.LastSeen >= limit)
                    NewestFirst.RemoveAt(index);
            }
        }
    }

    private sealed class Watch : KnownWatch {
        private string? _source;
        private string? _player;

        public Watch(DateTimeOffset beganAt) : base(beganAt) { }

        /// <summary>A stored watch. Its player is taken to have stopped; what it reports next is measured from what was covered.</summary>
        public Watch(WatchCheckpoint row) : base(row.LastPlayedUtc) {
            Id = row.Id;
            StoredPlayer = row.Player;
            StoredSource = row.Source;
            Runtime = row.RuntimeTicks;
            Revision = row.Revision;
            LastPlayed = row.LastPlayedUtc;
            LastTicks = row.PositionTicks;
            ConfirmedTicks = row.PositionTicks;
            WasStored = true;
            StartSeen = true;
            Stopped = true;
            LastPaused = true;
            if (row.State == CheckpointState.Closed) {
                Finished = true;
                Recorded = true;
                Verdict = new WatchVerdict(true, WatchRule.Measured, 0, 0, 0);
            } else {
                Covered = row.Coverage;
                Pending = row.State == CheckpointState.Finished;
            }
        }

        /// <summary>Ties the watch's log lines together; made up here, so it says nothing about the session.</summary>
        public Guid Id { get; } = Guid.NewGuid();

        /// <summary>What the ledger knows the watch by. Once set it never changes, whatever identifiers the watch learns later.</summary>
        public string? Key { get; set; }

        /// <summary>It was read from the database.</summary>
        public bool WasStored { get; }

        /// <summary>It was stored as counted before the ledger had it, so it may count again itself but gives nothing to another watch.</summary>
        public bool Pending { get; }

        /// <summary>The item's runtime when the watch last reported.</summary>
        public long? Runtime { get; private set; }

        public string Player => _player ??= StoredPlayer ?? PlaybackFingerprint.Player(SessionId, DeviceId);

        public string Source => _source ?? StoredSource ?? "";

        /// <summary>What the client's own reports confirmed so far, with what came from earlier watches; null while nothing was watched.</summary>
        public WatchCoverage? Covered { get; set; }

        /// <summary><see cref="State"/> at the last report of the client itself.</summary>
        public WatchState? Confirmed { get; set; }

        /// <summary>
        /// Goes back to the client's last own report, so the next is measured from there. What Jellyfin guessed in between is
        /// either borne out by the new position or was never watched.
        /// </summary>
        public void DropGuesses() {
            if (State is { } state && Confirmed is { } confirmed)
                State = confirmed with { ThresholdCrossed = state.ThresholdCrossed, ProgressReports = state.ProgressReports, ShowsViewing = state.ShowsViewing };
        }

        /// <summary>When the player last reported, if it was playing and Jellyfin then stopped it for its silence.</summary>
        public DateTimeOffset? SilentSince { get; set; }

        /// <summary>
        /// The player reports again. If it <paramref name="playedOn"/> in the same play session, without a new start, the silence is
        /// measured like the time between any two reports; otherwise it stays a pause.
        /// </summary>
        public void EndSilence(bool playedOn) {
            if (playedOn && SilentSince is { } since && State is { } state)
                State = state with { LastPaused = false, LastAt = since };
            SilentSince = null;
        }

        /// <summary>The last position the client itself reported.</summary>
        public long? ConfirmedTicks { get; set; }

        /// <summary>When the client last reported playing.</summary>
        public DateTimeOffset? LastPlayed { get; set; }

        public DateTimeOffset PlayedLast => LastPlayed ?? BeganAt;

        /// <summary><see cref="Covered"/> has changed since it was stored.</summary>
        public bool Unsaved { get; set; }

        public DateTimeOffset LastSaved { get; set; } = DateTimeOffset.MinValue;
        public long Revision { get; set; }

        /// <summary>It took over what an earlier watch covered. That happens once.</summary>
        public bool TookOver { get; set; }

        /// <summary>The watch it took over from, until that one's row is removed together with the first save of this one.</summary>
        public Guid? TookFrom { get; set; }

        /// <summary>A later watch took over what this one covered.</summary>
        public bool HandedOff { get; set; }

        /// <summary>What was watched before is known, so a stop with few reports is measured and not judged by its position.</summary>
        public bool GoesOnFromEarlier => WasStored || TookOver;

        public bool ShowsViewing => Covered != null || State is { ShowsViewing: true };

        public bool IsPlaying(DateTimeOffset now) => !Stopped && !LastPaused && now - LastSeen < QuietPeriod;

        public void Learn(PlaybackObservation seen, BaseItem item) {
            string? before = MediaSourceId;
            Learn(seen);
            Key ??= seen.PlaySessionId ?? Id.ToString("N");
            Runtime = item.RunTimeTicks;
            if (_source == null || before != MediaSourceId)
                _source = MediaSourceId == null && StoredSource != null ? StoredSource : PlaybackFingerprint.Source(MediaSourceId, item.Id);
            if (Player.Length == 0)
                _player = null;
        }

        /// <summary>Notes what a report or stop of the client itself has covered, once there is something watched.</summary>
        public void Cover(WatchState state) {
            if (Finished) {
                Unsaved = true;
                return;
            }
            if (Covered == null && !state.ShowsViewing || state.WatchedTicks == 0)
                return;
            Covered = WatchCoverage.Of(state);
            Unsaved = true;
        }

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

        /// <summary>When the trackers are updated, from the first event of the watch.</summary>
        public TrackerTarget? Target { get; set; }

        public WatchVerdict? Verdict { get; set; }

        /// <summary>The last stop, while it waits for the segments.</summary>
        public UnsettledStop? Unsettled { get; set; }

        public DateTimeOffset? StoppedAt { get; set; }

        /// <summary>The position at the last stop.</summary>
        public long? StopTicks { get; set; }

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
