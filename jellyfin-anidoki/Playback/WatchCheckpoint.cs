using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace jellyfin_anidoki.Playback;

/// <summary>Which parts of an item a user watched, and which they only jumped over.</summary>
public sealed record WatchCoverage(TickRanges Watched, TickRanges Skipped) {
    public static readonly WatchCoverage Empty = new(TickRanges.Empty, TickRanges.Empty);

    /// <summary>The most stretches kept for one watch, so a client that jumps about cannot fill the database.</summary>
    public const int MaxRanges = 512;

    /// <summary>The version of <see cref="Write"/>'s format.</summary>
    private const int Version = 1;

    public static WatchCoverage Of(WatchState state) => new(state.Restored.Union(state.Played), state.Skipped);

    /// <summary>At most <see cref="MaxRanges"/> stretches. Skips go before viewing and short ones before long ones; losing either only lowers the credit.</summary>
    public WatchCoverage Trimmed() {
        int over = Watched.Ranges.Count + Skipped.Ranges.Count - MaxRanges;
        if (over <= 0)
            return this;
        TickRanges skipped = Skipped.Longest(Math.Max(0, Skipped.Ranges.Count - over));
        return new WatchCoverage(Watched.Longest(MaxRanges - skipped.Ranges.Count), skipped);
    }

    /// <summary><paramref name="state"/> with only what is in these stretches.</summary>
    [return: NotNullIfNotNull(nameof(state))]
    public WatchState? Limit(WatchState? state) => state == null ? null : state with {
        Restored = state.Restored.Intersect(Watched),
        Played = state.Played.Intersect(Watched),
        Skipped = state.Skipped.Intersect(Skipped)
    };

    public string Write() => JsonSerializer.Serialize(new Stored(Version, Ticks(Watched), Ticks(Skipped)));

    /// <summary>Null when the text is damaged or in a format this version does not know.</summary>
    public static WatchCoverage? Read(string text) {
        try {
            return JsonSerializer.Deserialize<Stored>(text) is { V: Version, W: { } watched, S: { } skipped }
                && Ranges(watched) is { } seen && Ranges(skipped) is { } jumped ? new WatchCoverage(seen, jumped.Except(seen)) : null;
        } catch (JsonException) {
            return null;
        }
    }

    private static long[] Ticks(TickRanges ranges) => [.. ranges.Ranges.SelectMany(range => new[] { range.Start, range.End })];

    private static TickRanges? Ranges(long[] ticks) {
        if (ticks.Length % 2 != 0)
            return null;
        List<TickRange> ranges = [.. ticks.Chunk(2).Select(pair => new TickRange(pair[0], pair[1]))];
        return ranges.Exists(range => range.Start < 0 || range.End <= range.Start) ? null : TickRanges.Of(ranges);
    }

    /// <summary>The stored form: each stretch is its start followed by its end.</summary>
    private sealed record Stored(int V, long[]? W, long[]? S);
}

/// <summary>How far a stored watch has got.</summary>
public enum CheckpointState {
    /// <summary>Unfinished, so a later watch of the item can go on from it.</summary>
    Partial,
    /// <summary>It counted, but the ledger does not have it yet. It never seeds another watch and is never evicted.</summary>
    Finished,
    /// <summary>The ledger has it, or another watch of the item counted. Kept so a player still open on it cannot count again (D14).</summary>
    Closed
}

/// <summary>One watch as it is stored (H8.5).</summary>
/// <param name="Player">A hash of the Jellyfin session or device, empty when the client sent neither.</param>
/// <param name="Source">A hash of the media source, so another version of the item is not taken for this one.</param>
/// <param name="LastPlayedUtc">When a player last reported playing it. Paused reports and stops do not move it.</param>
/// <param name="Revision">Goes up with every save, so an older save that arrives late changes nothing.</param>
public sealed record WatchCheckpoint(Guid Id, Guid UserId, Guid ItemId, string Player, string Source, long? RuntimeTicks, long PositionTicks,
    WatchCoverage Coverage, DateTimeOffset LastPlayedUtc, CheckpointState State, long Revision);

/// <summary>One change to the stored watches.</summary>
public abstract record CheckpointChange {
    public sealed record Save(WatchCheckpoint Row) : CheckpointChange;

    /// <summary>Another watch took over what this one had.</summary>
    public sealed record Forget(Guid Id) : CheckpointChange;

    /// <summary>The user marked the item unwatched. Closed watches stay, so an old player does not reopen one.</summary>
    public sealed record ForgetUnfinished(Guid UserId, Guid ItemId) : CheckpointChange;

    public sealed record ForgetUser(Guid UserId) : CheckpointChange;

    public sealed record ForgetItem(Guid ItemId) : CheckpointChange;

    private CheckpointChange() { }
}

/// <summary>Turns identifiers into hashes, so the database holds none of a client's own.</summary>
internal static class PlaybackFingerprint {
    /// <summary>The player an event came from, or empty. Jellyfin derives its session ID from client, device and user, so it survives a restart.</summary>
    public static string Player(string? sessionId, string? deviceId) => (sessionId ?? deviceId) is { } id ? Hash(id) : "";

    /// <summary>The version being played. Without one it is the item itself, as Jellyfin assumes too.</summary>
    public static string Source(string? mediaSourceId, Guid itemId) =>
        Hash(mediaSourceId == null ? itemId.ToString("N") : Guid.TryParse(mediaSourceId, out Guid id) ? id.ToString("N") : mediaSourceId);

    private static string Hash(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32];
}
