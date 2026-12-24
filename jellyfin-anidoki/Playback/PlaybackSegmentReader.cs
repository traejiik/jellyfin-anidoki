using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Logging;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Playback;

/// <summary>One marker as Jellyfin gave it, cut to the item.</summary>
public sealed record PlaybackSegment(MediaSegmentType Type, TickRange Range);

/// <summary>The parts of an item that people usually skip.</summary>
/// <param name="Ranges">What the markers cover together. Two providers often mark the same opening, so never add up <paramref name="Markers"/>.</param>
/// <param name="Markers">The usable markers, for the log.</param>
/// <param name="Ignored">How many markers were not usable.</param>
public sealed record PlaybackSegments(TickRanges Ranges, IReadOnlyList<PlaybackSegment> Markers, int Ignored) {
    public static readonly PlaybackSegments None = new(TickRanges.Empty, [], 0);

    /// <summary>The lookup failed, so nothing is known, not even that there are none.</summary>
    public static readonly PlaybackSegments Unread = new(TickRanges.Empty, [], 0);
}

/// <summary>
/// Reads an item's openings, endings, recaps, previews and commercials from Jellyfin's own media segments (H8.3). Whichever
/// plugins found them, Jellyfin stores them and leaves out providers the library has turned off, so none is needed here.
/// </summary>
public sealed class PlaybackSegmentReader(IMediaSegmentManager segments, ILibraryManager library, ILogger<PlaybackSegmentReader> logger) {
    /// <summary>A marker over this much of the item cannot be an opening or ending, and would let a jump past everything count.</summary>
    internal const double WholeItemShare = 0.9;

    private static readonly MediaSegmentType[] Types =
        [MediaSegmentType.Intro, MediaSegmentType.Outro, MediaSegmentType.Recap, MediaSegmentType.Preview, MediaSegmentType.Commercial];

    /// <summary>Reads the segments of the version that is playing. A failure is logged and gives <see cref="PlaybackSegments.Unread"/>, so it never stops a watch.</summary>
    /// <param name="versionId">The version of <paramref name="item"/> being played, or null for the item itself.</param>
    /// <param name="watchId">The watch they are read for, for the log.</param>
    public async Task<PlaybackSegments> ReadAsync(BaseItem item, Guid? versionId = null, Guid? watchId = null) {
        using IDisposable? label = logger.Label("Playback", watchId);
        try {
            BaseItem played = Version(item, versionId) ?? item;
            if (played.RunTimeTicks is not long runtime || runtime <= 0)
                return PlaybackSegments.None;
            var found = await segments.GetSegmentsAsync(played, Types, library.GetLibraryOptions(played), true).ConfigureAwait(false);
            PlaybackSegments read = Normalise(found, played.Id, runtime);
            Log(item, read);
            return read;
        } catch (OperationCanceledException) {
            // The playback ended first, and its stop says so.
        } catch (Exception exception) {
            logger.LogWarning("Could not read the skip markers of \"{ItemName}\": {ErrorMessage}", item.Name, exception.Message);
        }
        return PlaybackSegments.Unread;
    }

    /// <summary>
    /// Jellyfin reports the item on display even when another version of it plays, and each version has segments of its own.
    /// Null when the ID is not one of the item's versions.
    /// </summary>
    private Video? Version(BaseItem item, Guid? versionId) =>
        versionId is Guid id && id != item.Id && item is Video shown && library.GetItemById(id) is Video version
            && (version.PrimaryVersionId ?? version.Id) == (shown.PrimaryVersionId ?? shown.Id) ? version : null;

    private static PlaybackSegments Normalise(IEnumerable<MediaSegmentDto> found, Guid itemId, long runtime) {
        var markers = new List<PlaybackSegment>();
        int ignored = 0;
        foreach (MediaSegmentDto segment in found) {
            var range = new TickRange(Math.Max(0, segment.StartTicks), Math.Min(runtime, segment.EndTicks));
            if (segment.ItemId == itemId && Types.Contains(segment.Type) && range.End > range.Start && range.Length < runtime * WholeItemShare)
                markers.Add(new PlaybackSegment(segment.Type, range));
            else
                ignored++;
        }
        return new PlaybackSegments(TickRanges.Of(markers.Select(marker => marker.Range)), markers, ignored);
    }

    private void Log(BaseItem item, PlaybackSegments read) {
        if (!logger.IsEnabled(LogLevel.Debug))
            return;
        string ignored = read.Ignored == 0 ? "" : $" (ignored {read.Ignored} that cannot be used)";
        if (read.Markers.Count == 0)
            logger.LogDebug("\"{ItemName}\" has no skip markers{Ignored}", item.Name, ignored);
        else
            logger.LogDebug("\"{ItemName}\" has skip markers: {Markers}{Ignored}", item.Name, string.Join(", ", read.Markers.Select(Text).Distinct()), ignored);
    }

    private static string Text(PlaybackSegment marker) =>
        $"{marker.Type.ToString().ToLowerInvariant()} {LogText.Position(marker.Range.Start)}–{LogText.Position(marker.Range.End)}";
}
