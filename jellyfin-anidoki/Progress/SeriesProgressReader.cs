using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Resolution;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Progress;

/// <summary>One season's match for one tracker, with the entries it points at as the user's list holds them.</summary>
/// <param name="Match">Null when automatic resolution found nothing.</param>
/// <param name="Unresolved">Why <paramref name="Match"/> is null.</param>
internal sealed record SeasonMatch(LibrarySource Source, Match? Match, MatchOrigin Origin, string? Unresolved,
    IReadOnlyDictionary<EntryRef, EntryState> Entries);

/// <summary>
/// Builds the series view: each season the user syncs, each linked tracker's match for it (saved, else automatic), and
/// that tracker's entries with how far Jellyfin says the user is. Reads only; nothing is written.
/// </summary>
public sealed class SeriesProgressReader(ISeriesItems items, IMatchLibrary library, MatchStore matches, IMatchTrackers trackers,
    IAutomaticMatches automatic, ISeasonWatchState watchState, ScoreFormatCache formats, RecentMatches recent,
    ILogger<SeriesProgressReader> logger) {
    /// <summary>The user's linked trackers, the default first, so the popup shows it first.</summary>
    internal IReadOnlyList<ITrackerProvider> LinkedTrackers(Guid userId) =>
        TrackerOrder.Sort(trackers.Links(userId).Keys, trackers.Order(userId)).Select(provider => trackers.ForOwner(userId, provider))
            .OfType<ITrackerProvider>().ToList();

    /// <param name="only">Reads this one tracker, so the popup can show each as it answers; null reads every linked tracker.</param>
    /// <returns>Null when the item is not one the user can see, or none of its seasons syncs for them.</returns>
    public async Task<SeriesViewContract?> Read(Guid itemId, Guid userId, bool applySavedMatches, bool matchesLinkAvailable,
        CancellationToken cancellationToken, ApiName? only = null) {
        if (items.Find(itemId, userId) is not { } item || Sources(item, userId) is not { Count: > 0 } sources)
            return null;

        IReadOnlyDictionary<ApiName, Guid> links = trackers.Links(userId);
        var watchedBySeason = sources.Select(source => watchState.Watched(source.Last, userId)).ToArray();
        var reads = LinkedTrackers(userId).Where(tracker => only == null || tracker.Name == only)
            .Select(tracker => ReadTracker(RememberedReads.Of(tracker), links[tracker.Name])).ToList();

        // Overlap independent trackers while keeping one request at a time per tracker.
        var results = await Task.WhenAll(reads);
        var seasons = new List<SeasonViewContract>();
        for (int index = 0; index < sources.Count; index++) {
            LibrarySource source = sources[index];
            IReadOnlyList<WatchedEpisode> watched = watchedBySeason[index];
            seasons.Add(new SeasonViewContract(source.Info.SourceKey, SourceKeys.Parse(source.Info.SourceKey)?.SeasonNumber, source.Episodes,
                watched.Select(episode => episode.Number).Distinct().Order().ToList(), watched.Max(episode => episode.LastPlayed),
                results.Select(result => result.Rows[index]).ToList()));
        }

        return new SeriesViewContract(item.Id, item.Name, item.IsMovie, item.Year, item.EndYear, item.CommunityRating, item.OfficialRating, item.Status,
            item.Overview, item.PremiereDate, item.Images, sources.Sum(source => source.Episodes.Count), DefaultSeason(item, seasons),
            matchesLinkAvailable, results.Select(result => result.Account).ToList(), seasons);

        async Task<(TrackerAccountContract Account, List<SeasonTrackerContract> Rows)> ReadTracker(ITrackerProvider tracker, Guid generation) {
            var account = new TrackerAccountContract(tracker.Name, tracker.Capabilities.SupportsScore, await Format(userId, generation, tracker, cancellationToken),
                tracker.Capabilities.SupportsDates, tracker.Capabilities.CanClearStartedOn, tracker.Capabilities.CanClearFinishedOn);
            var rows = new List<SeasonTrackerContract>(sources.Count);
            for (int index = 0; index < sources.Count; index++) {
                cancellationToken.ThrowIfCancellationRequested();
                rows.Add(await Row(item, sources[index], watchedBySeason[index], userId, tracker, applySavedMatches, cancellationToken));
            }
            return (account, rows);
        }
    }

    /// <summary>The seasons of the item the user syncs, in order.</summary>
    internal IReadOnlyList<LibrarySource> Sources(SeriesItem item, Guid userId) =>
        item.SourceKeys.Select(key => library.Find(key, userId)).OfType<LibrarySource>().ToList();

    /// <summary>The match that applies to the user (saved, else automatic) and the entries it points at.</summary>
    internal async Task<SeasonMatch> Resolve(LibrarySource source, Guid userId, ITrackerProvider tracker, bool applySavedMatches, CancellationToken cancellationToken) {
        // Finding a match reads the same entries as reading its state.
        tracker = RememberedReads.Of(tracker);
        var (match, origin, unresolved) = await ResolveMatch(source, userId, tracker, applySavedMatches, cancellationToken);
        return new SeasonMatch(source, match, origin, unresolved,
            match == null ? new Dictionary<EntryRef, EntryState>() : await MatchResolver.ReadTargets(match, tracker, cancellationToken));
    }

    internal async Task<(Match? Match, MatchOrigin Origin, string? Unresolved)> ResolveMatch(LibrarySource source, Guid userId,
        ITrackerProvider tracker, bool applySavedMatches, CancellationToken cancellationToken) {
        Match? saved = applySavedMatches ? matches.GetEffective(userId, tracker.Name, source.Info.SourceKey, true) : null;
        if (saved != null)
            return (saved, saved.Scope.Owner == null ? MatchOrigin.Shared : MatchOrigin.Personal, null);
        DerivedSegmentation derived = await recent.Get(source, userId, tracker.Name,
            () => automatic.Derive(source, RememberedReads.Of(tracker), cancellationToken));
        return (derived.Match, MatchOrigin.Automatic, derived.Match == null ? derived.FailureReason ?? "not-found" : null);
    }

    private async Task<SeasonTrackerContract> Row(SeriesItem item, LibrarySource source, IReadOnlyList<WatchedEpisode> watched, Guid userId,
        ITrackerProvider tracker, bool applySavedMatches, CancellationToken cancellationToken) {
        SeasonMatch resolved;
        try {
            resolved = await Resolve(source, userId, tracker, applySavedMatches, cancellationToken);
        } catch (TrackerFailureException e) {
            logger.LogWarning("({Provider}) Could not read \"{SeriesName}\": {ErrorMessage}", tracker.Name, item.Name, e.Message);
            return new SeasonTrackerContract(tracker.Name, MatchOrigin.Automatic, null, e.Kind.ToString(), [], []);
        }
        return new SeasonTrackerContract(tracker.Name, resolved.Origin, resolved.Unresolved, null, Entries(resolved, watched), MatchRanges(resolved));
    }

    /// <summary>
    /// The match's episodes as runs that map to consecutive episodes of one entry, exceptions applied, whether or not the
    /// library has them. A run that reaches into an open range stays open: its ends are null.
    /// </summary>
    internal static IReadOnlyList<MatchRangeView> MatchRanges(SeasonMatch resolved) => Runs(resolved).Select(run => run.View).ToList();

    private static List<(EntryRef Entry, MatchRangeView View)> Runs(SeasonMatch resolved) {
        var runs = new List<(EntryRef Entry, MatchRangeView View)>();
        if (resolved.Match is not { } match)
            return runs;
        var starts = match.Ranges.Select(range => range.SourceStart).Concat(match.Exceptions.Select(exception => exception.SourceEpisode)).ToList();
        if (starts.Count == 0)
            return runs;
        int last = match.Ranges.Select(range => range.SourceEnd ?? range.SourceStart).Concat(starts).Max();
        for (int episode = starts.Min(); episode <= last; episode++) {
            if (RangeResolver.Map(match, episode) is not MappedEpisode mapped)
                continue;
            MatchTarget target = mapped.Target;
            if (runs.Count > 0 && runs[^1] is var (entry, view) && entry == target.Entry
                && episode - 1 == view.SourceEnd && mapped.TargetEpisode - 1 == view.TargetEnd) {
                runs[^1] = (entry, view with { SourceEnd = episode, TargetEnd = mapped.TargetEpisode });
                continue;
            }
            string title = resolved.Entries.GetValueOrDefault(target.Entry)?.Titles?.Main ?? target.Title;
            runs.Add((target.Entry, new MatchRangeView(episode, episode, mapped.TargetEpisode, mapped.TargetEpisode, EntryContract.From(target.Entry, title))));
        }
        if (runs.Count > 0 && match.Ranges.FirstOrDefault(range => range.SourceEnd == null) is { } open && runs[^1].View.SourceEnd == last
            && open.Contains(last) && runs[^1].Entry == open.Target.Entry)
            runs[^1] = (runs[^1].Entry, runs[^1].View with { SourceEnd = null, TargetEnd = null });
        return runs;
    }

    internal static IReadOnlyList<EntryViewContract> Entries(SeasonMatch resolved, IReadOnlyList<WatchedEpisode> watched) {
        if (resolved.Match is not { } match)
            return [];
        var reached = ProgressAggregator.ForWholeSeason(match, watched.Select(episode => episode.Number), resolved.Entries)
            .ToDictionary(progress => progress.Target.Entry, progress => progress.Progress);
        // The span is the match's, so an entry shows the episodes it covers even when the library lacks them.
        var spans = new Dictionary<EntryRef, (int First, int? Last)>();
        foreach (var (entry, view) in Runs(resolved)) {
            spans[entry] = spans.TryGetValue(entry, out var span)
                ? (Math.Min(span.First, view.SourceStart), span.Last is int end && view.SourceEnd is int next ? Math.Max(end, next) : null)
                : (view.SourceStart, view.SourceEnd);
        }
        return match.Targets.Select(target => {
            EntryState? state = resolved.Entries.GetValueOrDefault(target.Entry);
            (int First, int? Last)? span = spans.TryGetValue(target.Entry, out var found) ? found : null;
            return new EntryViewContract(target.Entry.Id, target.Entry.AlternativeId, state?.Titles?.Main ?? target.Title, state?.TotalEpisodes ?? 0,
                span?.First, span?.Last, state?.List?.Status, state?.List?.Progress, state?.List?.Score, state?.List?.Rewatching == true,
                reached.GetValueOrDefault(target.Entry), state?.List?.StartedOn?.ToIsoString(), state?.List?.FinishedOn?.ToIsoString(), state?.List?.RewatchCount);
        }).ToList();
    }

    private async Task<ScoreFormat?> Format(Guid userId, Guid generation, ITrackerProvider tracker, CancellationToken cancellationToken) {
        try {
            return await formats.Get(userId, generation, tracker, cancellationToken);
        } catch (TrackerFailureException e) {
            logger.LogWarning("({Provider}) Could not read the account's score format: {ErrorMessage}", tracker.Name, e.Message);
            return null;
        }
    }

    private static string? DefaultSeason(SeriesItem item, IReadOnlyList<SeasonViewContract> seasons) =>
        ProgressSources.ChooseDefault(item.OpenedSeason, seasons.Select(season => (season.SourceKey, season.LastPlayedUtc)));
}
