using System;
using jellyfin_anidoki.Playback;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>Which watch an event belongs to, for one user and one item (H8.2). Positions are in seconds.</summary>
[TestFixture]
public class WatchIdentityTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 20, 0, 0, TimeSpan.Zero);

    private static PlaybackObservation Seen(PlaybackEventKind kind, string? play, string? session, long? at, bool paused = false, string? device = null, string? source = null) =>
        new(kind, play, session, device, source, at * TimeSpan.TicksPerSecond, paused);

    /// <summary>A watch that began ten minutes ago and last reported 10 s ago.</summary>
    private static KnownWatch Watch(string? play, string? session, long at, bool stopped = false, bool finished = false, bool startSeen = true,
        double ageSeconds = 600, string? device = null, string? source = null) {
        var watch = new KnownWatch(Now.AddSeconds(-ageSeconds)) {
            LastTicks = at * TimeSpan.TicksPerSecond,
            Stopped = stopped,
            LastPaused = stopped,
            Finished = finished,
            StartSeen = startSeen,
            LastSeen = Now.AddSeconds(-Math.Min(10, ageSeconds)),
            ReportedSinceStop = !stopped
        };
        watch.Learn(Seen(PlaybackEventKind.Start, play, session, 0, device: device, source: source));
        return watch;
    }

    private static void Same(KnownWatch expected, WatchMatchReason reason, PlaybackObservation seen, params KnownWatch[] newestFirst) {
        WatchMatch match = WatchIdentity.Resolve(seen, Now, newestFirst);
        Assert.That(match.Watch, Is.SameAs(expected));
        Assert.That(match.Reason, Is.EqualTo(reason));
    }

    private static void New(WatchMatchReason reason, PlaybackObservation seen, params KnownWatch[] newestFirst) {
        WatchMatch match = WatchIdentity.Resolve(seen, Now, newestFirst);
        Assert.That(match.Watch, Is.Null);
        Assert.That(match.Reason, Is.EqualTo(reason));
    }

    [Test]
    public void ProgressThatOvertakesItsStartIsJoinedByIt([Values("play", null)] string? play) {
        var early = Watch(play, "session", 2, startSeen: false, ageSeconds: 0.5);
        Same(early, WatchMatchReason.Known, Seen(PlaybackEventKind.Start, play, "session", 0), early);
    }

    [Test]
    public void AWatchBegunWithoutAPlaySessionLearnsItFromTheStart() {
        var early = Watch(null, "session", 2, startSeen: false, ageSeconds: 0.5);
        Same(early, WatchMatchReason.SessionChanged, Seen(PlaybackEventKind.Start, "play", "session", 0), early);
        early.Learn(Seen(PlaybackEventKind.Start, "play", "session", 0));
        Same(early, WatchMatchReason.Known, Seen(PlaybackEventKind.Progress, "play", null, 10), early);
    }

    [TestCase(PlaybackEventKind.Progress)]
    [TestCase(PlaybackEventKind.Stop)]
    public void ALostPlaySessionFallsBackToTheJellyfinSession(PlaybackEventKind kind) {
        var watch = Watch("play", "session", 600);
        WatchMatch match = WatchIdentity.Resolve(Seen(kind, null, "session", 610), Now, [watch]);
        Assert.That(match.Watch, Is.SameAs(watch));
        Assert.That(match.Source, Is.EqualTo(WatchIdentitySource.JellyfinSession));
    }

    [TestCase(570, true)]
    [TestCase(600, true)]
    [TestCase(655, true)]
    [TestCase(656, false)]
    [TestCase(569, false)]
    public void ANewPlaySessionContinuesTheWatchOnlyFromWhereItWas(long position, bool same) {
        var watch = Watch("old", "session", 600);
        var seen = Seen(PlaybackEventKind.Progress, "new", "session", position);
        if (same)
            Same(watch, WatchMatchReason.SessionChanged, seen, watch);
        else
            New(WatchMatchReason.NewPlayback, seen, watch);
    }

    [Test]
    public void AStartWithANewPlaySessionIsANewPlayback() =>
        New(WatchMatchReason.NewPlayback, Seen(PlaybackEventKind.Start, "new", "session", 600), Watch("old", "session", 600));

    [Test]
    public void AnotherPlayerNeverJoins([Values(null, "other play")] string? play) =>
        New(WatchMatchReason.NewPlayback, Seen(PlaybackEventKind.Progress, play, "tv", 610), Watch("play", "phone", 600));

    [Test]
    public void TwoAppsOnOneDeviceAreTwoPlayers() =>
        New(WatchMatchReason.NewPlayback, Seen(PlaybackEventKind.Progress, null, "app two", 610, device: "device"), Watch(null, "app one", 600, device: "device"));

    [TestCase(610, true)]
    [TestCase(900, false)]
    public void ADeviceAloneNeedsTheSamePlace(long position, bool same) {
        var watch = Watch(null, null, 600, device: "device");
        WatchMatch match = WatchIdentity.Resolve(Seen(PlaybackEventKind.Progress, null, null, position, device: "device"), Now, [watch]);
        Assert.That(match.Source, Is.EqualTo(WatchIdentitySource.Device));
        Assert.That(match.Watch, same ? Is.SameAs(watch) : Is.Null);
    }

    [Test]
    public void AnEventWithoutIdentifiersIsNeverGivenToAPlayer() =>
        New(WatchMatchReason.NewPlayback, Seen(PlaybackEventKind.Stop, null, null, 600), Watch("play", "session", 600), Watch("play only", null, 600));

    [TestCase(1276, true)]
    [TestCase(1300, false)]
    [TestCase(400, false)]
    public void ReportsAndStopsOfAFinishedWatchStayWithIt(long position, bool paused) {
        var closed = Watch(null, "session", 1276, stopped: true, finished: true);
        Same(closed, WatchMatchReason.Known, Seen(PlaybackEventKind.Progress, null, "session", position, paused), closed);
        Same(closed, WatchMatchReason.Known, Seen(PlaybackEventKind.Stop, null, "session", position), closed);
    }

    [TestCase(0)]
    [TestCase(1276)]
    public void AStartReopensNothingButBeginsAnotherWatch(long position) =>
        New(WatchMatchReason.StartedAgain, Seen(PlaybackEventKind.Start, null, "session", position), Watch(null, "session", 1276, stopped: true, finished: true));

    [Test]
    public void TheSamePlaySessionStartingAgainIsANewWatchOnlyOnceItCounted([Values] bool finished) {
        var watch = Watch("play", "session", 1276, stopped: true, finished: finished);
        var start = Seen(PlaybackEventKind.Start, "play", "session", 0);
        if (finished)
            New(WatchMatchReason.StartedAgain, start, watch);
        else
            Same(watch, WatchMatchReason.Known, start, watch);
    }

    [TestCase(1280, true)]
    [TestCase(0, false)]
    public void AStartSentAgainWhilePlayingIsNotAReplay(long position, bool same) {
        var counted = Watch("play", "session", 1276, finished: true);
        var start = Seen(PlaybackEventKind.Start, "play", "session", position);
        if (same)
            Same(counted, WatchMatchReason.Known, start, counted);
        else
            New(WatchMatchReason.StartedAgain, start, counted);
    }

    [TestCase(5, false, true, true)]
    [TestCase(30, false, true, true)]
    [TestCase(31, false, true, false)]
    [TestCase(5, true, true, false)]
    [TestCase(5, false, false, false)]
    public void AMissedStartIsReadFromPlayingNearTheBeginningAfterAStop(long position, bool paused, bool stopped, bool begins) {
        var closed = Watch(null, "session", 1276, stopped: stopped, finished: true);
        var seen = Seen(PlaybackEventKind.Progress, null, "session", position, paused);
        if (begins)
            New(WatchMatchReason.StartedAgain, seen, closed);
        else
            Same(closed, WatchMatchReason.Known, seen, closed);
    }

    [TestCase(PlaybackEventKind.Progress, 0.5, true)]
    [TestCase(PlaybackEventKind.Stop, 0.5, true)]
    [TestCase(PlaybackEventKind.Progress, 60, false)]
    [TestCase(PlaybackEventKind.Stop, 60, false)]
    public void AnEventThatCrossedWithTheNextStartGoesToTheOldWatch(PlaybackEventKind kind, double replayAge, bool late) {
        var old = Watch(null, "session", 1400);
        var replay = Watch(null, "session", 1, ageSeconds: replayAge);
        var seen = Seen(kind, null, "session", 1401);
        if (late)
            Same(old, WatchMatchReason.Late, seen, replay, old);
        else
            Same(replay, WatchMatchReason.Known, seen, replay, old);
    }

    /// <summary>Every playback ends at the same place, so only an older watch that has reported since its stop can claim a stop there.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void AReplaySkippedToItsEndKeepsItsOwnStop(bool olderReported) {
        var old = Watch(null, "session", 1400, stopped: true, finished: true, ageSeconds: 9000);
        old.ReportedSinceStop = olderReported;
        var replay = Watch(null, "session", 1200);
        var stop = Seen(PlaybackEventKind.Stop, null, "session", 1400);
        if (olderReported)
            Same(old, WatchMatchReason.Late, stop, replay, old);
        else
            Same(replay, WatchMatchReason.Known, stop, replay, old);
    }

    [Test]
    public void AnOldTabStillPausedDoesNotDisturbTheNewOne() {
        var tab = Watch(null, "session", 618, stopped: true, finished: true, ageSeconds: 9000);
        var playing = Watch(null, "session", 200);
        Same(tab, WatchMatchReason.Late, Seen(PlaybackEventKind.Progress, null, "session", 618, paused: true), playing, tab);
        Same(playing, WatchMatchReason.Known, Seen(PlaybackEventKind.Progress, null, "session", 618), playing, tab);
    }

    [Test]
    public void AnotherVersionOfTheItemIsAnotherWatch() {
        var watch = Watch(null, "session", 600, source: "1080p");
        New(WatchMatchReason.StartedAgain, Seen(PlaybackEventKind.Progress, null, "session", 610, source: "2160p"), watch);
        New(WatchMatchReason.NewPlayback, Seen(PlaybackEventKind.Progress, "new", "session", 610, source: "2160p"), watch);
        Same(watch, WatchMatchReason.Known, Seen(PlaybackEventKind.Progress, null, "session", 610), watch);
    }

    [Test]
    public void OnlyTheLatestPlaySessionsAreKept() {
        var watch = Watch("play 0", "session", 600);
        for (int change = 1; change <= 20; change++)
            watch.Learn(Seen(PlaybackEventKind.Progress, $"play {change}", "session", 600));
        Assert.That(watch.PlaySessions, Has.Count.EqualTo(8));
        Assert.That(watch.PlaySessions[^1], Is.EqualTo("play 20"));
    }
}
