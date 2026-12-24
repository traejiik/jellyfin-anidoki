using jellyfin_anidoki.Notifications.Discord;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Notifications;

/// <summary>
/// Writes the log line for one tracker outcome: what changed, or why nothing did. What needs someone to act, or stays behind on
/// the tracker, is a warning. The step codes stay in History; the log uses words.
/// </summary>
internal static class OutcomeLog {
    /// <param name="detail">Where the episode was going and what the entry looked like, when known.</param>
    public static void Write(ILogger logger, ProviderWriteOutcome outcome, OutcomeDetail? detail) {
        string title = string.IsNullOrWhiteSpace(outcome.TargetTitle) ? $"entry {outcome.TargetId}" : outcome.TargetTitle;
        string tracker = DiscordOutcomeText.ProviderName(outcome.Provider);
        string episode = Episode(outcome, detail) is int number ? $" to episode {number}" : "";
        switch (outcome.Kind) {
            case OutcomeKind.Confirmed:
                logger.LogInformation("({Provider}) Updated \"{Title}\" to {Change}", outcome.Provider, title, Confirmed(outcome, detail));
                break;
            case OutcomeKind.NoChange:
                logger.LogInformation("({Provider}) \"{Title}\" is already {Place}", outcome.Provider, title, Already(outcome, detail));
                break;
            case OutcomeKind.Skipped:
                logger.LogInformation("({Provider}) Skipped \"{Title}\": {Reason}", outcome.Provider, title, Skipped(outcome.Step, tracker, detail));
                break;
            case OutcomeKind.Unconfirmed:
                logger.LogWarning("({Provider}) Sent \"{Title}\"{Episode}, but {Tracker} did not confirm it", outcome.Provider, title, episode, tracker);
                break;
            default:
                logger.LogWarning("({Provider}) Could not update \"{Title}\"{Episode}: {Reason}", outcome.Provider, title, episode,
                    outcome.Kind == OutcomeKind.Unresolved ? Unresolved(outcome.Reason) : Failed(outcome.Step, tracker));
                break;
        }
    }

    /// <summary>A change in words: episode 4, continuing the rewatch.</summary>
    /// <param name="total">The entry's length; a single episode is not worth a number.</param>
    public static string Planned(EntryChange change, int? total, bool statusOnly) {
        string state = change.Rewatch switch {
            RewatchTransition.Start => "starting a rewatch",
            RewatchTransition.Continue => "continuing the rewatch",
            RewatchTransition.Finish => "finishing the rewatch",
            RewatchTransition.Stop => "stopping the rewatch",
            _ => Words(change.Status)
        };
        return statusOnly || total == 1 ? state : $"episode {change.Progress}, {state}";
    }

    private static string Confirmed(ProviderWriteOutcome outcome, OutcomeDetail? detail) {
        string? state = detail?.PlannedChange is { Rewatch: RewatchTransition.Start or RewatchTransition.Continue } ? "rewatching"
            : detail?.PlannedChange is { Rewatch: RewatchTransition.Finish } ? "completed again"
            : outcome.ConfirmedStatus is Status status ? Words(status) : null;
        if (outcome.StatusOnly || outcome.ConfirmedProgress is not int progress || state != null && detail?.PlannedAgainst?.TotalEpisodes == 1)
            return state ?? "the new state";
        return state == null ? $"episode {progress}" : $"episode {progress}, {state}";
    }

    private static string Already(ProviderWriteOutcome outcome, OutcomeDetail? detail) {
        if (detail?.PlannedAgainst is not { List: { } list } entry)
            return "up to date";
        string state = list.Rewatching ? "being rewatched" : Words(list.Status);
        if (outcome.StatusOnly || entry.TotalEpisodes == 1)
            return state;
        if (list.Rewatching && outcome.Step == "manual-sync-rewatch")
            return $"being rewatched, at episode {list.Progress}";
        return detail.TargetEpisode is int target && list.Progress > target ? $"further, at episode {list.Progress}" : $"at episode {list.Progress}";
    }

    private static string Skipped(string step, string tracker, OutcomeDetail? detail) => step switch {
        "rewatch-disabled" => "already completed, and rewatches are off",
        "rewatch-unsupported" => $"already completed, and {tracker} has no rewatches",
        "rewatch-unclear" => "not clear whether this is a rewatch",
        "plan-to-watch-only" when detail?.PlannedAgainst is { List: null } => "not on the list, and adding new titles is off",
        "plan-to-watch-only" => "not in Plan to watch, and only those titles are updated",
        "match-ignored" => "ignored in Matches",
        "preview-stale" => "changed since the preview",
        "cancelled" => "cancelled before its turn",
        "provider-stopped" => $"{tracker} did not take an earlier change",
        _ => step
    };

    internal static string Failed(string step, string tracker) => step switch {
        "stale" => "entry keeps changing",
        "unauthorized" => "sign-in expired, link the account again",
        "rate-limited" => "too many requests",
        "transient" => $"{tracker} did not answer",
        _ => $"{tracker} refused the change"
    };

    /// <summary>The resolver's reason codes; see <see cref="ProviderWriteOutcome.Reason"/>.</summary>
    internal static string Unresolved(string reason) => reason switch {
        "no-cour-covers-episode" or "past-entry-end" => "no season covers this episode",
        "no-ids" => "no anime ID, and Mixed libraries are not searched by title",
        "anidb-conflict" => "its AniDB ID belongs to another title",
        "sequel-fetch-failed" => "its next season could not be read",
        "not-found" => "matched entry could not be read",
        _ => "no match found"
    };

    private static int? Episode(ProviderWriteOutcome outcome, OutcomeDetail? detail) =>
        outcome.StatusOnly || detail?.PlannedAgainst?.TotalEpisodes == 1 ? null : detail?.PlannedChange?.Progress ?? detail?.TargetEpisode ?? detail?.SourceEpisode;

    internal static string Words(TrackerStatus status) => status switch {
        TrackerStatus.OnHold => "on hold",
        TrackerStatus.PlanToWatch => "plan to watch",
        _ => status.ToString().ToLowerInvariant()
    };

    private static string Words(Status status) => status.ToString().Replace('_', ' ').ToLowerInvariant();
}
