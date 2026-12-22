using System;

namespace jellyfin_anidoki.Playback;

/// <summary>What told this watch's reports apart from another's.</summary>
public enum WatchIdentitySource { PlaySession, JellyfinSession, None }

/// <summary>What one playback event meant for the watch.</summary>
public enum DecisionReason {
    /// <summary>The first report of the watch; nothing is measured yet.</summary>
    Began,
    /// <summary>The report had no position, so it changed nothing.</summary>
    NoPosition,
    /// <summary>The client sent neither a play session nor a Jellyfin session, so its reports cannot be told apart.</summary>
    NoSession,
    /// <summary>No percentage applies during playback; the stop decides.</summary>
    WaitingForExit,
    /// <summary>The credited position is below what is needed.</summary>
    BelowTarget,
    /// <summary>This report took the watch past the percentage.</summary>
    ReachedTarget,
    /// <summary>An earlier report already took the watch past the percentage.</summary>
    AlreadyCounted,
    /// <summary>The report came after the stop, so it was ignored.</summary>
    AfterStop,
    /// <summary>The stop counted.</summary>
    Counted,
    /// <summary>Jellyfin did not report the item as finished, so the stop cannot count.</summary>
    Unfinished,
    /// <summary>The watch had already stopped; the first verdict stands.</summary>
    RepeatedStop
}

/// <summary>
/// One playback event as AniDōki judged it, with the numbers behind it, so the log can say why a watch counted or not.
/// It holds no session, device or tracker identifier: <see cref="WatchId"/> is made up here and only ties a watch's lines together.
/// </summary>
/// <param name="WatchId">Empty when no watch was measured.</param>
public sealed record PlaybackDecision(Guid WatchId, DecisionReason Reason) {
    /// <summary>The position this event reported, or null when it had none.</summary>
    public long? PositionTicks { get; init; }

    /// <summary>The last position known before this event.</summary>
    public long? LastPositionTicks { get; init; }

    public bool IsPaused { get; init; }

    public int ProgressReports { get; init; }

    /// <summary>Time that could have been played. Today a part played twice is counted twice.</summary>
    public long PlayedTicks { get; init; }

    /// <summary>Time jumped over, outside any recognised segment.</summary>
    public long SkippedTicks { get; init; }

    /// <summary>How much of <see cref="SkippedTicks"/> is forgiven; 0 when the item has no runtime.</summary>
    public long AllowanceTicks { get; init; }

    /// <summary>Time jumped over inside a recognised segment, such as an opening. Always 0 until segments are read (H8.3).</summary>
    public long RecognisedTicks { get; init; }

    /// <summary>Time credited from before this watch, because it resumed a saved position.</summary>
    public long RestoredTicks { get; init; }

    /// <summary>The position the user is treated as having watched up to; 0 when the item has no runtime.</summary>
    public long CreditedTicks { get; init; }

    /// <summary>The credit needed to count; 0 when the item has no runtime.</summary>
    public long TargetTicks { get; init; }

    /// <summary>The percentage this event was measured against, or null when the player's exit decides.</summary>
    public int? AppliedPercent { get; init; }

    /// <summary>True the one time a progress report takes the watch past the user's percentage.</summary>
    public bool Crossed => Reason == DecisionReason.ReachedTarget;
}

/// <summary>A stop's verdict, and the decision that explains it.</summary>
public sealed record StopDecision(WatchVerdict Verdict, PlaybackDecision Decision);
