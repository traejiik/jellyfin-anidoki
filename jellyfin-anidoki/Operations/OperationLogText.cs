using System.Collections.Generic;
using System.Linq;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Trackers;

namespace jellyfin_anidoki.Operations;

/// <summary>What the log calls an operation, and how it says the operation ended.</summary>
internal static class OperationLogText {
    /// <summary>The result of an operation that left every tracker as it was.</summary>
    public const string Nothing = "nothing to update";

    /// <summary>Goes before the short ID on every line of the operation.</summary>
    public static string Label(OperationKind kind) => kind switch {
        OperationKind.PreviewToTrackers or OperationKind.PreviewFromTrackers => "Preview",
        OperationKind.Edit => "Edit",
        OperationKind.ResolutionCheck => "Check",
        _ => "Sync"
    };

    /// <summary>One episode or movie sent to the trackers, not a list of them.</summary>
    public static bool IsOneUpdate(OperationKind kind) =>
        kind is OperationKind.Playback or OperationKind.WatchedToggle or OperationKind.ConfirmedManual or OperationKind.Retry;

    /// <summary>The operation in a sentence: "FLCL" episode 4, or: the sync to trackers (AniList).</summary>
    /// <param name="source">What it is about, as <see cref="OperationSources.Describe"/> or the caller worded it.</param>
    public static string Work(OperationKind kind, string source) => kind switch {
        OperationKind.SyncToTrackers => $"the sync to trackers ({source})",
        OperationKind.SyncFromTrackers => $"the sync from trackers ({source})",
        OperationKind.PreviewToTrackers => $"the preview of a sync to trackers ({source})",
        OperationKind.PreviewFromTrackers => $"the preview of a sync from trackers ({source})",
        OperationKind.ResolutionCheck => "the check of every match",
        OperationKind.Edit => $"the edit of {OperationSources.Quoted(source)}",
        _ => OperationSources.Quoted(source)
    };

    /// <summary>What an operation that ran to its end did. Null when there is nothing to say beyond that it finished.</summary>
    public static string? Result(OperationKind kind, IReadOnlyCollection<ProviderWriteOutcome> outcomes, string? message) {
        // Its own summary counts what the outcomes cannot, and work that gave up before any outcome says why.
        if (!string.IsNullOrWhiteSpace(message) && (outcomes.Count == 0 || !IsOneUpdate(kind)))
            return message.TrimEnd('.');
        if (outcomes.Count == 0)
            return IsOneUpdate(kind) || kind is OperationKind.SyncToTrackers or OperationKind.SyncFromTrackers ? Nothing : null;
        return IsOneUpdate(kind) ? ByTracker(outcomes) : ByEntry(outcomes);
    }

    private static string ByTracker(IReadOnlyCollection<ProviderWriteOutcome> outcomes) {
        int updated = outcomes.Where(Updated).Select(outcome => outcome.Provider).Distinct().Count();
        List<ApiName> failed = outcomes.Where(Failed).Select(outcome => outcome.Provider).Distinct().ToList();
        return Join(updated == 0 ? null : $"{updated} {LogText.Plural(updated, "tracker")} updated",
            failed.Count == 0 ? null : $"{failed.Count} failed ({string.Join(", ", failed)})");
    }

    private static string ByEntry(IReadOnlyCollection<ProviderWriteOutcome> outcomes) {
        int updated = outcomes.Count(Updated);
        int failed = outcomes.Count(Failed);
        return Join(updated == 0 ? null : $"{updated} updated", failed == 0 ? null : $"{failed} failed");
    }

    private static string Join(params string?[] parts) =>
        parts.Any(part => part != null) ? string.Join(", ", parts.Where(part => part != null)) : Nothing;

    private static bool Updated(ProviderWriteOutcome outcome) => outcome is { Kind: OutcomeKind.Confirmed, MeaningfulChange: true };

    private static bool Failed(ProviderWriteOutcome outcome) => outcome.Kind is OutcomeKind.Failed or OutcomeKind.Unconfirmed or OutcomeKind.Unresolved;
}
