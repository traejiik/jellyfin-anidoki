using System.Linq;
using jellyfin_anidoki.Notifications.Discord;
using jellyfin_anidoki.Trackers.Mal;

namespace jellyfin_anidoki.Notifications;

/// <summary>
/// Phase 7 D10: the Jellyfin message that stands in for a toast the session did not fetch. It has no result lines, so the
/// heading names every tracker: "Logged to AniList and Kitsu: TRIGUN, episode 4". The words follow the toast's headings.
/// </summary>
public static class NativeMessageText {
    public const string Header = "AniDōki";

    /// <summary>How long Jellyfin shows the message.</summary>
    public const long TimeoutMs = 10_000;

    public static string Text(SyncOperationSummary summary) {
        var changed = summary.Outcomes.Where(o => o.Kind == OutcomeKind.Confirmed && o.MeaningfulChange).ToArray();
        string[] names = changed.Select(o => DiscordOutcomeText.ProviderName(o.Provider)).Distinct().ToArray();
        string trackers = names.Length < 2 ? string.Concat(names) : $"{string.Join(", ", names[..^1])} and {names[^1]}";
        string heading = changed.All(o => o.StatusOnly) ? $"Status updated on {trackers}"
            : changed.All(o => !o.StatusOnly && o.ConfirmedStatus == Status.Completed) ? $"Completed on {trackers}"
            : $"Logged to {trackers}";
        string episode = !summary.IsMovie && summary.EpisodeNumber is { } number ? $", episode {number}" : "";
        return $"{heading}: {summary.ShowTitle}{episode}";
    }
}
