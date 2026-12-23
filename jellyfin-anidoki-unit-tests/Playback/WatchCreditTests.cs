using System;
using System.Collections.Generic;
using System.Linq;
using jellyfin_anidoki.Playback;
using NUnit.Framework;
using Timeline = jellyfin_anidoki_unit_tests.Playback.WatchEvaluatorTests.Timeline;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>
/// What a watch is credited under each seek policy (H8.4). Unless a case says otherwise the item is a 24-minute episode
/// (1440 s) and 80% of it, 1152 s, is needed.
/// </summary>
[TestFixture]
public class WatchCreditTests {
    private const long Episode = 1440;
    private static readonly SeekPolicy Off = SeekPolicy.For(SeekProtection.Off);
    private static readonly SeekPolicy Relaxed = SeekPolicy.For(SeekProtection.Relaxed);
    private static readonly SeekPolicy Balanced = SeekPolicy.For(SeekProtection.Balanced);
    private static readonly SeekPolicy Strict = SeekPolicy.For(SeekProtection.Strict);

    private static long Seconds(double seconds) => TimeSpan.FromSeconds(seconds).Ticks;

    private static TickRanges Marks(params (long Start, long End)[] marks) =>
        TickRanges.Of(marks.Select(mark => new TickRange(Seconds(mark.Start), Seconds(mark.End))));

    private static SkipRules Rules(SeekPolicy policy, params (long Start, long End)[] marks) => new(policy, Marks(marks));

    /// <summary>A watch at 1152 s that skipped a recap and an opening (120 s together) and four minutes of scenes.</summary>
    private static WatchState WorkedExample() => new(TickRanges.Empty, Marks((30, 60), (150, 500), (740, 1152)), Marks((0, 30), (60, 150), (500, 740)),
        Seconds(1152), false, DateTimeOffset.UnixEpoch, 100, false, 0, true);

    private static IEnumerable<TestCaseData> Modes() {
        yield return new TestCaseData(SeekProtection.Off, null, 1152);
        yield return new TestCaseData(SeekProtection.Relaxed, null, 1152);
        yield return new TestCaseData(SeekProtection.Balanced, null, 1152);
        yield return new TestCaseData(SeekProtection.Strict, null, 1056);
        yield return new TestCaseData(SeekProtection.Custom, 0, 912);
        yield return new TestCaseData(SeekProtection.Custom, 15, 1128);
        yield return new TestCaseData(SeekProtection.Custom, 50, 1152);
    }

    [TestCaseSource(nameof(Modes))]
    public void TheWorkedExampleIsCreditedByMode(SeekProtection protection, int? custom, int expected) {
        var rules = Rules(SeekPolicy.For(protection, custom), (0, 30), (60, 150), (1320, 1410));

        Assert.That(WatchEvaluator.Credited(WorkedExample(), Seconds(Episode), rules), Is.EqualTo(Seconds(expected)));
    }

    /// <summary>What the evaluator before H8.4 gave the same watch: max(3 minutes, 10%), and no markers.</summary>
    [Test]
    public void TheWorkedExampleFellShortBefore() {
        Assert.That(WatchEvaluatorTests.FormerCredit(WorkedExample(), Seconds(Episode)), Is.EqualTo(Seconds(972)));
    }

    [Test]
    public void WithRecognitionOffEverySkipSharesTheAllowance() {
        var rules = Rules(SeekPolicy.For(SeekProtection.Balanced, null, false), (0, 30), (60, 150));

        Assert.That(WatchEvaluator.Credited(WorkedExample(), Seconds(Episode), rules), Is.EqualTo(Seconds(792 + 288)));
    }

    [Test]
    public void AnEndingStillToComeChangesNothing() {
        long with = WatchEvaluator.Credited(WorkedExample(), Seconds(Episode), Rules(Strict, (0, 30), (60, 150), (1320, 1410)));
        long without = WatchEvaluator.Credited(WorkedExample(), Seconds(Episode), Rules(Strict, (0, 30), (60, 150)));

        Assert.That(with, Is.EqualTo(without));
    }

    [Test, Combinatorial]
    public void TheTargetIsReachedToTheTick([Values(60, 80)] int percent, [Values] SeekProtection protection, [Values(-1, 0, 1)] int ticks) {
        long required = WatchEvaluator.Required(Seconds(Episode), percent);
        var at = DateTimeOffset.UnixEpoch;
        WatchState state = WatchEvaluator.Begin(new WatchReport(0, false, at), 0);

        var (_, crossed) = WatchEvaluator.Report(state, new WatchReport(required + ticks, false, at.AddSeconds(Episode)), Seconds(Episode), percent,
            Rules(SeekPolicy.For(protection, 0)));

        Assert.That(crossed, Is.EqualTo(ticks >= 0));
    }

    /// <summary>A skip button is pressed at once and reported at once; a plugin's own skip shows only in the next regular report.</summary>
    [TestCase(1, 150)]
    [TestCase(10, 159)]
    public void AnOpeningCostsNothingHoweverItWasSkipped(int secondsLater, long landed) {
        var timeline = new Timeline(Episode, Rules(Strict, (60, 150))).Start(0).Play(60).Jump(landed, secondsLater);

        Assert.That(timeline.Credited, Is.EqualTo(Seconds(landed)));
        Assert.That(timeline.Unmarked, Is.Zero);
    }

    [Test]
    public void SkippingPartOfAnOpeningCostsNothing() {
        var timeline = new Timeline(Episode, Rules(Strict, (60, 150))).Start(0).Play(90).Seek(150).Play(300);

        Assert.That(timeline.Credited, Is.EqualTo(Seconds(300)));
        Assert.That(timeline.Unmarked, Is.Zero);
    }

    [Test]
    public void ARecapAndAnOpeningAreEachRecognised() {
        var timeline = new Timeline(Episode, Rules(SeekPolicy.For(SeekProtection.Custom, 0), (0, 30), (60, 150))).Start(0).Seek(30).Play(60).Seek(150).Play(400);

        Assert.That(timeline.Credited, Is.EqualTo(Seconds(400)));
    }

    [Test]
    public void OneJumpOverAnOpeningAndASceneIsChargedForTheScene() {
        // 50 s played leave 30 s unused, and the second of the seek adds 2.5 s, so 32.5 s of the 300 s pass as played.
        var timeline = new Timeline(Episode, Rules(Balanced, (60, 155))).Start(0).Play(50).Seek(350);

        Assert.That(timeline.Recognised, Is.EqualTo(Seconds(95)));
        Assert.That(timeline.Unmarked, Is.EqualTo(Seconds(300 - 95 - 32.5)));
        Assert.That(timeline.Credited, Is.EqualTo(Seconds(350)));
    }

    [Test]
    public void APostCreditsSceneAfterASkippedEndingIsWatched() {
        var timeline = new Timeline(Episode, Rules(SeekPolicy.For(SeekProtection.Custom, 0), (1300, 1390))).Start(0).Play(1300).Seek(1390).Play(1440);

        Assert.That(timeline.Credited, Is.EqualTo(Seconds(1440)));
    }

    [TestCase(SeekProtection.Relaxed, 1152)]
    [TestCase(SeekProtection.Balanced, 1320)]
    [TestCase(SeekProtection.Strict, null)]
    [TestCase(SeekProtection.Off, 1152)]
    public void EightMinutesOfSkippedScenesDependOnTheMode(SeekProtection protection, int? countsAround) {
        var timeline = new Timeline(Episode, Rules(SeekPolicy.For(protection)), 80).Start(0).Play(100).Seek(580).Play(1440);

        // The estimate takes up to 32.5 s of a seek for playing, and reports come every 10 s.
        Assert.That(timeline.CrossedAt, countsAround is int second ? Is.InRange(second - 10, second + 10) : Is.Null);
    }

    [Test]
    public void ASeekStraightToTheCreditsCountsOnlyWithProtectionOff([Values] SeekProtection protection) {
        var timeline = new Timeline(Episode, Rules(SeekPolicy.For(protection, 50), (60, 150), (1320, 1410)), 80).Start(0).Play(20).Seek(1330).Play(1360);

        Assert.That(timeline.CrossedAt, protection == SeekProtection.Off ? Is.EqualTo(1330) : Is.Null);
    }

    /// <summary>Half the runtime allowed and markers over the rest would otherwise count an episode nobody watched.</summary>
    [TestCase(1440)]
    [TestCase(400)]
    public void SkipsAloneNeverCount(long runtime) {
        var rules = Rules(SeekPolicy.For(SeekProtection.Custom, 50), (0, runtime / 2), (runtime / 2, runtime));
        var timeline = new Timeline(runtime, rules, 60).Start(0).Seek(runtime - 20).Pause(600);

        Assert.That(timeline.CrossedAt, Is.Null);
        Assert.That(timeline.Stop(runtime - 10).Counts, Is.False);
    }

    [Test]
    public void AReplayedPartCountsOnce() {
        var timeline = new Timeline(Episode, Rules(Strict)).Start(0).Play(400).Seek(0).Play(400);

        Assert.That(timeline.Played, Is.EqualTo(Seconds(400)));
        Assert.That(timeline.Credited, Is.EqualTo(Seconds(400)));
    }

    [Test]
    public void GoingBackToWatchASkippedPartGivesItsAllowanceBack() {
        var timeline = new Timeline(Episode, Rules(Strict)).Start(0).Play(100).Seek(500);
        Assert.That(timeline.Unmarked, Is.GreaterThan(Seconds(360)));

        timeline.Seek(100).Play(500);

        Assert.That(timeline.Unmarked, Is.Zero);
        Assert.That(timeline.Credited, Is.EqualTo(Seconds(500)));
    }

    [Test]
    public void SkippingTheSamePartTwiceIsChargedOnce() {
        var timeline = new Timeline(Episode, Rules(Strict, (60, 150))).Start(0).Play(100).Seek(700);
        long once = timeline.Unmarked;

        timeline.Seek(400).Seek(700);

        Assert.That(timeline.Unmarked, Is.LessThanOrEqualTo(once));
    }

    [Test]
    public void SkippingBackToWhereYouWereCostsNothing() {
        var timeline = new Timeline(Episode, Rules(SeekPolicy.For(SeekProtection.Custom, 0))).Start(0).Play(800).Seek(10).Play(20).Seek(800).Play(900);

        Assert.That(timeline.Credited, Is.EqualTo(Seconds(900)));
        Assert.That(timeline.Unmarked, Is.Zero);
    }

    [Test]
    public void CreditNeverFallsWhateverThePlayerDoes([Values(SeekProtection.Relaxed, SeekProtection.Balanced, SeekProtection.Strict)] SeekProtection protection) {
        var random = new Random(84);
        var timeline = new Timeline(Episode, Rules(SeekPolicy.For(protection), (60, 150), (1320, 1410))).Start(0);
        long before = 0;
        for (int step = 0; step < 300; step++) {
            long target = random.Next(0, 1440);
            _ = random.Next(4) switch {
                0 => timeline.Seek(target),
                1 => timeline.Pause(30),
                _ => timeline.Jump(Math.Min(1440, timeline.Position + random.Next(0, 25)), random.Next(1, 15))
            };
            Assert.That(timeline.Credited, Is.GreaterThanOrEqualTo(before), $"step {step}");
            before = timeline.Credited;
        }
    }

    [TestCase(0.5)]
    [TestCase(1)]
    [TestCase(1.5)]
    [TestCase(2)]
    public void EverySpeedIsCreditedForWhatItShowed(double speed) {
        Assert.That(new Timeline(Episode, Rules(SeekPolicy.For(SeekProtection.Custom, 0))).Start(0).Play(600, speed).Credited, Is.EqualTo(Seconds(600)));
        // Between a slow client's reports Jellyfin's estimate runs up to 5 s ahead of the player.
        Assert.That(new Timeline(Episode, Rules(SeekPolicy.For(SeekProtection.Custom, 0))).Start(0).PlayWithServerTicks(600, speed).Credited,
            Is.InRange(Seconds(600), Seconds(605)));
    }

    [Test]
    public void TimePassingWithoutMovementCreditsNothing() {
        var timeline = new Timeline(Episode, Rules(Relaxed), 80).Start(0).Play(1140);
        long before = timeline.Credited;

        timeline.Pause(7200);

        Assert.That(timeline.Credited, Is.EqualTo(before));
        Assert.That(timeline.CrossedAt, Is.Null);
    }

    [Test]
    public void ALateReportFromBeforeCreditsNothing() {
        var at = DateTimeOffset.UnixEpoch;
        WatchState state = WatchEvaluator.Begin(new WatchReport(0, false, at), 0);
        (state, _) = WatchEvaluator.Report(state, new WatchReport(Seconds(20), false, at.AddSeconds(20)), Seconds(Episode));

        var (after, _) = WatchEvaluator.Report(state, new WatchReport(Seconds(10), false, at.AddSeconds(20.2)), Seconds(Episode));

        Assert.That(after, Is.SameAs(state));
    }

    [Test]
    public void WithProtectionOffThePositionDecides() {
        var timeline = new Timeline(Episode, Rules(Off), 80).Start(0).Play(20).Seek(1160);
        Assert.That(timeline.CrossedAt, Is.EqualTo(1160));

        WatchVerdict end = timeline.Seek(1400).Stop(1400);
        Assert.That(end, Is.EqualTo(new WatchVerdict(true, WatchRule.Position, Seconds(1400), Seconds(1152), 4, 80)), "the stop is held to the same 80%");
        Assert.That(new Timeline(Episode, Rules(Off)).Start(0).Play(20).Seek(1200).Stop(1200).Counts, Is.False);
        Assert.That(new Timeline(Episode, Rules(Off)).Start(0).Play(20).Seek(1400).Stop(1400, completed: false).Counts, Is.False,
            "on player exit, Jellyfin's own completion still decides first");
    }

    [Test]
    public void ALateMarkerIsCreditedOnceKnown() {
        var timeline = new Timeline(Episode, Rules(SeekPolicy.For(SeekProtection.Custom, 0))).Start(0).Play(60).Seek(150).Play(200);
        long before = timeline.Credited;

        timeline.Know(Rules(SeekPolicy.For(SeekProtection.Custom, 0), (60, 150)));

        Assert.That(before, Is.LessThan(Seconds(200)));
        Assert.That(timeline.Credited, Is.EqualTo(Seconds(200)));
    }

    [Test]
    public void ReplayingWhatWasWatchedBeforeAResumeCountsOnce() {
        var timeline = new Timeline(Episode, Rules(Strict)).Start(576, saved: 576).Play(600).Seek(0).Play(600);

        Assert.That(timeline.Credited, Is.EqualTo(Seconds(600)));
    }

    [Test]
    public void SkippingWithinWhatWasWatchedBeforeAResumeCostsNothing() {
        var timeline = new Timeline(Episode, Rules(Strict)).Start(576, saved: 576).Seek(100).Seek(500);

        Assert.That(timeline.Unmarked, Is.Zero);
        Assert.That(timeline.Credited, Is.EqualTo(Seconds(576)));
    }

    [Test]
    public void AMoveWhilePausedIsASkipHoweverShort() {
        var timeline = new Timeline(Episode, Rules(Strict)).Start(0).Play(100).Pause(60).Jump(125, 10);

        Assert.That(timeline.Played, Is.EqualTo(Seconds(100)));
        Assert.That(timeline.Unmarked, Is.EqualTo(Seconds(25)));
    }
}
