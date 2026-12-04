using System.Collections.Generic;
using System.Linq;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Notifications.Discord;

namespace jellyfin_anidoki.ManualMarks;

/// <summary>The sentence the manual card shows for a finished update, as the toast words the same results (Phase 7 D6).</summary>
internal static class ManualMarkReasons {
    internal static string For(ManualMarkState state, IReadOnlyList<ProviderWriteOutcome> outcomes) => state switch {
        ManualMarkState.Confirmed => "Trackers updated.",
        ManualMarkState.Partial => outcomes.Any(outcome => outcome.Kind == OutcomeKind.Failed)
            ? $"Some trackers updated. {Failures(outcomes)}"
            : "Some trackers updated. Other results need attention.",
        ManualMarkState.NoChange => "No tracker changes were needed.",
        ManualMarkState.Unconfirmed => $"The update may have taken effect. Check {Trackers(outcomes)} before retrying.",
        ManualMarkState.Failed => Failures(outcomes),
        ManualMarkState.Skipped => "Skipped by your tracking settings.",
        _ => "Check linking and tracking settings."
    };

    private static string Trackers(IReadOnlyList<ProviderWriteOutcome> outcomes) {
        string[] names = outcomes.Where(outcome => outcome.Kind == OutcomeKind.Unconfirmed)
            .Select(outcome => DiscordOutcomeText.ProviderName(outcome.Provider)).Distinct().ToArray();
        return names.Length < 2 ? string.Concat(names) : $"{string.Join(", ", names[..^1])} and {names[^1]}";
    }

    // One sentence when every failure reads the same; otherwise each names its tracker, as the sign-in one already does.
    private static string Failures(IReadOnlyList<ProviderWriteOutcome> outcomes) {
        ProviderWriteOutcome[] failed = outcomes.Where(outcome => outcome.Kind == OutcomeKind.Failed).ToArray();
        string[] notes = failed.Select(DiscordOutcomeText.FailureNote).Distinct().ToArray();
        if (notes.Length == 1)
            return notes[0];
        return string.Join(" ", failed.Select(outcome => outcome.Step == DiscordOutcomeText.SignInStep
            ? DiscordOutcomeText.FailureNote(outcome)
            : $"{DiscordOutcomeText.ProviderName(outcome.Provider)}: {DiscordOutcomeText.FailureNote(outcome)}").Distinct());
    }
}
