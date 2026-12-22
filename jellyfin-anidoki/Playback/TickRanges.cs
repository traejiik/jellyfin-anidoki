using System;
using System.Collections.Generic;
using System.Linq;

namespace jellyfin_anidoki.Playback;

/// <summary>A stretch of an item, from <paramref name="Start"/> up to but not including <paramref name="End"/>.</summary>
public readonly record struct TickRange(long Start, long End) {
    public long Length => End - Start;
}

/// <summary>
/// Stretches of an item in order, with no overlap between them, so each tick counts once however often it was added.
/// Stretches that touch are joined; gaps stay.
/// </summary>
public sealed class TickRanges {
    public static readonly TickRanges Empty = new([]);

    private readonly TickRange[] _ranges;

    private TickRanges(TickRange[] ranges) {
        _ranges = ranges;
        Length = ranges.Sum(range => range.Length);
    }

    public IReadOnlyList<TickRange> Ranges => _ranges;

    /// <summary>How many ticks are covered in all.</summary>
    public long Length { get; }

    /// <summary>Joins stretches given in any order. One that is empty or runs backwards is dropped.</summary>
    public static TickRanges Of(params IEnumerable<TickRange> ranges) {
        var joined = new List<TickRange>();
        foreach (TickRange range in ranges.Where(range => range.End > range.Start).OrderBy(range => range.Start)) {
            if (joined.Count > 0 && range.Start <= joined[^1].End)
                joined[^1] = joined[^1] with { End = Math.Max(joined[^1].End, range.End) };
            else
                joined.Add(range);
        }
        return joined.Count == 0 ? Empty : new TickRanges([.. joined]);
    }

    /// <summary>What either covers.</summary>
    public TickRanges Union(TickRanges other) => Of(_ranges.Concat(other._ranges));

    /// <summary>What both cover.</summary>
    public TickRanges Intersect(TickRanges other) => Of(_ranges.SelectMany(_ => other._ranges,
        (mine, theirs) => new TickRange(Math.Max(mine.Start, theirs.Start), Math.Min(mine.End, theirs.End))));
}
