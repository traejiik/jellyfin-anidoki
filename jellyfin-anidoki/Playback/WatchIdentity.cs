using System;
using System.Collections.Generic;
using System.Linq;

namespace jellyfin_anidoki.Playback;

/// <summary>Why an event was given to the watch it was given to.</summary>
public enum WatchMatchReason {
    /// <summary>An identifier the watch already had.</summary>
    Known,
    /// <summary>The same player went on from the same place under another play session.</summary>
    SessionChanged,
    /// <summary>The event came from an older playback on the same player.</summary>
    Late,
    /// <summary>No watch fits, so the event begins one.</summary>
    NewPlayback,
    /// <summary>The player began again, so the event begins a new watch.</summary>
    StartedAgain
}

/// <summary>The watch an event belongs to, or null when it begins a new one.</summary>
/// <param name="Source">The identifier that decided it, which is also how far it can be trusted.</param>
internal sealed record WatchMatch(KnownWatch? Watch, WatchIdentitySource Source, WatchMatchReason Reason);

/// <summary>What tells one watch of an item apart from the same user's other watches of it.</summary>
internal class KnownWatch(DateTimeOffset beganAt) {
    /// <summary>A client that changes its play session does so a few times at most; only the latest are kept.</summary>
    private const int MaxPlaySessions = 8;

    private readonly List<string> _playSessions = [];

    public DateTimeOffset BeganAt { get; } = beganAt;
    public IReadOnlyList<string> PlaySessions => _playSessions;
    public string? SessionId { get; private set; }
    public string? DeviceId { get; private set; }
    public string? MediaSourceId { get; private set; }

    /// <summary>For a watch read from the database: its <see cref="PlaybackFingerprint.Player"/>, until the player reports again.</summary>
    public string? StoredPlayer { get; init; }

    /// <summary>For a watch read from the database: its <see cref="PlaybackFingerprint.Source"/>, until the player reports again.</summary>
    public string? StoredSource { get; init; }

    /// <summary>Jellyfin's start event was seen, not only later reports.</summary>
    public bool StartSeen { get; set; }

    /// <summary>The last thing that happened was a stop, or paused reports after one.</summary>
    public bool Stopped { get; set; }

    /// <summary>A report arrived since the last stop. Jellyfin's idle stop always follows one.</summary>
    public bool ReportedSinceStop { get; set; }

    /// <summary>The watch counted, or another watch of the item did. It stays closed: nothing measured on it counts again.</summary>
    public bool Finished { get; set; }

    public long? LastTicks { get; set; }
    public bool LastPaused { get; set; }
    public DateTimeOffset LastSeen { get; set; } = beganAt;

    /// <summary>Adds the event's identifiers, so a later event that carries only one of them still finds the watch.</summary>
    public void Learn(PlaybackObservation seen) {
        if (seen.PlaySessionId is { } play && !_playSessions.Contains(play)) {
            if (_playSessions.Count == MaxPlaySessions)
                _playSessions.RemoveAt(0);
            _playSessions.Add(play);
        }
        SessionId ??= seen.SessionId;
        DeviceId ??= seen.DeviceId;
        MediaSourceId = seen.MediaSourceId ?? MediaSourceId;
    }
}

/// <summary>
/// Decides which watch a playback event belongs to, among one user's watches of one item (H8.2). A play session decides when the
/// watch is known by it, then the Jellyfin session, then the device. Watches on different players are never joined. Pure: it
/// changes nothing, so its rules can be tested on their own.
/// </summary>
internal static class WatchIdentity {
    /// <summary>Jellyfin raises each event on its own thread, so the end of one playback and the start of the next can cross within this.</summary>
    public static readonly TimeSpan OverlapWindow = TimeSpan.FromSeconds(5);

    /// <summary>A jump within this is imprecise reporting, not a move to another place.</summary>
    public static readonly TimeSpan PositionTolerance = TimeSpan.FromSeconds(30);

    /// <summary>Playback is followed across a silence of at most this; a longer one proves nothing about where the player went.</summary>
    private static readonly TimeSpan MaxSilence = TimeSpan.FromMinutes(1);

    /// <param name="newestFirst">The user's watches of the item, the one that began last first.</param>
    public static WatchMatch Resolve(PlaybackObservation seen, DateTimeOffset now, IReadOnlyList<KnownWatch> newestFirst) {
        if (seen.PlaySessionId is { } play) {
            List<KnownWatch> known = newestFirst.Where(watch => watch.PlaySessions.Contains(play)).ToList();
            if (known.Count > 0)
                return Among(known, seen, now, WatchIdentitySource.PlaySession);
        }

        List<KnownWatch> samePlayer = newestFirst.Where(watch => SamePlayer(watch, seen)).ToList();
        if (samePlayer.Count == 0)
            return new WatchMatch(null, seen.Strongest, WatchMatchReason.NewPlayback);
        KnownWatch newest = samePlayer[0];
        WatchIdentitySource player = (newest.SessionId ?? newest.StoredPlayer) != null && seen.SessionId != null ? WatchIdentitySource.JellyfinSession
            : seen.DeviceId != null ? WatchIdentitySource.Device : WatchIdentitySource.None;
        if (seen.PlaySessionId == null)
            return Among(samePlayer, seen, now, player);

        // A play session no watch has: the same playback under a new one, or a new playback.
        bool joins = seen.Kind switch {
            PlaybackEventKind.Start => AwaitsStart(newest, now) && newest.PlaySessions.Count == 0,
            // A watch from the database has lost its play sessions, so a tab that was open across a restart is found by its place.
            PlaybackEventKind.Stop => (!newest.Stopped || newest is { StoredPlayer: not null, PlaySessions.Count: 0 }) && GoesOn(newest, seen, now),
            _ => GoesOn(newest, seen, now)
        };
        return joins ? new WatchMatch(newest, player, WatchMatchReason.SessionChanged)
            : new WatchMatch(null, WatchIdentitySource.PlaySession, WatchMatchReason.NewPlayback);
    }

    /// <summary>Picks from the watches the identifier fits: the newest, unless the event is a leftover of an older one or begins another.</summary>
    private static WatchMatch Among(List<KnownWatch> watches, PlaybackObservation seen, DateTimeOffset now, WatchIdentitySource source) {
        KnownWatch newest = watches[0];
        if (seen.Kind != PlaybackEventKind.Start && !GoesOn(newest, seen, now)
            && watches.Skip(1).FirstOrDefault(older => LeftOver(older, newest, seen, now)) is { } late)
            return new WatchMatch(late, source, WatchMatchReason.Late);
        return BeginsAgain(newest, seen, now, source)
            ? new WatchMatch(null, source, WatchMatchReason.StartedAgain)
            : new WatchMatch(newest, source, WatchMatchReason.Known);
    }

    /// <summary>Whether both came from one player. Without any identifier an event can only be matched to a watch that has none either.</summary>
    public static bool SamePlayer(KnownWatch watch, PlaybackObservation seen) {
        if (watch is { SessionId: null, DeviceId: null, StoredPlayer: { } stored })
            return stored.Length > 0 && stored == PlaybackFingerprint.Player(seen.SessionId, seen.DeviceId);
        if (watch.SessionId != null && seen.SessionId != null)
            return watch.SessionId == seen.SessionId;
        if (watch.DeviceId != null && seen.DeviceId != null)
            return watch.DeviceId == seen.DeviceId;
        return seen.Strongest == WatchIdentitySource.None && watch is { SessionId: null, DeviceId: null, PlaySessions.Count: 0 };
    }

    /// <summary>
    /// An event that fits an older watch and not the newest: it crossed with the next playback's start, or it comes from a
    /// second tab of the same browser, still paused where the older watch was left.
    /// </summary>
    private static bool LeftOver(KnownWatch older, KnownWatch newest, PlaybackObservation seen, DateTimeOffset now) {
        if (!GoesOn(older, seen, now))
            return false;
        bool crossed = now - newest.BeganAt < OverlapWindow;
        bool stillPaused = older.LastPaused && Math.Abs((seen.PositionTicks - older.LastTicks) ?? 0) <= TimeSpan.TicksPerSecond
            && (seen.Kind == PlaybackEventKind.Stop ? older.ReportedSinceStop : seen.IsPaused);
        return crossed || stillPaused;
    }

    /// <summary>Whether the event begins a new watch on a player whose newest watch is <paramref name="watch"/>.</summary>
    private static bool BeginsAgain(KnownWatch watch, PlaybackObservation seen, DateTimeOffset now, WatchIdentitySource source) {
        bool exact = source == WatchIdentitySource.PlaySession;
        switch (seen.Kind) {
            case PlaybackEventKind.Start:
                // The same play session starting twice is one playback, unless its watch had counted and the player stopped or went back.
                return !AwaitsStart(watch, now) && (!exact || watch.Finished && (watch.Stopped || !GoesOn(watch, seen, now)));
            case PlaybackEventKind.Progress:
                if (!exact && !SameSource(watch, seen) || source == WatchIdentitySource.Device && !GoesOn(watch, seen, now))
                    return true;
                // The start was missed: the player had stopped, and now plays near the beginning again.
                return watch.Stopped && !seen.IsPaused && seen.PositionTicks <= PositionTolerance.Ticks
                    && watch.LastTicks - seen.PositionTicks > PositionTolerance.Ticks;
            default:
                return false;
        }
    }

    /// <summary>The watch began moments ago from a report or a stop, so its start event can still be on its way.</summary>
    private static bool AwaitsStart(KnownWatch watch, DateTimeOffset now) => !watch.StartSeen && now - watch.BeganAt < OverlapWindow;

    /// <summary>Whether the event is where the watch could have got to by now: the same version of the item, near its last position or played on from it.</summary>
    private static bool GoesOn(KnownWatch watch, PlaybackObservation seen, DateTimeOffset now) {
        if (!SameSource(watch, seen) || watch.LastTicks is not long last)
            return false;
        if (seen.PositionTicks is not long position)
            return true;
        TimeSpan silence = now - watch.LastSeen;
        long playable = watch.LastPaused ? 0 : (long)(Math.Clamp(silence.Ticks, 0, MaxSilence.Ticks) * WatchEvaluator.StepCap);
        long step = position - last;
        return step >= -PositionTolerance.Ticks && step <= PositionTolerance.Ticks + playable;
    }

    private static bool SameSource(KnownWatch watch, PlaybackObservation seen) => seen.MediaSourceId == null
        || (watch.MediaSourceId != null ? watch.MediaSourceId == seen.MediaSourceId
            : watch.StoredSource == null || watch.StoredSource == PlaybackFingerprint.Source(seen.MediaSourceId, Guid.Empty));
}
