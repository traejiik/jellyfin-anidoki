using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Trackers.Mal;

namespace jellyfin_anidoki.Trackers;

/// <summary>
/// Adapts one provider's <see cref="ITrackerClient"/> to <see cref="ITrackerProvider"/>. Differences in list state and
/// write sequences live here, and the client holds the provider's own calls and conversions.
/// </summary>
public sealed class TrackerProvider(ApiName name, ITrackerClient client, TimeProvider clock) : ITrackerProvider, ITrackerLibraryList {
    public ApiName Name => name;

    public ProviderCapabilities Capabilities { get; } = ProviderCapabilities.For(name);

    public async Task<IReadOnlyList<TrackerLibraryEntry>?> ReadLibraryList(CancellationToken cancellationToken) {
        if (client is not ITrackerLibraryClient library)
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        var entries = await Reading(() => library.ReadWholeList(cancellationToken), cancellationToken);
        if (entries == null)
            return null;
        var result = new List<TrackerLibraryEntry>(entries.Count);
        foreach (Anime anime in entries) {
            if (anime.Id <= 0 || ToListState(anime.MyListStatus) is not { } list)
                return null;
            result.Add(new TrackerLibraryEntry(new EntryRef(name, anime.Id, anime.AlternativeId), list, anime.NumEpisodes,
                anime.LibraryIsAiring, anime.NextAiringAtUtc));
        }
        return result;
    }

    public async Task<EntryState?> ReadEntry(EntryRef entry, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        Anime? anime = await Reading(() => entry.Lookup != null
            ? client.GetAnime(ToClientIds(entry.Lookup.Ids), entry.Lookup.Title)
            : client.GetAnime(entry.Id, entry.AlternativeId), cancellationToken);
        if (anime == null)
            return null;
        return new EntryState(entry, anime.NumEpisodes, ToListState(anime.MyListStatus), clock.GetUtcNow(), Titles(anime));
    }

    public async Task<IReadOnlyList<EntryCandidate>> Search(string title, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        List<Anime>? results = await Reading(() => client.SearchAnime(title), cancellationToken);
        return (results ?? [])
            .Select(anime => new EntryCandidate(new EntryRef(name, anime.Id, anime.AlternativeId), Titles(anime), anime.NumEpisodes))
            .ToArray();
    }

    public async Task<IReadOnlyList<EntryRelation>?> GetRelations(EntryRef entry, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        if (entry.Lookup != null)
            return null;
        Anime? anime = await Reading(() => client.GetAnime(entry.Id, entry.AlternativeId, getRelated: true), cancellationToken);
        return anime == null ? null : Relations(name, anime);
    }

    /// <summary>
    /// Maps an anime read with its relations to <see cref="EntryRelation"/>s of <paramref name="name"/>. A relation's
    /// <see cref="EntryRelation.MalId"/> is its own ID for MAL, Shikimori and Annict and AniList's <c>idMal</c>, when above 0.
    /// </summary>
    internal static IReadOnlyList<EntryRelation> Relations(ApiName name, Anime anime) => (anime.RelatedAnime ?? [])
        .Where(related => related.Anime != null)
        .Select(related => new EntryRelation(ToRelationKind(related.RelationType), new EntryRef(name, related.Anime!.Id, related.Anime.AlternativeId),
            related.Anime.Title ?? related.Anime.AlternativeTitles?.En ?? related.Anime.AlternativeTitles?.Synonyms?.FirstOrDefault(),
            related.Anime.MainPicture?.Medium ?? related.Anime.MainPicture?.Large,
            RelationMalId(name, related.Anime)))
        .ToArray();

    private static int? RelationMalId(ApiName name, Anime related) => name switch {
        ApiName.Mal or ApiName.Shikimori or ApiName.Annict when related.Id > 0 => related.Id,
        ApiName.AniList when related.MalId > 0 => related.MalId,
        _ => null
    };

    public async Task<EntryRef?> FindByCrossIds(ResolvedIds ids, string title, MediaKind kind, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        switch (name) {
            case ApiName.Mal:
                return Direct(ids.Mal);
            case ApiName.AniList:
                return Direct(ids.AniList);
            case ApiName.Kitsu:
                return Direct(ids.Kitsu);
            case ApiName.Simkl:
                if (ids.AniList is not > 0 && ids.Mal is not > 0 && ids.Kitsu is not > 0 && ids.AniDb is not > 0)
                    return null;
                Anime? anime = await Reading(() => client.GetAnime(ToClientIds(ids), title), cancellationToken);
                return anime == null ? null : new EntryRef(name, anime.Id, anime.AlternativeId, new CrossReference(ids, title, kind));
            default:
                // Annict and Shikimori are matched on the MAL ID among their search results.
                if (ids.Mal is not > 0)
                    return null;
                var candidates = await Search(title, cancellationToken);
                return candidates.FirstOrDefault(candidate => candidate.Entry.Id == ids.Mal)?.Entry;
        }
    }

    public async Task<ScoreFormat?> ReadScoreFormat(CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Capabilities.SupportsScore)
            return null;
        if (ScoreScale.FixedFormat(name) is { } format)
            return format;
        if (client is not IScoreFormatSource source)
            return null;
        return await ReadingValue(source.GetScoreFormat, cancellationToken);
    }

    public async Task<WriteReceipt?> Apply(EntryState current, EntryChange change, CancellationToken cancellationToken) {
        CheckScoreChange(change);
        if (change.DateEdit is { } dateEdit &&
            (!Capabilities.SupportsDates
                || dateEdit.ClearStartedOn && (!Capabilities.CanClearStartedOn || dateEdit.StartedOn.HasValue)
                || dateEdit.ClearFinishedOn && (!Capabilities.CanClearFinishedOn || dateEdit.FinishedOn.HasValue)))
            throw new ArgumentException("The tracker does not support this date change", nameof(change));
        using var calls = TrackerCallScope.Begin();
        WriteReceipt? receipt;
        try {
            receipt = await ApplyCalls(current, change, cancellationToken);
        } catch (Exception error) when (calls.Failure is not null && error is not ArgumentException && !cancellationToken.IsCancellationRequested) {
            // A failed request the client went on to use. Nothing more was sent after it.
            if (!calls.ResponseReceived)
                return null;
            throw new TrackerFailureException(calls.Failure.Value, error);
        }

        // A receipt means part of the write landed; the executor records it as partial.
        if (receipt == null && calls.Failure is { } failure && calls.ResponseReceived)
            throw new TrackerFailureException(failure);
        if (receipt is { Complete: true } && change.DateEdit is { } dates) {
            try {
                var saved = (await ReadEntry(current.Entry, cancellationToken))?.List;
                receipt = receipt with {
                    Complete = saved != null
                        && DateConfirmed(dates.StartedOn, dates.ClearStartedOn, saved.StartedOn)
                        && DateConfirmed(dates.FinishedOn, dates.ClearFinishedOn, saved.FinishedOn)
                        && DateOnlyEditPreserved(current.List, change, dates, saved)
                };
            } catch (TrackerFailureException) {
                receipt = receipt with { Complete = false };
            }
        }
        return receipt;
    }

    private static bool DateConfirmed(DateOnly? expected, bool clear, TrackerDate? actual) =>
        clear ? actual == null : expected is not { } date || actual == new TrackerDate(date.Year, date.Month, date.Day);

    private static bool DateOnlyEditPreserved(ListState? before, EntryChange change, TrackerDateEdit dates, ListState saved) {
        if (before == null || before.Status != change.Status || before.Progress != change.Progress || change.Score != null || change.ClearScore)
            return true;
        return saved.Status == before.Status && saved.Progress == before.Progress
            && (dates.StartedOn.HasValue || dates.ClearStartedOn || saved.StartedOn == before.StartedOn)
            && (dates.FinishedOn.HasValue || dates.ClearFinishedOn || saved.FinishedOn == before.FinishedOn);
    }

    /// <summary>A read fails closed: a failed sub-request must not look like an entry that is not on the list.</summary>
    private static async Task<T?> Reading<T>(Func<Task<T?>> read, CancellationToken cancellationToken) where T : class {
        using var calls = TrackerCallScope.Begin();
        T? result;
        try {
            result = await read();
        } catch (Exception error) when (calls.Failure is not null && !cancellationToken.IsCancellationRequested) {
            if (calls.Failure == TrackerFailureKind.NotFound)
                return null;
            throw new TrackerFailureException(calls.Failure.Value, error);
        }

        if (calls.Failure is { } failure && failure != TrackerFailureKind.NotFound)
            throw new TrackerFailureException(failure);
        return result;
    }

    /// <summary><see cref="Reading{T}"/> for a value result.</summary>
    private static async Task<T?> ReadingValue<T>(Func<Task<T?>> read, CancellationToken cancellationToken) where T : struct {
        using var calls = TrackerCallScope.Begin();
        T? result;
        try {
            result = await read();
        } catch (Exception error) when (calls.Failure is not null && !cancellationToken.IsCancellationRequested) {
            if (calls.Failure == TrackerFailureKind.NotFound)
                return null;
            throw new TrackerFailureException(calls.Failure.Value, error);
        }

        if (calls.Failure is { } failure && failure != TrackerFailureKind.NotFound)
            throw new TrackerFailureException(failure);
        return result;
    }

    /// <summary>A score change is checked before any request, so a rejected one sends nothing.</summary>
    private void CheckScoreChange(EntryChange change) {
        if (change.Score == null && !change.ClearScore)
            return;
        if (change.Score != null && change.ClearScore)
            throw new ArgumentException("A change cannot both set and clear the score", nameof(change));
        if (!Capabilities.SupportsScore)
            throw new ArgumentException($"{name} has no list score", nameof(change));
        if (change.Score is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(change), change.Score, "A score is 1–100");
    }

    private async Task<WriteReceipt?> ApplyCalls(EntryState current, EntryChange change, CancellationToken cancellationToken) {
        if (change.Rewatch != RewatchTransition.None) {
            if (!Capabilities.SupportsRewatch)
                throw new ArgumentException($"{name} does not support rewatching", nameof(change));
            if (change.Status != TrackerStatus.Completed && change.Rewatch != RewatchTransition.Stop)
                throw new ArgumentException("A rewatch change must target Completed", nameof(change));
        }
        if (change.RewatchCount is < 0 || change.RewatchCount.HasValue && !Capabilities.ReportsRewatchCount)
            throw new ArgumentException("The tracker does not accept a rewatch count", nameof(change));
        cancellationToken.ThrowIfCancellationRequested();
        // Status-only providers ignore progress; their status write has always sent 1.
        int progress = Capabilities.TracksProgress ? change.Progress : 1;
        switch (change.Rewatch) {
            case RewatchTransition.Start:
                switch (name) {
                    case ApiName.AniList:
                        // AniList does not accept rewatching and progress in one call.
                        var first = await Write(current, progress, Status.Completed, true, null,
                            change with { Score = null, ClearScore = false, DateEdit = null }, cancellationToken);
                        if (first == null)
                            return null;
                        var second = await Write(current, progress, Status.Completed, true, change.RewatchCount, change, cancellationToken);
                        return second ?? first with { Complete = false };
                    case ApiName.Kitsu:
                        return await Write(current, progress, Status.Rewatching, true, change.RewatchCount, change, cancellationToken);
                    case ApiName.Shikimori:
                        return await Write(current, progress, Status.Rewatching, null, change.RewatchCount, change, cancellationToken);
                    default:
                        return await Write(current, progress, Status.Completed, true, change.RewatchCount, change, cancellationToken);
                }
            case RewatchTransition.Continue:
                return name switch {
                    ApiName.Mal => await Write(current, progress, Status.Completed, true, change.RewatchCount, change, cancellationToken),
                    // Kitsu keeps reconsuming set on the entry; progress alone continues the rewatch.
                    ApiName.Kitsu => await Write(current, progress, Status.Watching, null, change.RewatchCount, change, cancellationToken),
                    _ => await Write(current, progress, Status.Rewatching, null, change.RewatchCount, change, cancellationToken)
                };
            case RewatchTransition.Finish:
                int? count = change.RewatchCount ?? current.List?.RewatchCount + 1;
                if (count != null)
                    return await Write(current, progress, Status.Completed, false, count, change, cancellationToken);
                // MAL's reads carry no count, so finish first and count from the receipt.
                var finished = await Write(current, progress, Status.Completed, false, null, change, cancellationToken);
                if (finished?.RewatchCount == null)
                    return finished == null ? null : finished with { Complete = false };
                int nextCount = finished.RewatchCount.Value + 1;
                var counted = await Write(current, progress, Status.Completed, false, nextCount,
                    change with { Score = null, ClearScore = false, DateEdit = null }, cancellationToken);
                return counted?.RewatchCount == nextCount
                    ? counted with { Complete = counted.Complete && finished.Complete, Score = finished.Score }
                    : (counted ?? finished) with { Complete = false };
            case RewatchTransition.Stop:
                Status nextStatus = ToClientStatus(change.Status);
                if (name != ApiName.AniList)
                    return await Write(current, progress, nextStatus, false, change.RewatchCount, change, cancellationToken);
                // AniList counts REPEATING -> COMPLETED unless the write supplies the existing repeat count.
                if ((change.RewatchCount ?? current.List?.RewatchCount) is not int repeat)
                    return null;
                var stopped = await Write(current, progress, nextStatus, false, repeat, change, cancellationToken);
                if (stopped?.RewatchCount is not int reported || reported == repeat || stopped.Rewatching != false)
                    return stopped;
                // Once AniList reports Completed, correcting an implicit increment no longer crosses the rewatch transition.
                var corrected = await Write(current, progress, nextStatus, false, repeat,
                    change with { Score = null, ClearScore = false, DateEdit = null }, cancellationToken);
                return corrected?.RewatchCount == repeat
                    ? corrected with { Complete = corrected.Complete && stopped.Complete, Score = stopped.Score }
                    : (corrected ?? stopped) with { Complete = false };
            default:
                // Completing an entry already on the list clears any rewatch flag the provider kept, as the sync always has.
                bool? cleared = change.Status == TrackerStatus.Completed && current.List != null && Capabilities.TracksProgress ? false : null;
                return await Write(current, progress, ToClientStatus(change.Status), cleared, change.RewatchCount, change, cancellationToken);
        }
    }

    private async Task<WriteReceipt?> Write(EntryState current, int progress, Status status, bool? rewatching, int? rewatchCount,
        EntryChange change, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        EntryRef entry = current.Entry;
        bool? isShow = entry.Lookup == null ? null : entry.Lookup.Kind == MediaKind.Series;
        int? scoreRaw = change.Score;
        bool clearScore = change.ClearScore;
        UpdateAnimeStatusResponse? response = await client.UpdateAnime(entry.Id, progress, status, rewatching, rewatchCount,
            change.StartDate, change.EndDate, entry.AlternativeId, entry.Lookup == null ? null : ToClientIds(entry.Lookup.Ids), isShow,
            scoreRaw, clearScore, change.DateEdit);
        if (response == null)
            return null;
        WriteReceipt receipt = ToReceipt(response);
        // A tracker with a fixed scale stores the score on its own step (MAL saves 85 as 9), so that is what it confirms.
        int? expected = clearScore ? 0 : OnTrackerStep(scoreRaw);
        if (expected == null)
            return receipt;
        int? acknowledged = response.AcknowledgedScoreRaw;
        return receipt with { Score = acknowledged is > 0 ? acknowledged : null, Complete = receipt.Complete && acknowledged == expected };
    }

    private int? OnTrackerStep(int? raw) =>
        ScoreScale.FixedFormat(name) is { } format ? ScoreScale.ToRaw(ScoreScale.ToDisplay(raw, format), format) : raw;

    private WriteReceipt ToReceipt(UpdateAnimeStatusResponse response) {
        int? progress = response.UsesAcknowledgementFields ? response.AcknowledgedProgress : response.NumEpisodesWatched;
        Status? status = response.UsesAcknowledgementFields ? response.AcknowledgedStatus : response.Status;
        bool? rewatching = response.UsesAcknowledgementFields ? response.AcknowledgedRewatching : response.IsRewatching;
        int? count = response.UsesAcknowledgementFields ? response.AcknowledgedRewatchCount : response.NumTimesRewatched;
        if (status == Status.Rewatching)
            rewatching = true;
        return new WriteReceipt(Capabilities.TracksProgress ? progress : null, status == null ? null : ToTrackerStatus(status.Value),
            rewatching, count, true);
    }

    private EntryRef? Direct(int? id) => id is > 0 ? new EntryRef(name, id.Value, null) : null;

    private ListState? ToListState(MyListStatus? status) {
        if (status == null)
            return null;
        // Kitsu's client reports a missing library entry as an empty status with no rewatch count.
        if (name == ApiName.Kitsu && status.RewatchCount == null)
            return null;
        bool rewatching = status.IsRewatching || status.Status == Status.Rewatching;
        return new ListState(rewatching ? TrackerStatus.Completed : ToTrackerStatus(status.Status), status.NumEpisodesWatched,
            rewatching, Capabilities.ReportsRewatchCount ? status.RewatchCount : null, Capabilities.SupportsScore ? status.ScoreRaw : null,
            status.StartedOn, status.FinishedOn);
    }

    private static EntryTitles Titles(Anime anime) => new(anime.Title, anime.AlternativeTitles?.En, anime.AlternativeTitles?.Ja,
        anime.AlternativeTitles?.Synonyms?.ToArray() ?? []);

    internal static TrackerStatus ToTrackerStatus(Status status) => status switch {
        Status.Watching => TrackerStatus.Watching,
        Status.Completed or Status.Rewatching => TrackerStatus.Completed,
        Status.On_hold => TrackerStatus.OnHold,
        Status.Dropped => TrackerStatus.Dropped,
        Status.Plan_to_watch => TrackerStatus.PlanToWatch,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    /// <summary>The status a write confirmed, for toasts and Sync History; null when it confirmed none.</summary>
    internal static Status? ConfirmedStatus(WriteReceipt? receipt) => receipt?.Status switch {
        null => null,
        TrackerStatus.Completed when receipt.Rewatching == true => Status.Rewatching,
        { } acknowledged => ToClientStatus(acknowledged)
    };

    internal static Status ToClientStatus(TrackerStatus status) => status switch {
        TrackerStatus.Watching => Status.Watching,
        TrackerStatus.Completed => Status.Completed,
        TrackerStatus.OnHold => Status.On_hold,
        TrackerStatus.Dropped => Status.Dropped,
        TrackerStatus.PlanToWatch => Status.Plan_to_watch,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    private static RelationKind ToRelationKind(RelationType type) => type switch {
        RelationType.Sequel => RelationKind.Sequel,
        RelationType.Prequel => RelationKind.Prequel,
        RelationType.Side_Story => RelationKind.SideStory,
        RelationType.Alternative_Version => RelationKind.AlternativeVersion,
        RelationType.Alternative_Setting => RelationKind.AlternativeSetting,
        _ => RelationKind.Other
    };

    private static ArmClient.OfflineDatabaseResponse ToClientIds(ResolvedIds ids) => new() {
        Anilist = ids.AniList,
        MyAnimeList = ids.Mal,
        Kitsu = ids.Kitsu,
        AniDb = ids.AniDb
    };
}
