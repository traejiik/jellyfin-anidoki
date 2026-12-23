using System.Linq;
using jellyfin_anidoki.Playback;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

[TestFixture]
public class TickRangesTests {
    private static TickRange[] Ranges(params (long Start, long End)[] ranges) => ranges.Select(range => new TickRange(range.Start, range.End)).ToArray();

    [Test]
    public void OverlappingRangesCountOnceInEitherOrder() {
        TickRanges forward = TickRanges.Of(Ranges((60, 150), (65, 155)));
        TickRanges backward = TickRanges.Of(Ranges((65, 155), (60, 150)));

        Assert.That(forward.Ranges, Is.EqualTo(Ranges((60, 155))));
        Assert.That(backward.Ranges, Is.EqualTo(forward.Ranges));
        Assert.That(forward.Length, Is.EqualTo(95));
    }

    [Test]
    public void TouchingRangesJoinAndGapsStay() {
        TickRanges ranges = TickRanges.Of(Ranges((200, 300), (0, 30), (30, 60), (61, 90)));

        Assert.That(ranges.Ranges, Is.EqualTo(Ranges((0, 60), (61, 90), (200, 300))));
        Assert.That(ranges.Length, Is.EqualTo(189));
    }

    [Test]
    public void ARangeInsideAnotherAddsNothing() {
        Assert.That(TickRanges.Of(Ranges((0, 100), (10, 20), (50, 60))).Ranges, Is.EqualTo(Ranges((0, 100))));
    }

    [Test]
    public void EmptyAndReversedRangesAreDropped() {
        Assert.That(TickRanges.Of(Ranges((10, 10), (50, 20), (70, 80))).Ranges, Is.EqualTo(Ranges((70, 80))));
        Assert.That(TickRanges.Of().Length, Is.Zero);
    }

    [Test]
    public void AnIntersectionKeepsOnlyWhatBothCover() {
        TickRanges left = TickRanges.Of(Ranges((0, 50), (100, 200), (300, 400)));
        TickRanges right = TickRanges.Of(Ranges((40, 110), (150, 160), (200, 300), (390, 500)));

        Assert.That(left.Intersect(right).Ranges, Is.EqualTo(Ranges((40, 50), (100, 110), (150, 160), (390, 400))));
        Assert.That(right.Intersect(left).Ranges, Is.EqualTo(left.Intersect(right).Ranges));
        Assert.That(left.Intersect(TickRanges.Empty).Ranges, Is.Empty);
    }

    [Test]
    public void AJumpOverAnOpeningIsChargedOnlyForTheUnmarkedPart() {
        TickRanges marked = TickRanges.Of(Ranges((60, 150), (65, 155)));
        TickRanges skipped = TickRanges.Of(Ranges((50, 170)));

        Assert.That(skipped.Intersect(marked).Length, Is.EqualTo(95));
        Assert.That(skipped.Length - skipped.Intersect(marked).Length, Is.EqualTo(25));
    }

    [Test]
    public void ASecondJumpOverTheSamePartIsChargedOnlyForWhatIsNew() {
        TickRanges marked = TickRanges.Of(Ranges((60, 155)));
        TickRanges skipped = TickRanges.Of(Ranges((50, 170))).Union(TickRanges.Of(Ranges((100, 180))));

        Assert.That(skipped.Ranges, Is.EqualTo(Ranges((50, 180))));
        Assert.That(skipped.Intersect(marked).Length, Is.EqualTo(95));
        Assert.That(skipped.Length - skipped.Intersect(marked).Length, Is.EqualTo(35));
    }

    [Test]
    public void WhatAnotherCoversIsTakenOut() {
        TickRanges ranges = TickRanges.Of(Ranges((0, 50), (100, 200), (300, 400)));

        Assert.That(ranges.Except(TickRanges.Of(Ranges((10, 20), (40, 120), (150, 160), (300, 400)))).Ranges,
            Is.EqualTo(Ranges((0, 10), (20, 40), (120, 150), (160, 200))));
        Assert.That(ranges.Except(TickRanges.Empty).Ranges, Is.EqualTo(ranges.Ranges));
        Assert.That(ranges.Except(TickRanges.Of(Ranges((0, 500)))).Ranges, Is.Empty);
    }

    [TestCase(0, 0)]
    [TestCase(30, 30)]
    [TestCase(70, 70)]
    [TestCase(1000, 150)]
    public void TheFirstTicksAreTakenAcrossGaps(long ticks, long length) {
        TickRanges first = TickRanges.Of(Ranges((0, 50), (100, 200))).First(ticks);

        Assert.That(first.Length, Is.EqualTo(length));
        if (ticks == 70)
            Assert.That(first.Ranges, Is.EqualTo(Ranges((0, 50), (100, 120))));
    }
}
