namespace jellyfin_anidoki.Playback;

/// <summary>Puts a <see cref="PlaybackDecision"/> into the words the log uses.</summary>
internal static class PlaybackDecisionText {
    /// <param name="counted">For a repeated stop: whether the first one counted.</param>
    public static string Reason(DecisionReason reason, bool counted = false) => reason switch {
        DecisionReason.Began => "measuring began",
        DecisionReason.NoPosition => "the report had no position",
        DecisionReason.NoSession => "it is not measured, because the client sent no session",
        DecisionReason.WaitingForExit => "it is waiting for the player to exit",
        DecisionReason.Unconfirmed => "it is waiting for the player to confirm the position",
        DecisionReason.BelowTarget => "it stayed below the target",
        DecisionReason.ReachedTarget => "it reached the target",
        DecisionReason.AlreadyCounted => "it was already counted during playback",
        DecisionReason.AfterStop => "it was ignored, because this watch has finished",
        DecisionReason.Counted => "it counted",
        DecisionReason.Unfinished => "Jellyfin did not count it as finished",
        DecisionReason.RepeatedStop => counted ? "it repeats a stop that counted" : "it repeats a stop that did not count",
        DecisionReason.CountedElsewhere => "it was ignored, because another watch of this item counted",
        DecisionReason.HandedOff => "it was ignored, because a later watch of this item went on from here",
        _ => reason.ToString()
    };

    /// <summary>What told the watch apart, and anything unusual about how the event was matched to it.</summary>
    public static string Identity(PlaybackDecision decision) => decision.Identity switch {
        WatchIdentitySource.PlaySession => "play session",
        WatchIdentitySource.JellyfinSession => "Jellyfin session",
        WatchIdentitySource.Device => "device only",
        _ => "nothing"
    } + decision.Match switch {
        WatchMatchReason.SessionChanged => " (its play session changed)",
        WatchMatchReason.Late => " (left over from an earlier playback)",
        WatchMatchReason.StartedAgain => " (it started again)",
        _ => ""
    };

    /// <summary>How the watch treats skips.</summary>
    public static string Protection(PlaybackDecision decision) => decision.Policy is not { } policy ? "not applied"
        : policy.RecogniseSegments || policy.Protection == SeekProtection.Off ? policy.Protection.ToString() : $"{policy.Protection} without segments";

    /// <summary>What the event was measured against, and the setting it came from or set aside.</summary>
    public static string Target(PlaybackDecision decision, TrackerTarget chosen) {
        string origin = chosen.Origin == TargetOrigin.User ? "the user's choice" : "the admin's default";
        return decision.AppliedPercent is int applied ? $"{applied}%, {origin}"
            : chosen.Percent is int unused ? $"player exit, not the chosen {unused}%"
            : $"player exit, {origin}";
    }
}
