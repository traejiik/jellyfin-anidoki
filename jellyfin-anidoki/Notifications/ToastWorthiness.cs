using System.Collections.Generic;
using System.Linq;

namespace jellyfin_anidoki.Notifications;

/// <summary>What a playback toast is about: a confirmed change, a tracker left unchanged, or nothing worth showing.</summary>
public enum ToastKind { Silent, Confirmed, Attention }

/// <param name="Shown">The outcomes the toast lists: all of them for a confirmed change, only the unchanged trackers' otherwise.</param>
public sealed record ToastVerdict(ToastKind Kind, ProviderWriteOutcome[] Shown);

/// <summary>
/// Phase 7 D3: the one rule for which playback results reach the toast, used by the publisher and the event store alike.
/// </summary>
internal static class ToastWorthiness {
    internal const string MatchIgnoredStep = "match-ignored";

    private static readonly ToastVerdict Silent = new(ToastKind.Silent, []);

    internal static ToastVerdict Classify(IReadOnlyList<ProviderWriteOutcome> outcomes) {
        if (outcomes.Count == 0)
            return Silent;
        if (outcomes.Any(outcome => outcome.Kind == OutcomeKind.Confirmed && outcome.MeaningfulChange))
            return new(ToastKind.Confirmed, outcomes.ToArray());

        ProviderWriteOutcome[] shown = outcomes.Where(outcome => IsShown(outcome, outcomes)).ToArray();
        return shown.Length == 0 ? Silent : new(ToastKind.Attention, shown);
    }

    private static bool IsShown(ProviderWriteOutcome outcome, IReadOnlyList<ProviderWriteOutcome> outcomes) => outcome.Kind switch {
        OutcomeKind.Failed or OutcomeKind.Unconfirmed or OutcomeKind.Unresolved => true,
        OutcomeKind.Skipped => outcome.Step != MatchIgnoredStep && !IsWalkSkip(outcome, outcomes),
        _ => false
    };

    // The sequel walk skipped an earlier part, while the same tracker updated, or found nothing to change on, another entry.
    private static bool IsWalkSkip(ProviderWriteOutcome skip, IReadOnlyList<ProviderWriteOutcome> outcomes) =>
        outcomes.Any(other => other.Provider == skip.Provider && other.TargetId != skip.TargetId &&
            other.Kind is OutcomeKind.Confirmed or OutcomeKind.NoChange);
}
