using System;
using System.Threading.Tasks;

namespace jellyfin_anidoki.Playback;

/// <summary>What told this watch's reports apart from another's.</summary>
public enum WatchIdentitySource { PlaySession, JellyfinSession, Device, None }

/// <summary>What one playback event meant for the watch.</summary>
public enum DecisionReason {
    /// <summary>The first report of the watch; nothing is measured yet.</summary>
    Began,
    /// <summary>The report had no position, so it changed nothing.</summary>
    NoPosition,
    /// <summary>The client sent no play session, Jellyfin session or device, so its reports cannot be told apart.</summary>
    NoSession,
    /// <summary>No percentage applies during playback; the stop decides.</summary>
    WaitingForExit,
    /// <summary>Jellyfin guessed a position past the percentage; the player has not reported it.</summary>
    Unconfirmed,
    /// <summary>The credited position is below what is needed.</summary>
    BelowTarget,
    /// <summary>This report took the watch past the percentage.</summary>
    ReachedTarget,
    /// <summary>An earlier report already took the watch past the percentage.</summary>
    AlreadyCounted,
    /// <summary>The watch had counted and stopped, so the report was ignored.</summary>
    AfterStop,
    /// <summary>The stop counted.</summary>
    Counted,
    /// <summary>Jellyfin did not report the item as finished, so the stop cannot count.</summary>
    Unfinished,
    /// <summary>The watch had already counted, or its player had not moved since the last stop; the first verdict stands.</summary>
    RepeatedStop,
    /// <summary>The user finished the item in another watch while this one was not playing, so this one was closed (D15).</summary>
    CountedElsewhere,
    /// <summary>A later watch took over what this one had, so nothing more is measured here (D13).</summary>
    HandedOff
}

/// <summary>
/// One playback event as AniDōki judged it, with the numbers behind it, so the log can say why a watch counted or not.
/// <see cref="WatchId"/> is made up here and only ties a watch's lines together.
/// </summary>
/// <param name="WatchId">Empty when no watch was measured.</param>
public sealed record PlaybackDecision(Guid WatchId, DecisionReason Reason) {
    /// <summary>The identifier that gave the event to this watch.</summary>
    public WatchIdentitySource Identity { get; init; } = WatchIdentitySource.None;

    /// <summary>Why the event belongs to this watch.</summary>
    public WatchMatchReason Match { get; init; }

    /// <summary>What the ledger knows the watch by. It can be the client's play session, so it is never logged.</summary>
    internal string? LedgerKey { get; init; }

    /// <summary>The watch's completion is already recorded, or another watch's stands for it.</summary>
    public bool Recorded { get; init; }

    /// <summary>The position this event reported, or null when it had none.</summary>
    public long? PositionTicks { get; init; }

    /// <summary>The last position known before this event.</summary>
    public long? LastPositionTicks { get; init; }

    public bool IsPaused { get; init; }

    public int ProgressReports { get; init; }

    /// <summary>Time that could have been played. A part played twice counts once.</summary>
    public long PlayedTicks { get; init; }

    /// <summary>Time jumped over, outside any recognised segment.</summary>
    public long SkippedTicks { get; init; }

    /// <summary>How much of <see cref="SkippedTicks"/> is forgiven; 0 when the item has no runtime.</summary>
    public long AllowanceTicks { get; init; }

    /// <summary>Time jumped over inside a recognised segment, such as an opening.</summary>
    public long RecognisedTicks { get; init; }

    /// <summary>Time credited from before this watch, because it goes on from an earlier one or resumed a saved position.</summary>
    public long RestoredTicks { get; init; }

    /// <summary>The position the user is treated as having watched up to; 0 when the item has no runtime.</summary>
    public long CreditedTicks { get; init; }

    /// <summary>The credit needed to count; 0 when the item has no runtime.</summary>
    public long TargetTicks { get; init; }

    /// <summary>The percentage this event was measured against, or null when the player's exit decides.</summary>
    public int? AppliedPercent { get; init; }

    /// <summary>When the trackers are updated for this watch, as the settings were when it began. Null when no watch was measured.</summary>
    public TrackerTarget? Target { get; init; }

    /// <summary>How the watch treats skips, as the settings were when it began. Null when no watch was measured.</summary>
    public SeekPolicy? Policy { get; init; }

    /// <summary>True the one time a progress report takes the watch past the user's percentage.</summary>
    public bool Crossed => Reason == DecisionReason.ReachedTarget;
}

/// <summary>A stop's verdict, and the decision that explains it.</summary>
/// <param name="Unsettled">Set when the item's segments are not read yet and could still make the stop count.</param>
public sealed record StopDecision(WatchVerdict Verdict, PlaybackDecision Decision, UnsettledStop? Unsettled = null);

/// <summary>A stop to be judged once more when the item's segments are known, exactly as it was when it came in.</summary>
/// <param name="Segments">The reading that is under way.</param>
/// <param name="Before">The watch as it was before the stop.</param>
/// <param name="TrustsPosition">Whether the stop position may stand in for a watch with too few reports.</param>
public sealed record UnsettledStop(Task<PlaybackSegments> Segments, WatchState Before, PlaybackObservation Seen, DateTimeOffset At, bool TrustsPosition);
