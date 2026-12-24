using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Trackers;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Resolution;

/// <summary>Tracker IDs the ID databases give for a source, and the episode offset the anime list applies.</summary>
/// <param name="AniDbOffset">The anime list's episode offset for this season, or null when it gave none.</param>
public sealed record SourceIds(ArmClient.OfflineDatabaseResponse Ids, int? AniDbOffset) {
    /// <summary>
    /// Movies have no season, so resolved IDs apply to them directly. Specials (season 0) keep using title search,
    /// which finds the OVA by name.
    /// </summary>
    public bool UseForSource(SyncSource source) => source.Kind == MediaKind.Movie || source.SeasonNumber != 0;

    // The ID path and the title path apply the offset differently, as they always have: the ID path subtracts it
    // unconditionally, the title path only when it is smaller than the episode. PR 13's planner replaces both with
    // mapping-driven numbers.

    /// <summary>The ID path's episode: the offset applies unconditionally.</summary>
    public int IdProgress(SyncSource source) =>
        source.Kind == MediaKind.Movie ? SyncSource.MovieProgress : source.EpisodeNumber - (AniDbOffset ?? 0);

    /// <summary>The title path's episode: the offset applies only when it is smaller than the episode.</summary>
    public int TitleProgress(SyncSource source) {
        if (source.Kind == MediaKind.Movie)
            return SyncSource.MovieProgress;
        int offset = AniDbOffset ?? 0;
        return offset < source.EpisodeNumber ? source.EpisodeNumber - offset : source.EpisodeNumber;
    }

    public ResolvedIds ToResolvedIds() => new(Ids.Anilist, Ids.MyAnimeList, Ids.Kitsu, Ids.AniDb);

    /// <summary>Why the source has no IDs when that is not just a gap in the ID databases, as an unresolved reason.</summary>
    public string? Problem { get; init; }

    public bool HasTrackerId => Ids.Anilist is > 0 || Ids.MyAnimeList is > 0 || Ids.Kitsu is > 0;

    /// <summary>The reason given when a movie's AniDB ID belongs to another title in the anime list.</summary>
    public const string AniDbConflict = "anidb-conflict";
}

/// <summary>Looks up a source's tracker IDs through the ARM server and the anime list. Logs as its caller.</summary>
public sealed class SourceIdResolver(ArmClient arm, AnimeListSource animeList, ILogger logger) {
    public Task<SourceIds> Resolve(SyncSource source) => Resolve(source, cachedOnly: false);

    internal async Task<SourceIds> Resolve(SyncSource source, bool cachedOnly, Lazy<Task<AnimeListHelpers.AnimeListXml?>>? localList = null) {
        SourceIds answer = await LookUp(source, cachedOnly, localList);
        // What Jellyfin holds matters only when it led nowhere. The guard keeps the line from being built when Debug is off.
        if (!answer.HasTrackerId && logger.IsEnabled(LogLevel.Debug))
            LogHeldIds(source);
        return answer;
    }

    private async Task<SourceIds> LookUp(SyncSource source, bool cachedOnly, Lazy<Task<AnimeListHelpers.AnimeListXml?>>? localList) {
        var episode = source.Item as Episode;
        // An episode whose series cannot be found has no IDs to look up; title search still runs.
        Series? series = episode?.Series;
        if (episode != null && series == null)
            return new SourceIds(new ArmClient.OfflineDatabaseResponse(), null);

        AnimeListIndex index = animeList.Index;
        MovieAniDbCheck? movieCheck = source.Item is Movie movie ? MovieAniDbCheck.For(movie, index) : null;
        ArmClient.OfflineDatabaseResponse? ids = null;
        (int? aniDbId, int? episodeOffset, string? how) aniDbId = (null, null, null);
        if (source.Item.ProviderIds != null && source.FallbackAniListId is int retrievedAniListId) {
            logger.LogDebug("Matched {Subject} to AniList {AniListId}", OperationSources.Quoted(source.Item), retrievedAniListId);
            ids = await arm.GetIds(retrievedAniListId, ArmClient.Source.Anilist, cachedOnly)
                ?? new ArmClient.OfflineDatabaseResponse { Anilist = retrievedAniListId };
        } else if (movieCheck is { Verdict: MovieAniDbVerdict.Trusted or MovieAniDbVerdict.Agrees or MovieAniDbVerdict.Replaced, AniDbId: int checkedAniDbId }) {
            // The anime list has no rows for many movies, so a confirmed AniDB ID goes straight to ARM.
            if (movieCheck.Verdict == MovieAniDbVerdict.Replaced) {
                AnimeListHelpers.TryGetProviderId(source.Item.ProviderIds, "AniDB", out string? heldAniDbId);
                logger.LogInformation("Using AniDB {ListAniDbId} for \"{ItemName}\" from its TMDB ID, not the AniDB {AniDbId} in Jellyfin",
                    checkedAniDbId, source.Item.Name, heldAniDbId);
            } else {
                logger.LogDebug("Matched {Subject} to AniDB {AniDbId}", OperationSources.Quoted(source.Item), checkedAniDbId);
            }
            ids = await LookUpAniDb(checkedAniDbId, cachedOnly);
        } else if (movieCheck is { Verdict: MovieAniDbVerdict.Conflicts }) {
            AnimeListHelpers.TryGetProviderId(source.Item.ProviderIds, "AniDB", out string? heldAniDbId);
            logger.LogWarning("Did not update \"{ItemName}\": its AniDB {AniDbId} belongs to another title, fix the movie's metadata",
                source.Item.Name, heldAniDbId);
            return new SourceIds(new ArmClient.OfflineDatabaseResponse(), null) { Problem = SourceIds.AniDbConflict };
        } else if (movieCheck is { Verdict: MovieAniDbVerdict.Unconfirmed or MovieAniDbVerdict.NotListed } && source.IdsOnly) {
            logger.LogDebug("Not using the AniDB ID of \"{ItemName}\" in a Mixed library: its TMDB and IMDb IDs do not back it up", source.Item.Name);
        } else if (episode != null
                       ? (AnimeListHelpers.HasProviderId(series!.ProviderIds, "Tvdb") ||
                          AnimeListHelpers.HasProviderId(episode.Season?.ProviderIds, "Anidb") ||
                          AnimeListHelpers.HasProviderId(series.ProviderIds, "Anidb"))
                       : source.Item.ProviderIds != null &&
                         AnimeListHelpers.HasProviderId(source.Item.ProviderIds, "Anidb")) {
            AnimeListHelpers.AnimeListXml? animeListXml = await (localList?.Value ?? animeList.Read(cachedOnly));
            aniDbId = await AnimeListHelpers.GetAniDbId(logger, source.Item, source.EpisodeNumber, source.SeasonNumber, animeListXml);
            if (aniDbId.aniDbId != null) {
                LogMatched(source, aniDbId.aniDbId.Value, aniDbId.episodeOffset, aniDbId.how);
                ids = await arm.GetIds(aniDbId.aniDbId.Value, ArmClient.Source.Anidb, cachedOnly);
                if (ids is null) {
                    ids = new ArmClient.OfflineDatabaseResponse {
                        AniDb = aniDbId.aniDbId
                    };
                } else if (ids.Anilist is null or 0 && ids.MyAnimeList is null or 0 && ids.Kitsu is null or 0) {
                    // ARM can know an ID and list no tracker for it. Said apart, or the title search would look like a fault here.
                    logger.LogDebug("ARM knows AniDB {AniDbId} but has no tracker IDs, searching by title instead", aniDbId.aniDbId.Value);
                }
            }
        } else if (source.IdsOnly && source.Kind == MediaKind.Movie
                   && AnimeListHelpers.TryGetProviderId(source.Item.ProviderIds, "Tmdb", out string? tmdbId)
                   && index.AniDbIdForMovie(tmdbId) is int movieAniDbId) {
            // A Mixed library's movie known only by TMDB: the anime list, which the library filter also checked,
            // maps it to AniDB. Other libraries keep resolving such movies by title, as before.
            logger.LogDebug("Matched \"{ItemName}\" to AniDB {AniDbId}, from TMDB {TmdbId}", source.Item.Name, movieAniDbId, tmdbId);
            ids = await LookUpAniDb(movieAniDbId, cachedOnly);
        }

        return new SourceIds(ids ?? new ArmClient.OfflineDatabaseResponse(), aniDbId.episodeOffset);
    }

    /// <summary>One line for the anime list's answer: the entry, and where it moved the episode, which episode there and how.</summary>
    private void LogMatched(SyncSource source, int aniDbId, int? offset, string? how) {
        if (source.Kind == MediaKind.Movie || how == null && offset is null or 0)
            logger.LogDebug("Matched {Subject} to AniDB {AniDbId}", OperationSources.Quoted(source.Item), aniDbId);
        else
            logger.LogDebug("Matched \"{SeriesName}\" season {SeasonNumber} episode {EpisodeNumber} to AniDB {AniDbId} episode {TargetEpisode}{How}",
                (source.Item as Episode)?.SeriesName, source.SeasonNumber, source.EpisodeNumber, aniDbId, source.EpisodeNumber - (offset ?? 0), how == null ? "" : ", " + how);
    }

    private void LogHeldIds(SyncSource source) {
        if (source.Item is not Episode episode) {
            logger.LogDebug("\"{ItemName}\" has {ProviderIds}", source.Item.Name, HeldIds(source.Item.ProviderIds));
            return;
        }
        logger.LogDebug("\"{SeriesName}\" has {ProviderIds}, and its season {SeasonNumber} has {SeasonProviderIds}", episode.SeriesName,
            HeldIds(episode.Series?.ProviderIds), source.SeasonNumber, HeldIds(episode.Season?.ProviderIds));
    }

    /// <summary>The IDs a match can use. Shoko's own code is long and says nothing here, so only its series number is kept.</summary>
    private static string HeldIds(Dictionary<string, string>? ids) {
        string[] held = (ids ?? []).Select(id => (Name: id.Key.ToLowerInvariant() switch {
            "anidb" => "AniDB",
            "tmdb" => "TMDB",
            "tvdb" => "TVDB",
            "imdb" => "IMDb",
            "shoko series" => "Shoko",
            "shoko" or "shoko group" or "custom" => null,
            _ => id.Key
        }, id.Value)).Where(id => id.Name != null).Select(id => $"{id.Name} {id.Value}").ToArray();
        return held.Length == 0 ? "no IDs" : "IDs " + string.Join(", ", held);
    }

    /// <summary>A movie's tracker IDs by its AniDB ID; the AniDB ID alone when ARM has none.</summary>
    private async Task<ArmClient.OfflineDatabaseResponse> LookUpAniDb(int aniDbId, bool cachedOnly) =>
        await arm.GetIds(aniDbId, ArmClient.Source.Anidb, cachedOnly)
        ?? new ArmClient.OfflineDatabaseResponse { AniDb = aniDbId };
}
