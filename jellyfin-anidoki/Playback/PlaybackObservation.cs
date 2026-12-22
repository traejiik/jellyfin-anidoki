using MediaBrowser.Controller.Library;

namespace jellyfin_anidoki.Playback;

public enum PlaybackEventKind { Start, Progress, Stop }

/// <summary>
/// One playback event as it arrived: which player sent it and where it was. Copied out of Jellyfin's event, whose session
/// goes on changing. An empty identifier is null. It is read only to tell watches apart, and never logged.
/// </summary>
/// <param name="PlaySessionId">New for each playback. Some clients leave it out, and Jellyfin's own idle stop always does.</param>
/// <param name="IsAutomated">Jellyfin made the report itself, guessing the position. It goes on for five minutes after a client has vanished.</param>
/// <param name="SessionId">Jellyfin's session: one client on one device for one user, the same from one playback to the next.</param>
public sealed record PlaybackObservation(PlaybackEventKind Kind, string? PlaySessionId, string? SessionId = null, string? DeviceId = null,
    string? MediaSourceId = null, long? PositionTicks = null, bool IsPaused = false, bool PlayedToCompletion = false,
    bool IsAutomated = false) {
    public static PlaybackObservation From(PlaybackProgressEventArgs e, PlaybackEventKind kind) => new(kind, Known(e.PlaySessionId), Known(e.Session?.Id),
        Known(e.DeviceId), Known(e.MediaSourceId), e.PlaybackPositionTicks, e.IsPaused, e is PlaybackStopEventArgs { PlayedToCompletion: true }, e.IsAutomated);

    /// <summary>The strongest identifier the event carries.</summary>
    public WatchIdentitySource Strongest => PlaySessionId != null ? WatchIdentitySource.PlaySession
        : SessionId != null ? WatchIdentitySource.JellyfinSession
        : DeviceId != null ? WatchIdentitySource.Device : WatchIdentitySource.None;

    private static string? Known(string? id) => string.IsNullOrEmpty(id) ? null : id;
}
