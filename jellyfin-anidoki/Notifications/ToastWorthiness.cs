using System.Collections.Generic;
using System.Linq;

namespace jellyfin_anidoki.Notifications;

/// <summary>What a playback toast is about: a confirmed change, a tracker left unchanged, or nothing worth showing.</summary>
public enum ToastKind { Silent, Confirmed, Attention }

/// <param name="Shown">The outcomes the toast lists: confirmed changes and every tracker that was not updated.</param>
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

        ProviderWriteOutcome[] shown = outcomes.Where(IsShown).ToArray();
        if (shown.Length == 0)
            return Silent;
        return new(shown.Any(outcome => outcome.Kind == OutcomeKind.Confirmed) ? ToastKind.Confirmed : ToastKind.Attention, shown);
    }

    private static bool IsShown(ProviderWriteOutcome outcome) => outcome.Kind switch {
        OutcomeKind.Confirmed => outcome.MeaningfulChange,
        OutcomeKind.Failed or OutcomeKind.Unconfirmed or OutcomeKind.Unresolved => true,
        // The sequel walk passing an earlier part is not news; the played entry's own skip is.
        OutcomeKind.Skipped => outcome.Step != MatchIgnoredStep && !outcome.EarlierPart,
        _ => false
    };
}
