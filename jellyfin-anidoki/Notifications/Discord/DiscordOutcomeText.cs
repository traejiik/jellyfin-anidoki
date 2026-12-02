using System;
using System.Linq;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;

namespace jellyfin_anidoki.Notifications.Discord;

/// <summary>
/// The Discord embed's tracker lines, worded as Web/OutcomeLinesJs.js words the web toasts.
/// </summary>
internal static class DiscordOutcomeText {
    internal const string SignInStep = "unauthorized";

    internal static string ProviderName(ApiName provider) => provider switch {
        ApiName.Mal => "MyAnimeList",
        _ => provider.ToString()
    };

    private static string? Reason(string step) => step switch {
        "already-watched" => "Episode already watched",
        "manual-forward-only" => "Already at or past this episode",
        "rewatch-disabled" => "Skipped · completed, and rewatching is off",
        "rewatch-unsupported" => "Skipped · rewatching is not supported",
        "plan-to-watch-only" => "Skipped · not on Plan to Watch",
        "match-ignored" => "Skipped · ignored by a saved match",
        _ => null
    };

    /// <summary>The resolver's reason codes for an unresolved result; any other code reads as no match.</summary>
    private static string Unresolved(string reason) => reason switch {
        "no-cour-covers-episode" or "past-entry-end" => "No entry covers this episode",
        "no-ids" or "no-anidb-id" => "No tracker IDs for this series",
        "no-season" => "Season not recognised",
        "sequel-fetch-failed" => "Couldn't read the next season",
        _ => "No matching entry found"
    };

    /// <summary>What happens next after a failed original update.</summary>
    internal static string FailureNote(ProviderWriteOutcome outcome) {
        if (outcome.Step == SignInStep)
            return $"Sign in to {ProviderName(outcome.Provider)} again.";
        return RetryQueue.Retries(outcome) ? "Will retry automatically." : "Not retried automatically.";
    }

    internal static string Result(ProviderWriteOutcome outcome, bool isMovie) {
        if (outcome.Kind != OutcomeKind.Confirmed)
            return Reason(outcome.Step) ?? outcome.Kind switch {
                OutcomeKind.NoChange => "Already up to date",
                OutcomeKind.Skipped => "Skipped",
                OutcomeKind.Unresolved => Unresolved(outcome.Reason),
                OutcomeKind.Failed => "Update failed",
                _ => "Update not confirmed"
            };
        var status = outcome.ConfirmedStatus?.ToString().Replace('_', ' ');
        if (isMovie || outcome.StatusOnly || !outcome.ConfirmedProgress.HasValue)
            return status ?? "Updated";
        var lead = outcome.ConfirmedStatus switch {
            Status.Watching when outcome.ConfirmedProgress == 1 => "Started watching",
            null => "Updated",
            _ => status
        };
        return $"{lead} · Episode {outcome.ConfirmedProgress}";
    }

    /// <summary>Cut at a word boundary and say so, instead of stopping mid-word.</summary>
    internal static string Shorten(string text, int max) {
        var runes = text.EnumerateRunes().ToArray();
        if (runes.Length <= max)
            return text;
        var cut = string.Concat(runes.Take(max - 1).Select(r => r.ToString()));
        var space = cut.LastIndexOf(' ');
        return (space > max / 2 ? cut[..space] : cut).TrimEnd() + "…";
    }

    /// <summary>One result: the outcome on its own line, with the entry it applied to and a failure's note as Discord subtext below it.</summary>
    /// <param name="isRetry">Leaves out the promise of another retry, since this one may have been the last.</param>
    internal static string Line(ProviderWriteOutcome outcome, string showTitle, bool isMovie, bool isRetry = false) {
        var named = !string.IsNullOrWhiteSpace(outcome.TargetTitle) &&
            !string.Equals(outcome.TargetTitle, showTitle, StringComparison.OrdinalIgnoreCase);
        var noted = outcome.Kind == OutcomeKind.Failed && !(isRetry && RetryQueue.Retries(outcome));
        return Result(outcome, isMovie) +
            (named ? "\n-# " + DiscordEmbedBuilder.Escape(Shorten(outcome.TargetTitle, 100)) : "") +
            (noted ? "\n-# " + FailureNote(outcome) : "");
    }
}
