using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.ManualMarks;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Resolution;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Progress;

/// <summary>One numbered episode of a season (or a movie, as episode 1) and the user's played state of it.</summary>
public sealed record LibraryEpisode(int Number, BaseItem Item, bool Played, bool Ignored, DateTime? LastPlayedDate = null);

/// <summary>A season's episodes and how to mark them played. The boundary between Sync to Jellyfin and Jellyfin's user data.</summary>
public interface IPlayedEpisodes {
    IReadOnlyList<LibraryEpisode> Episodes(LibrarySource source, Guid userId);

    /// <summary>Marks the items played now; a season is marked too when <paramref name="marksSeason"/> is true. Never unplays.</summary>
    void Mark(LibrarySource source, Guid userId, IReadOnlyList<BaseItem> items, bool marksSeason);

    bool SaveEpisode(Guid userId, LibraryEpisode expected, bool played, CancellationToken cancellationToken);
    void FinishUnplay(Guid userId, BaseItem item);
}

public sealed class JellyfinPlayedEpisodes(ILibraryManager library, IUserManager users, IUserDataManager userData, ILogger<JellyfinPlayedEpisodes> logger,
    ManualMarkStore manualMarks, CompletionLedger ledger)
    : IPlayedEpisodes {
    public IReadOnlyList<LibraryEpisode> Episodes(LibrarySource source, Guid userId) {
        if (users.GetUserById(userId) is not { } user || SourceKeys.Parse(source.Info.SourceKey) is not var (itemId, seasonNumber))
            return [];
        BaseItem? item = library.GetItemById(itemId);
        if (seasonNumber == null)
            return item is Movie movie ? [Entry(user, SyncSource.MovieProgress, movie)] : [];
        if (Season(item, seasonNumber.Value) is not { } season)
            return [];
        return season.GetEpisodes(user, new DtoOptions(false), false).OfType<Episode>()
            .Where(episode => episode.IndexNumber != null)
            .Select(episode => Entry(user, episode.IndexNumber!.Value, episode))
            .ToList();
    }

    public void Mark(LibrarySource source, Guid userId, IReadOnlyList<BaseItem> items, bool marksSeason) {
        if (users.GetUserById(userId) is not { } user || SourceKeys.Parse(source.Info.SourceKey) is not var (itemId, seasonNumber))
            return;
        var marker = new PlayedMarker(userData, logger);
        BaseItem? root = library.GetItemById(itemId);
        if (seasonNumber is { } number && Season(root, number) is { } season)
            marker.Mark(user, season, items.OfType<Episode>().ToList(), DateTime.UtcNow, marksSeason);
        else if (root is Movie movie && items.Count > 0)
            marker.MarkItem(user, movie, DateTime.UtcNow);
    }

    private static Season? Season(BaseItem? item, int number) =>
        (item as Series)?.Children.OfType<Season>().FirstOrDefault(season => season.IndexNumber == number);

    private LibraryEpisode Entry(User user, int number, BaseItem item) {
        var data = userData.GetUserData(user, item);
        return new(number, item, data is { Played: true }, SyncHelper.MediaShouldBeIgnored(item), data?.LastPlayedDate);
    }

    public bool SaveEpisode(Guid userId, LibraryEpisode expected, bool played, CancellationToken cancellationToken) {
        if (users.GetUserById(userId) is not { } user || library.GetItemById(expected.Item.Id) is not Episode episode
            || episode.IndexNumber != expected.Number || SyncHelper.MediaShouldBeIgnored(episode)
            || userData.GetUserData(user, episode) is not { } data || data.Played != expected.Played || data.LastPlayedDate != expected.LastPlayedDate)
            return false;
        cancellationToken.ThrowIfCancellationRequested();
        data.Played = played;
        data.LastPlayedDate = played ? DateTime.UtcNow : null;
        userData.SaveUserData(user, episode, data, UserDataSaveReason.UpdateUserData, CancellationToken.None);
        return true;
    }

    public void FinishUnplay(Guid userId, BaseItem item) {
        manualMarks.CancelForSource(userId, item.Id);
        ledger.EndWindow(userId, item.Id);
        if (users.GetUserById(userId) is not { } user || item is not Episode { Season: { } season }
            || userData.GetUserData(user, season) is not { Played: true } data)
            return;
        data.Played = false;
        data.LastPlayedDate = null;
        userData.SaveUserData(user, season, data, UserDataSaveReason.UpdateUserData, CancellationToken.None);
        manualMarks.CancelForSource(userId, season.Id);
    }
}

internal sealed record InboundSeasonPlan(LibrarySource Source, bool Resolved, IReadOnlyList<LibraryEpisode> ToMark,
    IReadOnlyList<LibraryEpisode> ToUnplay, bool MarksSeason, string Snapshot) {
    internal InboundPreviewSeason View() => new(Source.Info.SourceKey, SourceKeys.Parse(Source.Info.SourceKey)?.SeasonNumber,
        ToMark.Select(ViewEpisode).ToList(), ToUnplay.Select(ViewEpisode).ToList());

    private static InboundPreviewEpisode ViewEpisode(LibraryEpisode episode) => new(episode.Item.Id, episode.Number, episode.Item.Name);
}

internal sealed class InboundConfirmation(Guid userId, Guid itemId, ApiName provider, IReadOnlyList<string> snapshots,
    IReadOnlyList<(string Key, string Title)> sources) {
    private int _used;
    internal IReadOnlyList<string> Snapshots { get; } = snapshots;
    internal IReadOnlyList<(string Key, string Title)> Sources { get; } = sources;

    internal bool TryUse(Guid user, Guid item, ApiName tracker) =>
        userId == user && itemId == item && provider == tracker && Interlocked.Exchange(ref _used, 1) == 0;
}

/// <summary>Sync one series to Jellyfin using the progress read from one tracker.</summary>
public sealed class SeriesInbound(SeriesProgressReader reader, IPlayedEpisodes episodes, ILogger<SeriesInbound> logger, IMemoryCache previews) {
    public const string Step = "mark-played";
    internal const string StaleStep = "sync-preview-stale";
    internal const string StaleMessage = "Progress changed since this preview. Review the updated episodes before syncing.";

    internal async Task<InboundSyncPreview> Preview(SeriesItem item, Guid userId, ITrackerProvider tracker, bool applySavedMatches,
        CancellationToken cancellationToken) {
        var plans = await BuildPlans(item, userId, tracker, applySavedMatches, cancellationToken);
        var id = Guid.NewGuid();
        if (plans.Any(plan => plan.ToUnplay.Count > 0))
            previews.Set((typeof(InboundConfirmation), id), new InboundConfirmation(userId, item.Id, tracker.Name,
                plans.Select(plan => plan.Snapshot).ToList(),
                plans.Select(plan => (plan.Source.Info.SourceKey, SeasonTitle(item, plan.Source))).ToList()), TimeSpan.FromMinutes(5));
        return new(id, plans.Select(plan => plan.View()).ToList());
    }

    internal InboundConfirmation? TakePreview(Guid id, Guid user, Guid item, ApiName provider) {
        var key = (typeof(InboundConfirmation), id);
        if (!previews.TryGetValue(key, out InboundConfirmation? preview) || preview == null || !preview.TryUse(user, item, provider))
            return null;
        previews.Remove(key);
        return preview;
    }

    private async Task<IReadOnlyList<InboundSeasonPlan>> BuildPlans(SeriesItem item, Guid user, ITrackerProvider tracker,
        bool applySavedMatches, CancellationToken cancellationToken) {
        var plans = new List<InboundSeasonPlan>();
        foreach (var source in reader.Sources(item, user).OrderBy(source => SourceKeys.Parse(source.Info.SourceKey)?.SeasonNumber)
            .ThenBy(source => source.Info.SourceKey, StringComparer.Ordinal)) {
            cancellationToken.ThrowIfCancellationRequested();
            var season = await reader.Resolve(source, user, tracker, applySavedMatches, cancellationToken);
            plans.Add(Plan(season, episodes.Episodes(source, user), !item.IsMovie));
        }
        return plans;
    }

    internal async Task ApplyPreview(SeriesItem item, Guid user, ITrackerProvider tracker, bool applySavedMatches,
        InboundConfirmation confirmation, OperationContext operation) {
        IReadOnlyList<InboundSeasonPlan> plans;
        try {
            plans = await BuildPlans(item, user, tracker, applySavedMatches, operation.CancellationToken);
        } catch (TrackerFailureException) {
            RefusePreview(operation, tracker.Name, confirmation);
            return;
        }
        if (!confirmation.Snapshots.SequenceEqual(plans.Select(plan => plan.Snapshot))) {
            RefusePreview(operation, tracker.Name, confirmation);
            return;
        }

        int played = 0, unplayed = 0;
        operation.ReportProgress(0, plans.Count);
        for (int i = 0; i < plans.Count; i++) {
            var plan = plans[i];
            string title = SeasonTitle(item, plan.Source);
            int marked = 0, cleared = 0;
            bool failed = false, writeError = false;
            try {
                foreach (var episode in plan.ToUnplay) {
                    if (!episodes.SaveEpisode(user, episode, false, operation.CancellationToken)) {
                        failed = true;
                        break;
                    }
                    cleared++;
                    episodes.FinishUnplay(user, episode.Item);
                }
                if (!failed) {
                    foreach (var episode in plan.ToMark) {
                        if (!episodes.SaveEpisode(user, episode, true, operation.CancellationToken)) {
                            failed = true;
                            break;
                        }
                        marked++;
                    }
                }
                if (!failed && marked > 0 && plan.MarksSeason)
                    episodes.Mark(plan.Source, user, [], true);
            } catch (Exception error) when (error is not OperationCanceledException) {
                failed = writeError = true;
                logger.LogWarning("({Provider}) Could not sync \"{SeriesName}\" to Jellyfin: {ErrorMessage}", tracker.Name, title, error.Message);
            } finally {
                played += marked;
                unplayed += cleared;
                if (played + unplayed > 0)
                    operation.Message = AppliedMessage(played, unplayed);
            }
            var kind = failed ? OutcomeKind.Failed : marked + cleared > 0 ? OutcomeKind.Confirmed
                : plan.Resolved ? OutcomeKind.NoChange : OutcomeKind.Unresolved;
            string step = cleared > 0 ? "mark-unplayed" : Step;
            operation.Record(Outcome(tracker.Name, plan.Source, title, kind, step, null));
            operation.ReportProgress(i + 1, plans.Count);
            if (failed) {
                operation.Result = played + unplayed > 0 ? OperationState.Partial
                    : writeError ? OperationState.Failed : OperationState.Skipped;
                operation.Message = played + unplayed > 0
                    ? AppliedMessage(played, unplayed) + ". Review a new preview to continue."
                    : writeError ? "Could not apply the preview in Jellyfin. Check History in AniDōki settings." : StaleMessage;
                foreach (var skipped in plans.Skip(i + 1))
                    operation.Record(Outcome(tracker.Name, skipped.Source, SeasonTitle(item, skipped.Source), OutcomeKind.Skipped, "preview-not-applied", null));
                return;
            }
        }
        if (played + unplayed > 0)
            logger.LogInformation("({Provider}) Marked {Count} {Noun} of \"{SeriesName}\" as {Result}", tracker.Name, played > 0 ? played : unplayed,
                LogText.Plural(played > 0 ? played : unplayed, "episode"), item.Name, played == 0 ? "unplayed" : unplayed == 0 ? "played" : $"played and {unplayed} as unplayed");
        else
            logger.LogInformation("({Provider}) \"{SeriesName}\" is already played as far as {Tracker} says", tracker.Name, item.Name, tracker.Name);
    }

    private static void RefusePreview(OperationContext operation, ApiName provider, InboundConfirmation confirmation) {
        foreach (var source in confirmation.Sources)
            operation.Record(new ProviderWriteOutcome(provider, source.Key, source.Title, OutcomeKind.Skipped, null, null, false, StaleStep, false));
        operation.Result = OperationState.Skipped;
        operation.Message = StaleMessage;
    }

    private static string AppliedMessage(int played, int unplayed) {
        static string CountText(int count) => count == 1 ? "1 episode" : $"{count} episodes";
        return played == 0 ? $"Marked {CountText(unplayed)} unplayed"
            : unplayed == 0 ? $"Marked {CountText(played)} played"
            : $"Marked {CountText(played)} played and {CountText(unplayed)} unplayed";
    }

    internal async Task Run(SeriesItem item, Guid userId, ITrackerProvider tracker, bool applySavedMatches, OperationContext operation) {
        IReadOnlyList<LibrarySource> sources = reader.Sources(item, userId);
        operation.ReportProgress(0, sources.Count);
        for (int i = 0; i < sources.Count; i++) {
            operation.CancellationToken.ThrowIfCancellationRequested();
            LibrarySource source = sources[i];
            string title = SeasonTitle(item, source);
            try {
                SeasonMatch season = await reader.Resolve(source, userId, tracker, applySavedMatches, operation.CancellationToken);
                if (season.Match == null) {
                    logger.LogInformation("({Provider}) Could not find \"{SeriesName}\" on {Tracker}: {Reason}", tracker.Name, title, tracker.Name, OutcomeLog.Unresolved(season.Unresolved ?? ""));
                    operation.Record(Outcome(tracker.Name, source, title, OutcomeKind.Unresolved, "resolve", null));
                    continue;
                }
                IReadOnlyList<LibraryEpisode> library = episodes.Episodes(source, userId);
                var plan = Plan(season, library);
                var toMark = plan.ToMark;
                bool marksSeason = plan.MarksSeason;
                if (toMark.Count == 0) {
                    logger.LogInformation("({Provider}) \"{SeriesName}\" is already played {Reached}", tracker.Name, title, ReachedText(season, tracker.Name));
                    operation.Record(Outcome(tracker.Name, source, title, OutcomeKind.NoChange, Step, null));
                    continue;
                }
                episodes.Mark(source, userId, toMark.Select(episode => episode.Item).ToList(), marksSeason);
                logger.LogInformation("({Provider}) Marked {Count} {Noun} of \"{SeriesName}\" as played", tracker.Name, toMark.Count, LogText.Plural(toMark.Count, "episode"), title);
                operation.Record(Outcome(tracker.Name, source, title, OutcomeKind.Confirmed, Step, toMark.Max(episode => episode.Number)));
            } catch (TrackerFailureException e) {
                var (kind, step) = Execution.Executor.FailureKindOutcome(e.Kind);
                logger.LogWarning("({Provider}) Could not sync \"{SeriesName}\" to Jellyfin: {ErrorMessage}", tracker.Name, title, e.Message);
                operation.Record(Outcome(tracker.Name, source, title, kind, step, null));
            }
            operation.ReportProgress(i + 1, sources.Count);
        }
    }

    internal static InboundSeasonPlan Plan(SeasonMatch season, IReadOnlyList<LibraryEpisode> library, bool allowUnplay = false) {
        var toMark = new List<LibraryEpisode>();
        var toUnplay = new List<LibraryEpisode>();
        var snapshot = new List<object>();
        foreach (LibraryEpisode episode in library.OrderBy(episode => episode.Number).ThenBy(episode => episode.Item.Id)) {
            var mapped = season.Match is { } match ? RangeResolver.Map(match, episode.Number) as MappedEpisode : null;
            var state = mapped == null ? null : season.Entries.GetValueOrDefault(mapped.Target.Entry);
            if (allowUnplay)
                snapshot.Add(new {
                    episode.Item.Id,
                    episode.Item.Name,
                    episode.Number,
                    episode.Played,
                    episode.Ignored,
                    episode.LastPlayedDate,
                    Entry = mapped?.Target.Entry,
                    Position = mapped?.TargetEpisode,
                    Total = state?.TotalEpisodes,
                    List = state?.List
                });
            if (episode.Ignored || mapped == null || state == null)
                continue;
            if (!episode.Played && mapped.TargetEpisode <= Reached(state))
                toMark.Add(episode);
            else if (allowUnplay && episode.Played && state.List != null && mapped.TargetEpisode > Reached(state))
                toUnplay.Add(episode);
        }
        bool marksSeason = toUnplay.Count == 0 && library.Count > 0
            && library.All(episode => !episode.Ignored && (episode.Played || toMark.Contains(episode)));
        string key = allowUnplay ? JsonSerializer.Serialize(new {
            season.Source.Info.SourceKey,
            season.Origin,
            Resolved = season.Match != null,
            Revision = season.Match?.Revision,
            Episodes = snapshot
        }) : "";
        return new(season.Source, season.Match != null, toMark, toUnplay, marksSeason, key);
    }

    /// <summary>How far the tracker says the user is in an entry: its progress, or all of it once Completed.</summary>
    internal static int Reached(EntryState state) => state.List switch {
        null => 0,
        { Status: TrackerStatus.Completed } => state.TotalEpisodes > 0 ? Math.Max(state.TotalEpisodes, state.List.Progress) : int.MaxValue,
        { } list => list.Progress
    };

    /// <summary>How far the tracker is, for the log: its episode when the season is one entry with a known number.</summary>
    private static string ReachedText(SeasonMatch season, ApiName tracker) =>
        season.Entries.Count == 1 && Reached(season.Entries.Values.Single()) is > 0 and < int.MaxValue and var episode
            ? string.Create(CultureInfo.InvariantCulture, $"up to {tracker}'s episode {episode}") : $"as far as {tracker} says";

    private static string SeasonTitle(SeriesItem item, LibrarySource source) =>
        SourceKeys.Parse(source.Info.SourceKey)?.SeasonNumber is { } number
            ? string.Create(CultureInfo.InvariantCulture, $"{item.Name} season {number}")
            : item.Name;

    private static ProviderWriteOutcome Outcome(ApiName provider, LibrarySource source, string title, OutcomeKind kind, string step, int? progress) =>
        new(provider, source.Info.SourceKey, title, kind, progress, null, false, step, kind == OutcomeKind.Confirmed);
}
