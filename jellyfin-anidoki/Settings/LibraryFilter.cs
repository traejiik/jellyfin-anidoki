using System;
using System.Collections.Generic;
using System.Linq;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Logging;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Settings;

/// <summary>Whether an item is synced, and how it may be matched.</summary>
public enum LibraryScope {
    /// <summary>Not synced.</summary>
    Excluded,

    /// <summary>Synced and matched normally.</summary>
    Included,

    /// <summary>Synced only through IDs or a saved match, never through title search: a Mixed library.</summary>
    IdsOnly
}

public static class LibraryFilter {
    /// <summary>Provider ID keys that mark a title in a Mixed library as anime, compared ignoring case.</summary>
    private static readonly string[] AnimeIdKeys = ["AniList", "AniDB", "MyAnimeList", "Kitsu"];

    /// <summary>Whether the item is synced at all. See <see cref="Scope(ILibraryManager, AnimeListIndex, ILogger, BaseItem)"/>.</summary>
    public static bool Includes(ILibraryManager libraryManager, AnimeListIndex animeList, ILogger logger, BaseItem item) =>
        Scope(libraryManager, animeList, logger, item) != LibraryScope.Excluded;

    /// <summary>
    /// The admin's anime libraries decide, for every user alike (D9). Until the admin chooses any, every library is
    /// scanned as Dedicated, which is what a user who never picked libraries had before 2.0.0.
    /// </summary>
    /// <param name="animeList">The anime list, which tells whether a movie in a Mixed library is anime.</param>
    public static LibraryScope Scope(ILibraryManager libraryManager, AnimeListIndex animeList, ILogger logger, BaseItem item) =>
        Scope(Plugin.Instance?.PluginConfiguration.AnimeLibraries, libraryManager, animeList, logger, item);

    internal static LibraryScope Scope(IReadOnlyCollection<AnimeLibrary>? animeLibraries, ILibraryManager libraryManager, AnimeListIndex animeList,
        ILogger logger, BaseItem item) {
        if (animeLibraries is null or { Count: 0 })
            return LibraryScope.Included;
        try {
            LibraryScope scope = AnimeScope(animeLibraries, libraryManager, animeList, item);
            if (scope == LibraryScope.Excluded && logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Ignoring \"{ItemName}\": {Reason}", item.Name, WhyExcluded(animeLibraries, libraryManager, item));
            return scope;
        } catch (Exception e) {
            using IDisposable? label = logger.Label("Libraries");
            logger.LogWarning(e, "Ignoring \"{ItemName}\": could not check its library", item.Name);
            return LibraryScope.Excluded;
        }
    }

    /// <summary>
    /// The items whose library is not Off, for a caller about to read many items: an Off library's titles are dropped
    /// before their seasons, episodes or user data are read, and without a line each. A Mixed library's titles stay, because
    /// whether one is anime is still decided per item by <see cref="Scope(ILibraryManager, AnimeListIndex, ILogger, BaseItem)"/>.
    /// Until the admin chooses any anime library, every item stays.
    /// </summary>
    public static IReadOnlyList<T> WithoutOffLibraries<T>(ILibraryManager libraryManager, ILogger logger, IEnumerable<T> items) where T : BaseItem =>
        WithoutOffLibraries(Plugin.Instance?.PluginConfiguration.AnimeLibraries, libraryManager, logger, items, item => item.GetTopParent()?.Path);

    internal static IReadOnlyList<T> WithoutOffLibraries<T>(IReadOnlyCollection<AnimeLibrary>? animeLibraries, ILibraryManager libraryManager,
        ILogger logger, IEnumerable<T> items, Func<T, string?> topFolderPath) where T : BaseItem {
        if (animeLibraries is null or { Count: 0 })
            return items.ToList();
        HashSet<string> folders;
        try {
            // The same lookup as LibrariesOf, made once for the whole list.
            var synced = animeLibraries.Where(entry => entry.Mode != AnimeLibraryMode.Off).Select(entry => entry.LibraryId).ToHashSet();
            folders = libraryManager.GetVirtualFolders()
                .Where(folder => Guid.TryParse(folder.ItemId, out Guid id) && synced.Contains(id))
                .SelectMany(folder => folder.Locations)
                .ToHashSet(StringComparer.Ordinal);
        } catch (Exception e) {
            // Each item is still checked on its own later, so reading everything is slower but never wrong.
            using IDisposable? label = logger.Label("Libraries");
            logger.LogWarning(e, "Could not read the anime libraries' folders, reading every library");
            return items.ToList();
        }
        return items.Where(item => topFolderPath(item) is { } path && folders.Contains(path)).ToList();
    }

    /// <summary>
    /// Whether the anime libraries sync the item, without logging: for listing many items at once. Throws as the
    /// library lookup does; a caller that cannot afford that catches it.
    /// </summary>
    public static bool InAnimeLibraries(IReadOnlyCollection<AnimeLibrary> animeLibraries, ILibraryManager libraryManager, AnimeListIndex animeList,
        BaseItem item) =>
        AnimeScope(animeLibraries, libraryManager, animeList, item) != LibraryScope.Excluded;

    /// <summary>Why an item the anime libraries leave out is left out, for the log.</summary>
    internal static string WhyExcluded(IReadOnlyCollection<AnimeLibrary> animeLibraries, ILibraryManager libraryManager, BaseItem item) =>
        LibrariesOf(libraryManager, item).Any(id => animeLibraries.Any(entry => entry.LibraryId == id && entry.Mode == AnimeLibraryMode.Mixed))
            ? "no anime ID, in a Mixed library"
            : "not in an anime library";

    private static LibraryScope AnimeScope(IReadOnlyCollection<AnimeLibrary> animeLibraries, ILibraryManager libraryManager, AnimeListIndex animeList,
        BaseItem item) =>
        ScopeIn(animeLibraries, LibrariesOf(libraryManager, item), () => HasAnimeId(item, animeList));

    /// <summary>The most permissive mode among the item's libraries. A library with no entry counts as Off.</summary>
    internal static LibraryScope ScopeIn(IReadOnlyCollection<AnimeLibrary> animeLibraries, IEnumerable<Guid> itemLibraries, Func<bool> hasAnimeId) {
        var modes = itemLibraries.Select(id => animeLibraries.FirstOrDefault(entry => entry.LibraryId == id)?.Mode).ToList();
        if (modes.Contains(AnimeLibraryMode.Dedicated))
            return LibraryScope.Included;
        if (modes.Contains(AnimeLibraryMode.Mixed) && hasAnimeId())
            return LibraryScope.IdsOnly;
        return LibraryScope.Excluded;
    }

    /// <summary>The libraries whose folders hold the item's top-level folder: the same lookup the per-user filter makes.</summary>
    internal static IReadOnlyList<Guid> LibrariesOf(ILibraryManager libraryManager, BaseItem item) {
        string? path = item.GetTopParent()?.Path;
        if (path == null)
            return [];
        return libraryManager.GetVirtualFolders()
            .Where(folder => folder.Locations.Contains(path))
            .Select(folder => Guid.TryParse(folder.ItemId, out Guid id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToList();
    }

    /// <summary>
    /// Whether the item, or the series and season it belongs to, carries an anime provider ID. A movie's AniDB ID counts
    /// only when <paramref name="animeList"/> ties it to the movie (<see cref="MovieAniDbCheck.Confirms"/>), because
    /// Jellyfin's AniDB plugin can give a Western film an anime's ID; a movie with no other anime ID also counts when the
    /// list maps its TMDB ID. Series TMDB IDs are a separate numbering and never count.
    /// </summary>
    internal static bool HasAnimeId(BaseItem item, AnimeListIndex? animeList = null) {
        BaseItem?[] carriers = item switch {
            Episode episode => [episode.Series, episode.Season],
            Season season => [season.Series, season],
            _ => [item]
        };
        bool movie = item is Movie;
        if (carriers.Any(carrier => carrier?.ProviderIds?.Any(pair =>
                AnimeIdKeys.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value)
                && !(movie && pair.Key.Equals("AniDB", StringComparison.OrdinalIgnoreCase))) == true))
            return true;
        if (item is not Movie film || animeList == null)
            return false;
        if (MovieAniDbCheck.For(film, animeList) is { } check)
            return check.Confirms;
        return AnimeListHelpers.TryGetProviderId(film.ProviderIds, "Tmdb", out string? tmdbId) && animeList.AniDbIdForMovie(tmdbId) != null;
    }
}
