using System;
using System.Collections.Concurrent;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Settings;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// Whether an item's playback can reach a tracker, by the admin's anime libraries, so nothing else is measured, stored or listed.
/// Players report every second and Jellyfin reads its libraries from disk, so an answer is kept for <see cref="KeptFor"/>.
/// </summary>
internal sealed class PlaybackLibraries(ILibraryManager library, AnimeListSource animeList, ILogger logger) {
    /// <summary>How long an answer is kept while the admin's list stays the same. A start always asks again.</summary>
    internal static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(1);

    /// <summary>Past this many items the answers start over.</summary>
    private const int MaxItems = 1000;

    private readonly ConcurrentDictionary<Guid, Answer> _answers = new();

    public bool Include(BaseItem item, bool starts, DateTimeOffset now) {
        if (Plugin.Instance?.PluginConfiguration.AnimeLibraries is not { Length: > 0 } chosen)
            return true;
        bool known = _answers.TryGetValue(item.Id, out Answer? last);
        if (!starts && last != null && ReferenceEquals(last.Chosen, chosen) && now < last.Until)
            return last.Included;
        bool included;
        try {
            included = LibraryFilter.InAnimeLibraries(chosen, library, animeList.Index, item);
        } catch (Exception error) {
            // The update checks again before it reaches a tracker, so measuring is the safe answer.
            logger.LogDebug("Could not check the library of \"{ItemName}\", measuring anyway: {ErrorMessage}", item.Name, error.Message);
            included = true;
        }
        if (!known && _answers.Count >= MaxItems)
            _answers.Clear();
        _answers[item.Id] = new Answer(included, chosen, now + KeptFor);
        if (!included && (starts || last is not { Included: false }))
            logger.LogDebug("Ignoring \"{ItemName}\": {Reason}", item.Name, LibraryFilter.WhyExcluded(chosen, library, item));
        return included;
    }

    private sealed record Answer(bool Included, AnimeLibrary[] Chosen, DateTimeOffset Until);
}
