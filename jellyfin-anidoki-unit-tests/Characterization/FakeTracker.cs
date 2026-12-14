using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Trackers.Annict;
using jellyfin_anidoki_unit_tests.Trackers.Kitsu;
using jellyfin_anidoki_unit_tests.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Trackers.Shikimori;
using jellyfin_anidoki_unit_tests.Trackers.Simkl;

namespace jellyfin_anidoki_unit_tests.Characterization;

/// <summary>
/// An in-memory tracker standing in for one provider's <see cref="ITrackerClient"/>. It follows the limits of that
/// provider's real client: Simkl cannot search or read by numeric ID, Annict and Shikimori read and write only with an
/// alternative ID, Simkl writes need cross IDs and the media kind, and MAL reads never carry a rewatch count. Reads
/// return copies; writes update the stored entry and are recorded in order.
/// </summary>
internal sealed class FakeTracker(ApiName provider) : ITrackerClient, IScoreFormatSource {
    private readonly Dictionary<int, Anime> _entries = new();

    public ApiName Provider => provider;

    public List<RecordedWrite> Writes { get; } = new();

    /// <summary>The identifiers each write was sent with, in the same order as <see cref="Writes"/>.</summary>
    public List<WriteContext> WriteContexts { get; } = new();

    /// <summary>What every search returns, regardless of the query, in order.</summary>
    public List<Anime> SearchResults { get; } = new();

    /// <summary>Entry IDs whose lookup returns null, as a transient provider error does.</summary>
    public HashSet<int> FailingIds { get; } = new();

    /// <summary>1-based numbers of write calls that return no receipt, as an unconfirmed request does.</summary>
    public HashSet<int> FailingWrites { get; } = new();

    /// <summary>Every numeric-ID read, in order, including reads that return null.</summary>
    public List<(int Id, bool Related)> Reads { get; } = new();

    /// <summary>How many cross-ID reads (Simkl's lookup) were made, including reads that return null.</summary>
    public int CrossIdReads { get; private set; }

    /// <summary>Reported on every read, as a real client's failed request does. Null reports nothing.</summary>
    public TrackerFailureKind? ReadFailure { get; set; }

    /// <summary>Reported on each write listed in <see cref="FailingWrites"/>.</summary>
    public TrackerFailureKind? WriteFailure { get; set; }

    /// <summary>The account's scoring format, as AniList reports it per user.</summary>
    public ScoreFormat? ScoreFormat { get; set; } = jellyfin_anidoki.Trackers.ScoreFormat.Point10Decimal;

    /// <summary>How many times the scoring format was asked for.</summary>
    public int ScoreFormatReads { get; private set; }

    /// <summary>Stores a score on this format's step, as a tracker with a fixed scale does; null stores it as sent.</summary>
    public ScoreFormat? ScoreGrid { get; set; }

    /// <summary>Writes a score but leaves it out of the acknowledgement, as a tracker that ignored the field would.</summary>
    public bool DropScoreAcknowledgement { get; set; }

    public Task<ScoreFormat?> GetScoreFormat() {
        ScoreFormatReads++;
        return Task.FromResult(ScoreFormat);
    }

    private bool ReadFails() {
        if (ReadFailure is not { } kind)
            return false;
        TrackerCallScope.Report(kind);
        return true;
    }

    private bool UsesAlternativeIds => provider is ApiName.Annict or ApiName.Shikimori;

    public Anime Add(Anime anime) {
        _entries[anime.Id] = Copy(anime, forRead: false);
        return anime;
    }

    public Task<List<Anime>?> SearchAnime(string query) {
        if (ReadFails() || provider == ApiName.Simkl)
            return Task.FromResult<List<Anime>?>(null);
        return Task.FromResult<List<Anime>?>(SearchResults
            .Select(result => Copy(_entries.TryGetValue(result.Id, out var stored) ? stored : result, forRead: true))
            .ToList());
    }

    public Task<Anime?> GetAnime(int id, string? alternativeId = null, bool getRelated = false) {
        Reads.Add((id, getRelated));
        if (ReadFails() || provider == ApiName.Simkl || (UsesAlternativeIds && alternativeId == null) || FailingIds.Contains(id) || !_entries.TryGetValue(id, out var anime))
            return Task.FromResult<Anime?>(null);
        return Task.FromResult<Anime?>(Copy(anime, forRead: true));
    }

    // Only Simkl resolves through cross IDs; every fixture keys its entry by the MAL ID.
    public Task<Anime?> GetAnime(ArmClient.OfflineDatabaseResponse ids, string title, bool getRelated = false) {
        CrossIdReads++;
        if (ReadFails() || provider != ApiName.Simkl || ids?.MyAnimeList is not int id || FailingIds.Contains(id) || !_entries.TryGetValue(id, out var anime))
            return Task.FromResult<Anime?>(null);
        return Task.FromResult<Anime?>(Copy(anime, forRead: true));
    }

    public Task<UpdateAnimeStatusResponse?> UpdateAnime(int animeId, int numberOfWatchedEpisodes, Status status,
        bool? isRewatching = null, int? numberOfTimesRewatched = null, DateTime? startDate = null, DateTime? endDate = null,
        string? alternativeId = null, ArmClient.OfflineDatabaseResponse? ids = null, bool? isShow = null, int? scoreRaw = null,
        bool clearScore = false, TrackerDateEdit? dateEdit = null) {
        // The real client sends nothing without the identifiers this provider writes by.
        if ((UsesAlternativeIds && alternativeId == null) || (provider == ApiName.Simkl && (ids == null || isShow == null)))
            return Task.FromResult<UpdateAnimeStatusResponse?>(null);
        Writes.Add(new RecordedWrite(animeId, numberOfWatchedEpisodes, status, isRewatching, numberOfTimesRewatched,
            startDate != null, endDate != null, scoreRaw, clearScore));
        WriteContexts.Add(new WriteContext(alternativeId, ids?.MyAnimeList, isShow));
        if (scoreRaw != null && ScoreGrid is { } grid)
            scoreRaw = ScoreScale.ToRaw(ScoreScale.ToDisplay(scoreRaw, grid), grid);
        if (FailingWrites.Contains(Writes.Count)) {
            if (WriteFailure is { } failure)
                TrackerCallScope.Report(failure);
            return Task.FromResult<UpdateAnimeStatusResponse?>(null);
        }
        int? previousCount = null;
        if (_entries.TryGetValue(animeId, out var stored)) {
            previousCount = stored.MyListStatus?.RewatchCount;
            stored.MyListStatus = new MyListStatus {
                Status = status,
                NumEpisodesWatched = numberOfWatchedEpisodes,
                IsRewatching = isRewatching ?? stored.MyListStatus?.IsRewatching ?? false,
                RewatchCount = numberOfTimesRewatched ?? previousCount,
                ScoreRaw = clearScore ? null : scoreRaw ?? stored.MyListStatus?.ScoreRaw
            };
        }
        // Echo what was written, as a tracker that stores the values does. The count comes from the server's record,
        // which MAL reports in its write response even though its reads do not.
        return Task.FromResult<UpdateAnimeStatusResponse?>(new UpdateAnimeStatusResponse {
            UsesAcknowledgementFields = true,
            AcknowledgedProgress = numberOfWatchedEpisodes,
            AcknowledgedStatus = status,
            AcknowledgedRewatching = isRewatching,
            AcknowledgedRewatchCount = numberOfTimesRewatched ?? previousCount,
            NumTimesRewatched = numberOfTimesRewatched ?? previousCount ?? 0,
            AcknowledgedScoreRaw = DropScoreAcknowledgement ? null : clearScore ? 0 : scoreRaw
        });
    }

    private Anime Copy(Anime source, bool forRead) => new() {
        Id = source.Id,
        AlternativeId = AlternativeIdFor(source),
        Title = source.Title,
        AlternativeTitles = source.AlternativeTitles,
        NumEpisodes = source.NumEpisodes,
        RelatedAnime = source.RelatedAnime?.Select(related => new RelatedAnime {
            RelationType = related.RelationType,
            // A relation without its node is copied as one, as a real read would return it.
            Anime = related.Anime is { } node ? new Anime { Id = node.Id, AlternativeId = AlternativeIdFor(node), MalId = node.MalId } : null
        }).ToList(),
        MyListStatus = forRead && provider == ApiName.Kitsu ? KitsuStatus(source.MyListStatus) : source.MyListStatus == null ? null : new MyListStatus {
            Status = source.MyListStatus.Status,
            NumEpisodesWatched = source.MyListStatus.NumEpisodesWatched,
            IsRewatching = source.MyListStatus.IsRewatching,
            // MAL's my_list_status has no field the client maps to RewatchCount, so MAL reads never carry one.
            RewatchCount = forRead && provider == ApiName.Mal ? null : source.MyListStatus.RewatchCount,
            ScoreRaw = source.MyListStatus.ScoreRaw
        }
    };

    /// <summary>
    /// Kitsu's client returns an empty status (Watching, 0, no count) for an entry not on the list, and
    /// ReconsumeCount ?? 0 for one that is, so a Kitsu read never carries a null status or, on the list, a null count.
    /// </summary>
    private static MyListStatus KitsuStatus(MyListStatus? stored) {
        if (stored == null || (stored.Status == Status.Watching && stored.NumEpisodesWatched == 0 && !stored.IsRewatching && stored.RewatchCount == null))
            return new MyListStatus();
        return new MyListStatus {
            Status = stored.Status,
            NumEpisodesWatched = stored.NumEpisodesWatched,
            IsRewatching = stored.IsRewatching,
            RewatchCount = stored.RewatchCount ?? 0,
            ScoreRaw = stored.ScoreRaw
        };
    }

    private string? AlternativeIdFor(Anime anime) => anime.AlternativeId ?? (UsesAlternativeIds ? $"alt-{anime.Id}" : null);
}

internal sealed record RecordedWrite(int EntryId, int Progress, Status Status, bool? Rewatching, int? RewatchCount,
    bool StartDate, bool EndDate, int? Score = null, bool ClearScore = false) {
    // The score part appears only when one was sent, so every approved line written before scores stays the same.
    public override string ToString() =>
        $"write(id={EntryId}, progress={Progress}, status={Status}, rewatching={Format(Rewatching)}, count={Format(RewatchCount)}, start={StartDate}, end={EndDate}{ScorePart})";

    private string ScorePart => ClearScore ? ", score=cleared" : Score is { } score ? $", score={score}" : "";

    private static string Format<T>(T? value) where T : struct => value?.ToString() ?? "-";
}

internal sealed record WriteContext(string? AlternativeId, int? MalId, bool? IsShow);
