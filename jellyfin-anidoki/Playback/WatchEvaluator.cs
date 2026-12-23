using System;
using System.Linq;

namespace jellyfin_anidoki.Playback;

/// <summary>One playback report: where the player was, whether it was paused, and when AniDōki received it.</summary>
public sealed record WatchReport(long PositionTicks, bool IsPaused, DateTimeOffset At);

/// <summary>What a watch's skips are measured with.</summary>
/// <param name="marked">The item's segments, as far as they are known.</param>
public sealed class SkipRules(SeekPolicy policy, TickRanges marked) {
    /// <summary>The default policy for an item without markers.</summary>
    public static readonly SkipRules Default = new(SeekPolicy.Default, TickRanges.Empty);

    public SeekPolicy Policy { get; } = policy;

    /// <summary>The segments whose skipping costs nothing; empty when the policy does not recognise any.</summary>
    public TickRanges Marked { get; } = policy.RecogniseSegments ? marked : TickRanges.Empty;
}

/// <summary>The item's runtime, the server's resume settings and the rules for skips, read when a watch is judged.</summary>
/// <param name="Percent">The user's completion percentage, or null when the player's exit decides.</param>
public sealed record WatchRules(long? RuntimeTicks, int MaxResumePct, int MinResumeDurationSeconds, SkipRules Skips, int? Percent = null);

/// <summary>
/// What is known about one watch so far. <see cref="Restored"/>, <see cref="Played"/> and <see cref="Skipped"/> are parts of the
/// item and never overlap: what was watched before this watch (with the few seconds <see cref="WatchEvaluator.SeekGrace"/> adds to
/// it), what could have been played in it, and what was only jumped over. A part that is played later leaves <see cref="Skipped"/>, and one played twice counts once.
/// <see cref="SlackTicks"/> is playable time not yet used (at most <see cref="WatchEvaluator.MaxSlack"/>), so a client report
/// that catches up with Jellyfin's own estimate is not lost. <see cref="ShowsViewing"/> is false while every progress report was
/// paused at one position, as from a forgotten tab.
/// </summary>
public sealed record WatchState(TickRanges Restored, TickRanges Played, TickRanges Skipped, long LastTicks, bool LastPaused,
    DateTimeOffset LastAt, int ProgressReports, bool ThresholdCrossed, long SlackTicks = 0, bool ShowsViewing = false) {
    /// <summary>How much of the item was watched, now or before.</summary>
    public long WatchedTicks => Restored.Length + Played.Length;
}

/// <summary>Which rule decided a stop.</summary>
public enum WatchRule {
    /// <summary>Jellyfin did not report the item as played to completion.</summary>
    NotPlayedToCompletion,
    /// <summary>The item has no runtime, so only Jellyfin's completion can apply.</summary>
    JellyfinUnknownRuntime,
    /// <summary>The item is shorter than <c>MinResumeDurationSeconds</c>; Jellyfin gives it no percentage.</summary>
    JellyfinShortItem,
    /// <summary>The client sent too few reports and no stop position, so nothing could be measured.</summary>
    JellyfinNoPosition,
    /// <summary>The client sent fewer than 2 progress reports; the stop position stands in for the measurement.</summary>
    StopPosition,
    /// <summary>The credited position was measured from the reports.</summary>
    Measured,
    /// <summary>Seek protection is off, so the position decided.</summary>
    Position,
    /// <summary>Every report was paused at one position, so nothing shows the item was watched.</summary>
    OnlyPaused,
    /// <summary>The client sent no more than a start or a stop, which cannot show that a percentage was watched.</summary>
    NoEvidence
}

/// <summary>Whether a stop counts as a watch, with the numbers that decided it.</summary>
/// <param name="Percent">The user's percentage when that decided, or null when the rules for the player's exit did.</param>
public sealed record WatchVerdict(bool Counts, WatchRule Rule, long CreditedTicks, long RequiredTicks, int ProgressReports, int? Percent = null);

/// <summary>
/// Measures a watch from Jellyfin's playback reports (Phase 5 D2, D3). Pure: every function takes the state and a
/// report and returns the new state; the time of a report arrives in the report, so tests control the clock.
/// </summary>
public static class WatchEvaluator {
    /// <summary>
    /// Playback counts as played up to this many times the wall-clock time between reports. Reports carry no
    /// playback speed, so 2.5 lets 2× playback through while a seek, which jumps minutes, is still caught.
    /// </summary>
    public const double StepCap = 2.5;

    /// <summary>
    /// How much playable time not used by one step carries over to the next. Jellyfin 12.4 reports every second
    /// itself, estimating the position at normal speed from the client's last report, so at 2× the client's next
    /// report jumps ahead in almost no time; the carried time covers that jump, and a seek is far longer.
    /// </summary>
    public static readonly TimeSpan MaxSlack = TimeSpan.FromSeconds(30);

    /// <summary>A first report this close to the saved resume position is a resume, and the time before it counts.</summary>
    public static readonly TimeSpan ResumeTolerance = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Going back to where one stopped is imprecise, so a jump that lands past the end of what was covered is given this much of
    /// the gap (D5). The rest of the gap is an ordinary skip.
    /// </summary>
    public static readonly TimeSpan SeekGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Skips are credited at most this many times what was watched, so an item that was only jumped through never counts,
    /// whatever its allowance and markers add up to.
    /// </summary>
    public const int MaxSkipCreditPerWatched = 9;

    /// <summary>A report this soon after the last one and not ahead of it arrived out of order, or twice.</summary>
    public static readonly TimeSpan OutOfOrderWindow = TimeSpan.FromSeconds(1);

    /// <summary>Starts a watch from its first report.</summary>
    /// <param name="savedTicks">The position Jellyfin had saved for this user and item before the watch.</param>
    /// <param name="isProgress">True when the first report seen is a progress report, not the start.</param>
    public static WatchState Begin(WatchReport first, long? savedTicks, bool isProgress = false) {
        long position = Math.Max(0, first.PositionTicks);
        bool resumed = Math.Abs(position - (savedTicks ?? 0)) <= ResumeTolerance.Ticks;
        TickRanges before = TickRanges.Of(new TickRange(0, position));
        return new WatchState(resumed ? before : TickRanges.Empty, TickRanges.Empty, resumed ? TickRanges.Empty : before, position, first.IsPaused, first.At,
            isProgress ? 1 : 0, false, ShowsViewing: isProgress && !first.IsPaused);
    }

    /// <summary>
    /// Adds what an earlier, unfinished watch of the item covered. Only that is added, not everything before its last position. A
    /// jump this watch already made from there gets the <see cref="SeekGrace"/>.
    /// </summary>
    public static WatchState Restore(WatchState state, WatchCoverage earlier) {
        TickRanges covered = earlier.Watched.Union(earlier.Skipped);
        TickRange gap = state.Skipped.Except(covered).Ranges.LastOrDefault(gap => covered.Ranges.Any(range => range.End == gap.Start));
        TickRanges restored = state.Restored.Union(earlier.Watched).Union(Grace(gap));
        TickRanges played = state.Played.Except(restored);
        return state with { Restored = restored, Played = played, Skipped = state.Skipped.Union(earlier.Skipped).Except(restored).Except(played) };
    }

    /// <summary>The start of a gap that costs nothing.</summary>
    private static TickRanges Grace(TickRange gap) => TickRanges.Of(gap with { End = Math.Min(gap.End, gap.Start + SeekGrace.Ticks) });

    /// <summary>
    /// The gap between the end of what was covered and where a jump landed, or an empty one. Only a jump from well before that end
    /// returns to it; one from the end itself, like a press of a skip button while watching, is an ordinary skip.
    /// </summary>
    private static TickRange GapAfterReturn(WatchState state, long position) {
        TickRanges covered = state.Restored.Union(state.Played).Union(state.Skipped);
        TickRange last = covered.Ranges.LastOrDefault(range => range.Start <= position);
        return last.End < position && last.End - state.LastTicks >= SeekGrace.Ticks ? new TickRange(last.End, position) : default;
    }

    /// <summary>Adds a progress report.</summary>
    /// <param name="thresholdPercent">An earlier threshold to watch for; null when none applies.</param>
    /// <returns>The new state, and true the one time the credited position reaches <paramref name="thresholdPercent"/>.</returns>
    public static (WatchState State, bool Crossed) Report(WatchState state, WatchReport report, long? runtimeTicks,
        int? thresholdPercent = null, SkipRules? skips = null) {
        skips ??= SkipRules.Default;
        WatchState next = Step(state, report, skips.Marked);
        if (ReferenceEquals(next, state))
            return (state, false);
        next = next with {
            ProgressReports = state.ProgressReports + 1,
            ShowsViewing = state.ShowsViewing || !report.IsPaused || Math.Abs(next.LastTicks - state.LastTicks) > TimeSpan.TicksPerSecond
        };
        if (next.ThresholdCrossed || thresholdPercent is not int percent || runtimeTicks is not > 0 || !Reaches(next, runtimeTicks.Value, percent, skips))
            return (next, false);
        return (next with { ThresholdCrossed = true }, true);
    }

    /// <summary>The one test for a completion percentage, whether a report or a stop asks (D8).</summary>
    public static bool Reaches(WatchState state, long runtimeTicks, int percent, SkipRules skips) =>
        state.ShowsViewing && Credited(state, runtimeTicks, skips) >= Required(runtimeTicks, percent);

    /// <summary>
    /// How far into the item the user is treated as having watched, never past its end: what was watched, the skipped parts of
    /// recognised segments, and other skips up to the allowance. With protection off it is simply the position.
    /// </summary>
    public static long Credited(WatchState state, long runtimeTicks, SkipRules skips) {
        if (skips.Policy.Protection == SeekProtection.Off)
            return Math.Min(runtimeTicks, state.LastTicks);
        long recognised = state.Skipped.Intersect(skips.Marked).Length;
        long forgiven = recognised + Math.Min(state.Skipped.Length - recognised, skips.Policy.Allowance(runtimeTicks));
        return Math.Min(runtimeTicks, state.WatchedTicks + Math.Min(forgiven, state.WatchedTicks * MaxSkipCreditPerWatched));
    }

    /// <summary>
    /// Judges a stop. A user's percentage applies as it does during playback, whatever Jellyfin makes of the stop (D8). Otherwise, or
    /// when too little was reported to measure one, Jellyfin has to call the item played, and the rules for the player's exit decide (D3).
    /// </summary>
    /// <param name="state">The watch, or null when no report was seen before the stop.</param>
    /// <param name="trustStopPosition">Whether the stop position may stand in for a watch with too few reports. Not once this
    /// player finished the item before: a stop at the end then says only where that watch was left.</param>
    public static WatchVerdict Stop(WatchState? state, long? stopTicks, DateTimeOffset at, bool playedToCompletion, WatchRules rules,
        bool trustStopPosition = true) {
        int reports = state?.ProgressReports ?? 0;
        WatchState? ended = state == null ? null : End(state, stopTicks, at, rules.Skips);
        if (ended != null && Math.Abs(ended.LastTicks - state!.LastTicks) > TimeSpan.TicksPerSecond)
            ended = ended with { ShowsViewing = true };
        WatchVerdict? atPercent = rules is { Percent: int percent, RuntimeTicks: long runtime and > 0 }
            ? AtPercent(ended, trustStopPosition ? stopTicks : null, runtime, percent, rules.Skips) : null;
        if (atPercent is { Counts: true })
            return atPercent;
        if (!playedToCompletion)
            return atPercent ?? new WatchVerdict(false, WatchRule.NotPlayedToCompletion, 0, 0, reports);
        WatchVerdict onExit = OnExit(ended, stopTicks, rules, trustStopPosition);
        return onExit.Counts ? onExit : atPercent ?? onExit;
    }

    /// <summary>A stop against the user's percentage.</summary>
    /// <param name="stopTicks">Where the player stopped, if that can be trusted on its own. Only a user without seek protection takes it.</param>
    private static WatchVerdict AtPercent(WatchState? ended, long? stopTicks, long runtime, int percent, SkipRules skips) {
        long required = Required(runtime, percent);
        bool positionDecides = skips.Policy.Protection == SeekProtection.Off;
        if (ended == null && positionDecides && stopTicks is long stop) {
            long reached = Math.Clamp(stop, 0, runtime);
            return new WatchVerdict(reached >= required, WatchRule.Position, reached, required, 0, percent);
        }
        if (ended == null)
            return new WatchVerdict(false, WatchRule.NoEvidence, 0, required, 0, percent);
        WatchRule rule = ended.ShowsViewing ? positionDecides ? WatchRule.Position : WatchRule.Measured
            : ended.ProgressReports > 0 ? WatchRule.OnlyPaused : WatchRule.NoEvidence;
        return new WatchVerdict(Reaches(ended, runtime, percent, skips), rule, Credited(ended, runtime, skips), required, ended.ProgressReports, percent);
    }

    /// <summary>A stop that Jellyfin counts as played, against Jellyfin's own percentage.</summary>
    private static WatchVerdict OnExit(WatchState? ended, long? stopTicks, WatchRules rules, bool trustStopPosition) {
        int reports = ended?.ProgressReports ?? 0;
        if (ended is { ShowsViewing: false, ProgressReports: > 0 }) {
            return rules.RuntimeTicks is long whole and > 0
                ? new WatchVerdict(false, WatchRule.OnlyPaused, Credited(ended, whole, rules.Skips), Required(whole, rules.MaxResumePct), reports)
                : new WatchVerdict(false, WatchRule.OnlyPaused, 0, 0, reports);
        }
        if (rules.RuntimeTicks is not long runtime || runtime <= 0)
            return new WatchVerdict(true, WatchRule.JellyfinUnknownRuntime, 0, 0, reports);
        if (runtime < TimeSpan.FromSeconds(rules.MinResumeDurationSeconds).Ticks)
            return new WatchVerdict(true, WatchRule.JellyfinShortItem, 0, 0, reports);
        long required = Required(runtime, rules.MaxResumePct);
        if (reports < 2 && trustStopPosition) {
            if (stopTicks is not long stop)
                return new WatchVerdict(true, WatchRule.JellyfinNoPosition, 0, required, reports);
            long fromStop = Math.Clamp(stop, 0, runtime);
            return new WatchVerdict(fromStop >= required, WatchRule.StopPosition, fromStop, required, reports);
        }
        long credited = ended == null ? 0 : Credited(ended, runtime, rules.Skips);
        return new WatchVerdict(credited >= required, rules.Skips.Policy.Protection == SeekProtection.Off ? WatchRule.Position : WatchRule.Measured,
            credited, required, reports);
    }

    /// <summary>The watch with its stop included: the last step, which often jumps over the ending, is measured like any other.</summary>
    public static WatchState End(WatchState state, long? stopTicks, DateTimeOffset at, SkipRules skips) =>
        stopTicks is long final ? Step(state, new WatchReport(final, state.LastPaused, at), skips.Marked) : state;

    /// <summary>The credited position that <paramref name="percent"/> of the runtime needs.</summary>
    public static long Required(long runtimeTicks, int percent) => (long)(runtimeTicks * (percent / 100.0));

    /// <summary>Moves the watch to a new position. Returns <paramref name="state"/> itself when the report is ignored.</summary>
    private static WatchState Step(WatchState state, WatchReport report, TickRanges marked) {
        long position = Math.Max(0, report.PositionTicks);
        long step = position - state.LastTicks;
        TimeSpan wall = report.At - state.LastAt;
        if (step < 0 && wall < OutOfOrderWindow)
            return state;
        var moved = state with { LastTicks = position, LastPaused = report.IsPaused, LastAt = report.At };
        long playable = state.LastPaused ? 0 : state.SlackTicks + (long)(Math.Max(0, wall.Ticks) * StepCap);
        long used = Math.Clamp(step, 0, playable);
        var crossed = TickRanges.Of(new TickRange(state.LastTicks, position));
        // The reports do not say where in the step the jump was. A skipped opening is by far the likeliest place, so the part
        // that could have been played is taken from outside the markers first.
        TickRanges playedHere = crossed.Except(marked).First(used);
        playedHere = playedHere.Union(crossed.Intersect(marked).First(used - playedHere.Length));
        TickRanges restored = state.Restored.Union(Grace(GapAfterReturn(state, position)));
        TickRanges played = state.Played.Union(playedHere).Except(restored);
        return moved with {
            Restored = restored,
            Played = played,
            Skipped = state.Skipped.Union(crossed).Except(played).Except(restored),
            SlackTicks = state.LastPaused ? state.SlackTicks : Math.Min(MaxSlack.Ticks, playable - used)
        };
    }
}
