using System;
using System.Linq;
using jellyfin_anidoki.Playback;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>A progress report every second used to write a line every second; now a session writes one a minute and on changes.</summary>
[TestFixture]
public class ProgressLogGateTests {
    private static PlaybackDecision At(long seconds, bool paused, DecisionReason reason = DecisionReason.BelowTarget) =>
        new(Guid.Empty, reason) { PositionTicks = seconds * TimeSpan.TicksPerSecond, IsPaused = paused };

    [Test]
    public void PlayingWritesTheFirstReportAndThenOneAMinute() {
        var gate = new ProgressLogGate();

        var logged = Enumerable.Range(0, 181).Where(second => gate.ShouldLog("session", At(second, false))).ToList();

        Assert.That(logged, Is.EqualTo(new[] { 0, 60, 120, 180 }));
    }

    [Test]
    public void APauseAndAResumeEachWriteALine() {
        var gate = new ProgressLogGate();
        gate.ShouldLog("session", At(10, false));

        Assert.That(gate.ShouldLog("session", At(11, true)), Is.True);
        Assert.That(gate.ShouldLog("session", At(11, true)), Is.False);
        Assert.That(gate.ShouldLog("session", At(11, false)), Is.True);
    }

    [Test]
    public void ASeekWritesALine() {
        var gate = new ProgressLogGate();
        gate.ShouldLog("session", At(10, false));

        Assert.That(gate.ShouldLog("session", At(600, false)), Is.True);
        Assert.That(gate.ShouldLog("session", At(601, false)), Is.False);
        Assert.That(gate.ShouldLog("session", At(300, false)), Is.True);
    }

    [Test]
    public void EachSessionIsCountedOnItsOwnAndAStopForgetsIt() {
        var gate = new ProgressLogGate();
        gate.ShouldLog("first", At(10, false));

        Assert.That(gate.ShouldLog("second", At(11, false)), Is.True);
        Assert.That(gate.ShouldLog("first", At(11, false)), Is.False);
        gate.Forget("first");
        Assert.That(gate.ShouldLog("first", At(12, false)), Is.True);
    }

    [Test]
    public void AChangedDecisionWritesOneLine() {
        var gate = new ProgressLogGate();
        gate.ShouldLog("session", At(10, false));

        Assert.That(gate.ShouldLog("session", At(20, false, DecisionReason.ReachedTarget)), Is.True);
        Assert.That(gate.ShouldLog("session", At(30, false, DecisionReason.AlreadyCounted)), Is.False, "the same decision, a report later");
        Assert.That(gate.ShouldLog("session", At(40, false, DecisionReason.AfterStop)), Is.True);
    }

    [Test]
    public void TheReportAfterTheFirstIsNotAChange() {
        var gate = new ProgressLogGate();
        gate.ShouldLog("session", At(10, false, DecisionReason.Began));

        Assert.That(gate.ShouldLog("session", At(20, false)), Is.False);
    }

    [Test]
    public void AReportWithoutAPositionIsNeitherASeekNorAChange() {
        var gate = new ProgressLogGate();
        gate.ShouldLog("session", At(600, false));

        Assert.That(gate.ShouldLog("session", new PlaybackDecision(Guid.Empty, DecisionReason.NoPosition)), Is.False);
        Assert.That(gate.ShouldLog("session", At(601, false)), Is.False);
    }
}
