using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Serialization;
using jellyfin_anidoki.Trackers.Mal;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.AnimeIds;

public class AnimeListHelpers {
    /// <summary>
    /// Look up a provider ID without caring about key casing.
    ///
    /// Jellyfin's ProviderIds dictionary is NOT reliably case-insensitive once an
    /// item has been round-tripped through the database, and metadata providers
    /// disagree about spelling: Shokofin writes "AniDB", while this plugin
    /// historically looked for "Anidb". The result was that every AniDB ID in a
    /// Shoko-backed library was invisible to the plugin, silently falling through
    /// to the TVDB code path.
    /// </summary>
    public static bool TryGetProviderId(Dictionary<string, string>? providerIds, string key, [NotNullWhen(true)] out string? value) {
        value = null;
        if (providerIds == null)
            return false;
        foreach (var providerId in providerIds) {
            if (string.Equals(providerId.Key, key, StringComparison.OrdinalIgnoreCase)) {
                value = providerId.Value;
                return true;
            }
        }

        return false;
    }

    public static bool HasProviderId(Dictionary<string, string>? providerIds, string key) {
        return TryGetProviderId(providerIds, key, out _);
    }

    /// <summary>
    /// Get the AniDb ID from the set of providers provided.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="providers">Dictionary of providers.</param>
    /// <param name="episodeNumber">Episode number.</param>
    /// <param name="seasonNumber">Season number.</param>
    /// <returns><c>how</c> says how the anime list placed the episode, for the log: null when the item's own ID was enough.</returns>
    public static async Task<(int? aniDbId, int? episodeOffset, string? how)> GetAniDbId(ILogger logger, Video video, int episodeNumber, int seasonNumber, AnimeListXml? animeListXml) {
        int aniDbId;
        string aniDbKey = "Anidb";

        // ---------------------------------------------------------------------
        // If the season already carries its own AniDB ID, trust it.
        //
        // Metadata providers such as Shokofin assign a distinct AniDB series ID
        // to every season and number that season's episodes 1..N relative to
        // that AniDB series. In that situation the anime-list XML lookup below
        // is not merely redundant, it is actively harmful: the XML's season
        // numbers and episodeoffset values are expressed in TVDB terms, so
        // re-deriving the ID collapses sequels back onto the parent series and
        // applies an offset that does not belong to AniDB numbering.
        // ---------------------------------------------------------------------
        if (video is Episode episodeWithSeasonAniDbId &&
            TryGetProviderId(episodeWithSeasonAniDbId.Season?.ProviderIds, aniDbKey, out var seasonAniDbIdRaw) &&
            int.TryParse(seasonAniDbIdRaw, out var seasonAniDbId)) {
            // -----------------------------------------------------------------
            // Trusting the season ID assumes "one Jellyfin season == one AniDB series".
            // Shokofin's season merging breaks that assumption: several AniDB series
            // are folded into a single season with continuous 1..N numbering, and
            // the season-level AniDB ID then describes only the FIRST of them.
            //
            // Shoko tags every episode with the series it really belongs to, so a
            // mismatch between the episode's "Shoko Series" and the season's is a
            // reliable, purely local signal that this season is merged.
            // -----------------------------------------------------------------
            bool haveSeasonShoko = TryGetProviderId(episodeWithSeasonAniDbId.Season?.ProviderIds, "Shoko Series", out var seasonShokoSeries);
            bool haveEpisodeShoko = TryGetProviderId(episodeWithSeasonAniDbId.ProviderIds, "Shoko Series", out var episodeShokoSeries);

            bool mergedSeason;
            if (!haveEpisodeShoko) {
                // No Shoko-assigned series on the episode so could be from a non-shoko provider. We can't be sure its merged.
                mergedSeason = false;
            } else if (!haveSeasonShoko) {
                // Episode level shoko tag but no season level tag; not entirely sure how this can happen but we should treat this as a merge just to be safe
                logger.LogWarning("Season {SeasonNumber} has no Shoko series tag but its episode has {EpisodeShokoSeries}, treating the season as merged", seasonNumber, episodeShokoSeries);
                mergedSeason = true;
            } else {
                mergedSeason = !string.Equals(seasonShokoSeries, episodeShokoSeries, StringComparison.OrdinalIgnoreCase);
            }

            if (!mergedSeason)
                return (seasonAniDbId, null, null);

            if (animeListXml?.Anime != null) {
                // Derive the TVDB season from the season's own AniDB row rather than
                // from Jellyfin's season index; the two disagree whenever the metadata
                // provider does not number seasons the way TVDB does.
                var seasonRow = animeListXml.Anime.FirstOrDefault(a => a.Anidbid == seasonAniDbId.ToString());
                if (seasonRow != null && int.TryParse(seasonRow.Defaulttvdbseason, out int tvdbSeason)) {
                    var relatedRows = animeListXml.Anime.Where(a => a.Tvdbid == seasonRow.Tvdbid).ToList();
                    var resolved = GetAniDbByEpisodeOffset(GetAbsoluteEpisodeNumber(episodeWithSeasonAniDbId), tvdbSeason, episodeNumber, relatedRows);
                    if (resolved.aniDbId != null)
                        return (resolved.aniDbId, resolved.episodeOffset, "in a season Shoko merged");
                }
            }

            logger.LogWarning("Could not split merged season {SeasonNumber}, using AniDB {AniDbId}: later parts may update the wrong entry", seasonNumber, seasonAniDbId);
            return (seasonAniDbId, null, null);
        }

        // A list without rows finds nothing, like a missing list.
        if (animeListXml?.Anime is not { } animeRows)
            return (null, null, null);
        Dictionary<string, string> providers;
        {
            if (video is Episode episode) {
                //Search for Anidb id at season level
                providers = HasProviderId(episode.Season.ProviderIds, aniDbKey) ? episode.Season.ProviderIds : episode.Series.ProviderIds;
            } else if (video is Movie movie) {
                providers = movie.ProviderIds;
            } else {
                return (null, null, null);
            }
        }

        if (TryGetProviderId(providers, aniDbKey, out string? aniDbProviderId)) {
            if (!int.TryParse(aniDbProviderId, out aniDbId))
                return (null, null, null);
            var foundAnime = animeRows.Where(anime => int.TryParse(anime.Anidbid, out int xmlAniDbId) &&
                                                               xmlAniDbId == aniDbId &&
                                                               (
                                                                   (video is Episode episode && HasProviderId(episode.Season?.ProviderIds, aniDbKey)) ||
                                                                   (int.TryParse(anime.Defaulttvdbseason, out int xmlSeason) &&
                                                                    xmlSeason == seasonNumber ||
                                                                    anime.Defaulttvdbseason == "a")
                                                               )
            ).ToList();
            switch (foundAnime.Count()) {
                case 1:
                    var related = animeRows.Where(anime => anime.Tvdbid == foundAnime.First().Tvdbid).ToList();
                    if (video is Episode episode && episode.Series.Children.OfType<Season>().Count() > 1 && related.Count > 1) {
                        // contains more than 1 season, need to do a lookup
                        var found = GetAniDbByEpisodeOffset(GetAbsoluteEpisodeNumber(episode), seasonNumber, episodeNumber, related);
                        if (found.aniDbId != null)
                            return found;
                        LogNotCovered(logger, video, seasonNumber, episodeNumber);
                    } else {
                        if (video is Episode episodeWithMultipleSeasons && episodeWithMultipleSeasons.Season.IndexNumber > 1) {
                            // user doesnt have full series; have to do season lookup
                            return SeasonLookup(seasonNumber, episodeNumber, related);
                        } else {
                            // is movie / only has one season / no related; just return the only result
                            return int.TryParse(related.First().Anidbid, out aniDbId) ? (aniDbId, null, null) : (null, null, null);
                        }
                    }

                    break;
                case > 1:
                    // here
                    logger.LogWarning("AniDB {AniDbId} is in the anime list more than once, trying the other IDs of \"{ItemName}\"", aniDbId, NameOf(video));
                    break;
                case 0:
                    LogNotCovered(logger, video, seasonNumber, episodeNumber);
                    break;
            }
        }

        //Search for tvdb id at series level
        {
            if (video is Episode episode) {
                providers = episode.Series.ProviderIds;
            }
        }

        string tvDbKey = "Tvdb";

        if (TryGetProviderId(providers, tvDbKey, out string? tvDbProviderId)) {
            if (!int.TryParse(tvDbProviderId, out var tvDbId))
                return (null, null, null);
            var related = animeRows.Where(anime => int.TryParse(anime.Tvdbid, out int xmlTvDbId) && xmlTvDbId == tvDbId).ToList();

            if (!related.Any())
                return (null, null, null);

            var first = related.First();
            if (related.Count() == 1) {
                return (
                    int.TryParse(first.Anidbid, out aniDbId) ? aniDbId : null,
                    int.TryParse(first.Episodeoffset, out var episodeOffset) ? episodeOffset : null,
                    null
                );
            }

            if (video is Episode episode && episode.Series.Children.OfType<Season>().Count() > 1) {
                var found = GetAniDbByEpisodeOffset(GetAbsoluteEpisodeNumber(episode), seasonNumber, episodeNumber, related);
                if (found.aniDbId != null)
                    return found;
            } else {
                if (video is Episode episodeWithMultipleSeasons && episodeWithMultipleSeasons.Season.IndexNumber > 1) {
                    // user doesnt have full series; have to do season lookup
                    return SeasonLookup(seasonNumber, episodeNumber, related);
                } else {
                    // is movie / only has one season / no related; just return the only result
                    return (
                        int.TryParse(first.Anidbid, out aniDbId) ? aniDbId : null,
                        int.TryParse(first.Episodeoffset, out var episodeOffset) ? episodeOffset : null,
                        null
                    );
                }
            }
        }

        return (null, null, null);
    }

    internal static (int? aniDbId, int? episodeOffset, string? how) GetAniDbByEpisodeOffset(int? absoluteEpisodeNumber, int seasonNumber, int episodeNumber, List<AnimeListAnime> related) {
        if (absoluteEpisodeNumber != null) {
            // -----------------------------------------------------------------
            // Match on the TVDB season as well as a genuine Start/End range.
            // Start and End are plain ints that default to 0 when the attribute
            // is absent, and the list is in raw document order, so matching on
            // the range alone lets the first entry with a wide mapping table
            // win - for a franchise like Bleach, the original 366-episode
            // series - while sequel entries, which carry no <mapping-list> at
            // all, could never be selected. The matched mapping's offset is
            // returned along with it.
            //
            // No need to remove offset here from absoluteEpisodeNumber as its
            // already cumulative (absolute).
            // -----------------------------------------------------------------
            AnimeListAnime? foundMapping = null;
            Mapping? foundRange = null;
            foreach (var animeListAnime in related) {
                var match = animeListAnime.MappingList?.Mapping?.FirstOrDefault(mapping =>
                    mapping.Tvdbseason == seasonNumber &&
                    mapping.Start > 0 && mapping.End > 0 &&
                    absoluteEpisodeNumber >= mapping.Start &&
                    absoluteEpisodeNumber <= mapping.End);
                if (match != null) {
                    foundMapping = animeListAnime;
                    foundRange = match;
                    break;
                }
            }

            if (foundMapping != null && foundRange != null)
                return (int.TryParse(foundMapping.Anidbid, out var aniDbId) ? aniDbId : null, foundRange.Offset, "by absolute number");
        }
        return SeasonLookup(seasonNumber, episodeNumber, related);
    }

    /// <summary>Says that the AniDB ID the item carries led nowhere in the anime list, so its other IDs are tried next.</summary>
    private static void LogNotCovered(ILogger logger, Video video, int seasonNumber, int episodeNumber) {
        if (video is Episode)
            logger.LogDebug("No anime list entry covers \"{ItemName}\" season {SeasonNumber} episode {EpisodeNumber}, trying its other IDs", NameOf(video), seasonNumber, episodeNumber);
        else
            logger.LogDebug("No anime list entry covers \"{ItemName}\", trying its other IDs", NameOf(video));
    }

    private static string? NameOf(Video video) => video is Episode episode ? episode.SeriesName ?? episode.Series?.Name : video.Name;

    internal static (int? aniDbId, int? episodeOffset, string? how) SeasonLookup(int seasonNumber, int episodeNumber, List<AnimeListAnime> related) {
        // First, consider mappings from absolute-numbered seasons. If there
        // are no matches, compare episode number against episodeoffset
        // attribute for each matching season number. Note that order is
        // important in this case: we do not want to match previous season
        // that would have lower episode offset.
        var foundMapping =
            related
                .Where(animeListAnime => animeListAnime.Defaulttvdbseason == "a")
                .FirstOrDefault(animeListAnime =>
                    animeListAnime.MappingList?.Mapping?.FirstOrDefault(mapping => mapping.Tvdbseason == seasonNumber
                    ) != null
                )
            ?? related
                .Where(animeListAnime => animeListAnime.Defaulttvdbseason == seasonNumber.ToString())
                .OrderBy(animeListAnime => int.TryParse(animeListAnime.Episodeoffset, out var n) ? n : 0)
                .LastOrDefault(animeListAnime =>
                    animeListAnime.Episodeoffset == null
                    || !int.TryParse(animeListAnime.Episodeoffset, out var episodeOffset)
                    || episodeOffset < episodeNumber
                );

        var tvdbSeasonMappings = foundMapping?.MappingList?.Mapping
            ?.Where(m => m.Tvdbseason == seasonNumber)
            .ToList();

        var specificMapping = tvdbSeasonMappings
            ?.FirstOrDefault(m =>
                m.Start > 0 && m.End > 0 &&
                episodeNumber - m.Offset >= m.Start &&
                episodeNumber - m.Offset <= m.End)
            ?? tvdbSeasonMappings?.FirstOrDefault();

        var resolvedOffset = specificMapping?.Offset ?? (int.TryParse(foundMapping?.Episodeoffset, out var episodeOffset)
            ? episodeOffset
            : (int?)null);

        return (
            int.TryParse(foundMapping?.Anidbid, out var aniDbId) ? aniDbId : null,
            resolvedOffset,
            // Jellyfin's season number against the list's TVDB one: where a provider numbers seasons differently, this finds the wrong entry.
            "by season"
        );
    }

    private static int? GetAbsoluteEpisodeNumber(Episode episode) {
        var previousSeasons = episode.Series.Children.OfType<Season>().Where(item => item.IndexNumber > 0 && item.IndexNumber < episode.Season.IndexNumber).ToList();
        int previousSeasonIndexNumber = -1;
        foreach (int indexNumber in previousSeasons.Select(item => item.IndexNumber).OfType<int>().OrderBy(item => item)) {
            if (previousSeasonIndexNumber == -1) {
                previousSeasonIndexNumber = indexNumber;
            } else {
                if (previousSeasonIndexNumber != indexNumber - 1) {
                    // series does not contain all seasons, cannot get absolute episode number
                    return null;
                }

                previousSeasonIndexNumber = indexNumber;
            }
        }

        var previousSeasonsEpisodeCount = previousSeasons.SelectMany(item => item.Children.OfType<Episode>()).Count();
        // this is presuming the user has all episodes
        return previousSeasonsEpisodeCount + episode.IndexNumber;
    }

    /// <summary>
    /// Get the season number of an AniDb entry.
    /// </summary>
    /// <param name="aniDbId"></param>
    /// <returns>Season.</returns>
    public static AnimeListAnime? GetAniDbSeason(int aniDbId, AnimeListXml? animeListXml) {
        if (animeListXml?.Anime is not { } animeRows)
            return null;

        return animeRows.FirstOrDefault(anime => int.TryParse(anime.Anidbid, out int xmlAniDbId) && xmlAniDbId == aniDbId);
    }


    public static IEnumerable<AnimeListAnime>? ListAllSeasonOfAniDbSeries(int aniDbId, AnimeListXml? animeListXml) {
        if (animeListXml?.Anime is not { } animeRows)
            return null;

        AnimeListAnime? foundXmlAnime = animeRows.FirstOrDefault(anime => int.TryParse(anime.Anidbid, out int xmlAniDbId) && xmlAniDbId == aniDbId);
        if (foundXmlAnime == null)
            return null;

        return animeRows.Where(anime => anime.Tvdbid == foundXmlAnime.Tvdbid);
    }

    [XmlRoot(ElementName = "anime")]
    public class AnimeListAnime {
        [XmlElement(ElementName = "name")] public string? Name { get; set; }

        [XmlElement(ElementName = "mapping-list")]
        public MappingList? MappingList { get; set; }

        [XmlAttribute(AttributeName = "anidbid")]
        public string? Anidbid { get; set; }

        [XmlAttribute(AttributeName = "tvdbid")]
        public string? Tvdbid { get; set; }

        [XmlAttribute(AttributeName = "defaulttvdbseason")]
        public string? Defaulttvdbseason { get; set; }

        [XmlAttribute(AttributeName = "episodeoffset")]
        public string? Episodeoffset { get; set; }

        [XmlAttribute(AttributeName = "tmdbid")]
        public string? Tmdbid { get; set; }
    }

    [XmlRoot(ElementName = "mapping-list")]
    public class MappingList {
        [XmlElement(ElementName = "mapping")] public List<Mapping>? Mapping { get; set; }
    }

    [XmlRoot(ElementName = "mapping")]
    public class Mapping {
        [XmlAttribute(AttributeName = "anidbseason")]
        public int Anidbseason { get; set; }

        [XmlAttribute(AttributeName = "tvdbseason")]
        public int Tvdbseason { get; set; }

        [XmlText] public string? Text { get; set; }

        [XmlAttribute(AttributeName = "start")]
        public int Start { get; set; }

        [XmlAttribute(AttributeName = "end")] public int End { get; set; }

        [XmlAttribute(AttributeName = "offset")]
        public int Offset { get; set; }
    }

    [XmlRoot(ElementName = "anime-list")]
    public class AnimeListXml {
        [XmlElement(ElementName = "anime")] public List<AnimeListAnime>? Anime { get; set; }
    }
}
