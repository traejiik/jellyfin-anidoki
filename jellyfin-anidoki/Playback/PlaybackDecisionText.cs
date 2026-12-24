using System.Collections.Generic;
using jellyfin_anidoki.Logging;

namespace jellyfin_anidoki.Playback;

/// <summary>Puts a <see cref="PlaybackDecision"/> into the words the log uses.</summary>
internal static class PlaybackDecisionText {
    /// <param name="counted">For a repeated stop: whether the first one counted.</param>
    public static string Reason(DecisionReason reason, bool counted = false) => reason switch {
        DecisionReason.Began => "measuring began",
        DecisionReason.NoPosition => "report had no position",
        DecisionReason.NoSession => "not measured: player sent no session",
        DecisionReason.WaitingForExit => "waiting for the player to exit",
        DecisionReason.Unconfirmed => "waiting for the player to confirm",
        DecisionReason.BelowTarget => "not counted yet",
        DecisionReason.ReachedTarget => "target reached",
        DecisionReason.AlreadyCounted => "already counted",
        DecisionReason.AfterStop => "ignored: this playback has finished",
        DecisionReason.Counted => "counted",
        DecisionReason.Unfinished => "not finished for Jellyfin",
        DecisionReason.RepeatedStop => counted ? "repeating a stop that counted" : "repeating a stop that did not count",
        DecisionReason.CountedElsewhere => "ignored: another playback of it counted",
        DecisionReason.HandedOff => "ignored: a later playback went on from here",
        _ => reason.ToString()
    };

    /// <summary>When a playback that starts now will count, and what keeps it from counting at a percentage.</summary>
    /// <param name="choice">The user's own percentage, which the server's may have ruled out.</param>
    public static string CountsAt(TrackerTarget target, WatchIdentitySource client, bool hasLength, int? choice, int maxResumePct) {
        if (target.Percent is not int percent) {
            return choice is int above and > TrackerThreshold.PlayerExit ? $"counts at stop (user's {above}% is not allowed at Jellyfin's {maxResumePct}%)"
                : $"counts at stop ({Origin(target)})";
        }
        if (client == WatchIdentitySource.None)
            return $"counts at stop, not at {percent}%: player sent no session";
        if (!hasLength)
            return $"counts at stop, not at {percent}%: item has no length";
        return client == WatchIdentitySource.Device ? $"counts at stop once past {percent}%: player sent no session" : $"counts at {percent}%";
    }

    /// <summary>What a stop was judged on. The last report and the rule are only there when they are not the usual ones.</summary>
    public static string Details(StopDecision stop, TrackerTarget chosen) {
        PlaybackDecision decision = stop.Decision;
        return LogText.Details(
            ("credited", $"{LogText.Position(decision.CreditedTicks)} of {LogText.Position(decision.TargetTicks)} needed"),
            ("played", LogText.Position(decision.PlayedTicks)),
            ("restored", LogText.Position(decision.RestoredTicks)),
            ("skipped", new Dictionary<string, string> {
                ["recognised"] = LogText.Position(decision.RecognisedTicks),
                ["other"] = LogText.Position(decision.SkippedTicks),
                ["allowed"] = LogText.Position(decision.AllowanceTicks)
            }),
            ("target", Target(decision, chosen)),
            ("seekProtection", Protection(decision)),
            ("reports", decision.ProgressReports),
            ("lastReport", decision.LastPositionTicks == decision.PositionTicks ? null : LogText.Position(decision.LastPositionTicks)),
            ("matchedBy", Identity(decision)),
            ("judgedBy", stop.Verdict.Rule == WatchRule.Measured ? null : stop.Verdict.Rule.ToString()));
    }

    /// <summary>What told the watch apart, and anything unusual about how the event was matched to it.</summary>
    private static string Identity(PlaybackDecision decision) => decision.Identity switch {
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
    private static string Protection(PlaybackDecision decision) => decision.Policy is not { } policy ? "not applied"
        : policy.RecogniseSegments || policy.Protection == SeekProtection.Off ? policy.Protection.ToString() : $"{policy.Protection}, skip markers off";

    /// <summary>What the event was measured against, and the setting it came from or set aside.</summary>
    private static string Target(PlaybackDecision decision, TrackerTarget chosen) =>
        decision.AppliedPercent is int applied ? $"{applied}%, {Origin(chosen)}"
            : chosen.Percent is int unused ? $"stop, not the chosen {unused}%"
            : $"stop, {Origin(chosen)}";

    private static string Origin(TrackerTarget target) => target.Origin == TargetOrigin.User ? "user's choice" : "admin default";
}
