using System;
using System.Collections.Generic;
using System.Linq;
using jellyfin_anidoki.Logging;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki;

/// <summary>What a sync to trackers sends: the highest-numbered played episode of each season the user can see.</summary>
internal static class LatestWatchedEpisodes {
    public static List<Episode> For(Guid userId, IUserManager userManager, ILibraryManager libraryManager, ILogger logger) {
        var targets = new List<Episode>();
        foreach (Series series in SyncHelper.GetUsersJellyfinLibrary(userId, userManager, libraryManager, logger).OfType<Series>()) {
            var latest = OfSeries(series, userId, userManager, logger);
            if (latest == null) {
                logger.LogWarning("Synced nothing: user {UserId} is not in Jellyfin", LogLabel.Short(userId));
                return targets;
            }
            targets.AddRange(latest);
        }
        return targets;
    }

    internal static List<Episode>? OfSeries(Series series, Guid userId, IUserManager userManager, ILogger logger) {
        var latestEpisodes = new List<Episode>();
        var reached = new List<string>();

        var seasons = series.Children.OfType<Season>().ToList();
        var user = userManager.GetUserById(userId);
        if (user == null)
            return null;
        foreach (Season season in seasons) {
            if (season.IndexNumber == null) {
                logger.LogDebug("Skipped \"{SeriesName}\" {SeasonName}: no season number", series.Name, season.Name);
                continue;
            }

            IEnumerable<Episode> episodes = season.GetEpisodes(user, new DtoOptions(), false).OfType<Episode>().ToArray();
            if (!episodes.Any()) {
                logger.LogDebug("Skipped \"{SeriesName}\" season {SeasonNumber}: no episodes visible to the user", series.Name, season.IndexNumber);
                continue;
            }
            Episode? latestWatchedEpisode;

            try {
                latestWatchedEpisode = episodes.Where(episode => episode.UserData.Any(userData => userData.UserId == user.Id && userData.Played)).MaxBy(episode => episode.IndexNumber);
            } catch (Exception e) {
                logger.LogError(e, "Could not read the watched episodes of \"{SeriesName}\" season {SeasonNumber}", series.Name, season.IndexNumber);
                continue;
            }

            reached.Add($"season {season.IndexNumber} episode {latestWatchedEpisode?.IndexNumber ?? 0}");
            if (latestWatchedEpisode != null)
                latestEpisodes.Add(latestWatchedEpisode);
        }

        if (reached.Count > 0)
            logger.LogDebug("\"{SeriesName}\" is watched up to: {Seasons}", series.Name, string.Join(", ", reached));
        return latestEpisodes;
    }
}
