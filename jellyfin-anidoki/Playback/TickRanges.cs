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

    /// <summary>What this covers and <paramref name="other"/> does not.</summary>
    public TickRanges Except(TickRanges other) {
        var left = new List<TickRange>();
        foreach (TickRange range in _ranges) {
            long from = range.Start;
            foreach (TickRange taken in other._ranges.Where(taken => taken.End > range.Start && taken.Start < range.End)) {
                left.Add(new TickRange(from, taken.Start));
                from = taken.End;
            }
            left.Add(new TickRange(from, range.End));
        }
        return Of(left);
    }

    /// <summary>The first <paramref name="ticks"/> of what is covered, across the gaps, or all of it when there is less.</summary>
    public TickRanges First(long ticks) {
        var first = new List<TickRange>();
        foreach (TickRange range in _ranges) {
            if (ticks <= 0)
                break;
            first.Add(range with { End = range.Start + Math.Min(ticks, range.Length) });
            ticks -= range.Length;
        }
        return Of(first);
    }

    /// <summary>The longest <paramref name="count"/> stretches, so what is left out is the least that can be.</summary>
    public TickRanges Longest(int count) => count >= _ranges.Length ? this : Of(_ranges.OrderByDescending(range => range.Length).Take(count));
}
