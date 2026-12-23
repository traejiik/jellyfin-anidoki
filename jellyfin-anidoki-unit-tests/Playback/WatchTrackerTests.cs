using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki_unit_tests.Operations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

[TestFixture]
public class WatchTrackerTests {
    private static readonly long Second = TimeSpan.TicksPerSecond;
    private MutableTime _clock = null!;
    private Mock<IUserDataManager> _userData = null!;
    private WatchTracker _tracker = null!;
    private User _user = null!;
    private Episode _episode = null!;

    [SetUp]
    public void SetUp() {
        _clock = new MutableTime(new DateTimeOffset(2026, 11, 21, 20, 0, 0, TimeSpan.Zero));
        _userData = new Mock<IUserDataManager>();
        _tracker = Tracker(_clock, _userData);
        _user = NewUser();
        _episode = new Episode { Id = Guid.NewGuid(), Name = "Episode 5", RunTimeTicks = 1440 * Second };
    }

    /// <summary>A tracker on a server with Jellyfin's default resume settings (90%, 300 s), or its own played percentage.</summary>
    internal static WatchTracker Tracker(TimeProvider clock, Mock<IUserDataManager> userData, int maxResumePct = 90, PlaybackSegmentReader? segments = null, SeekPolicy? policy = null,
        WatchCheckpointWriter? checkpoints = null, ServerConfiguration? server = null) {
        var configuration = new Mock<IServerConfigurationManager>();
        configuration.Setup(manager => manager.Configuration).Returns(server ?? new ServerConfiguration { MaxResumePct = maxResumePct, MinResumeDurationSeconds = 300 });
        segments ??= new PlaybackSegmentReader(new Mock<IMediaSegmentManager>().Object, new Mock<ILibraryManager>().Object, NullLogger<PlaybackSegmentReader>.Instance);
        checkpoints ??= Checkpoints(TestDatabases.NewFile());
        // Without a policy of its own a test gets the settings', as the server does.
        return policy == null
            ? new WatchTracker(clock, configuration.Object, userData.Object, segments, checkpoints)
            : new WatchTracker(clock, configuration.Object, userData.Object, segments, checkpoints) { PolicyFor = _ => policy };
    }

    /// <summary>The stored watches in a database file, as a restarted server would open them.</summary>
    internal static WatchCheckpointWriter Checkpoints(string file) =>
        new(new WatchCheckpointStore(new AniDokiDatabase(file)), NullLogger<WatchCheckpointWriter>.Instance);

    internal static TrackerTarget At(int? percent) => new(percent, TargetOrigin.User);

    private static User NewUser(string name = "viewer") => new(name, "authentication", "password-reset") { Id = Guid.NewGuid() };

    private PlaybackDecision Observe(User user, BaseItem item, string? play, long? ticks, bool isPaused, bool isProgress, int? percent = null, string? session = null) =>
        _tracker.Observe(user, item, new PlaybackObservation(isProgress ? PlaybackEventKind.Progress : PlaybackEventKind.Start, play, session,
            PositionTicks: ticks, IsPaused: isPaused), At(percent));

    private StopDecision Stop(User user, BaseItem item, string? play, long? ticks, bool completed, string? session = null) =>
        _tracker.Stop(user, item, new PlaybackObservation(PlaybackEventKind.Stop, play, session, PositionTicks: ticks, PlayedToCompletion: completed));

    /// <summary>Starts at <paramref name="from"/> and reports every 10 s up to <paramref name="to"/>.</summary>
    private void Play(User user, string cycle, long from, long to, string? session = null) {
        Observe(user, _episode, cycle, from * Second, false, false, session: session);
        for (long position = from + 10; position <= to; position += 10) {
            _clock.Now = _clock.Now.AddSeconds(10);
            Observe(user, _episode, cycle, position * Second, false, true, session: session);
        }
    }

    [Test]
    public void ACompletionPercentageIsReportedOnceWhenTheWatchPassesIt() {
        Observe(_user, _episode, "s", 0, false, false, 60);
        var crossings = new List<long>();
        for (long position = 10; position <= 1400; position += 10) {
            _clock.Now = _clock.Now.AddSeconds(10);
            if (Observe(_user, _episode, "s", position * Second, false, true, 60).Crossed)
                crossings.Add(position);
        }

        Assert.That(crossings, Is.EqualTo(new[] { 870L }), "60% of 1440 s is 864 s, first passed by the report at 870 s");
    }

    [Test]
    public void NoPercentageOrNoRuntimeNeverCrosses() {
        var noRuntime = new Episode { Id = Guid.NewGuid(), Name = "Episode 6" };
        bool crossed = false;
        Observe(_user, _episode, "none", 0, false, false);
        Observe(_user, noRuntime, "runtime", 0, false, false, 60);
        for (long position = 10; position <= 1400; position += 10) {
            _clock.Now = _clock.Now.AddSeconds(10);
            crossed |= Observe(_user, _episode, "none", position * Second, false, true).Crossed;
            crossed |= Observe(_user, noRuntime, "runtime", position * Second, false, true, 60).Crossed;
        }

        Assert.That(crossed, Is.False);
    }

    [Test]
    public void APercentageAboveTheServersOwnIsIgnored() {
        Observe(_user, _episode, "s", 0, false, false, 95);
        bool crossed = false;
        for (long position = 10; position <= 1440; position += 10) {
            _clock.Now = _clock.Now.AddSeconds(10);
            crossed |= Observe(_user, _episode, "s", position * Second, false, true, 95).Crossed;
        }

        Assert.That(crossed, Is.False);
    }

    [Test]
    public void AWatchedSessionCountsAndASkippedOneDoesNot() {
        Play(_user, "watched", 0, 1400);
        Play(_user, "skipped", 0, 100);
        Observe(_user, _episode, "skipped", 1380 * Second, false, true);

        Assert.That(Stop(_user, _episode, "watched", 1400 * Second, true).Verdict.Counts, Is.True);
        Assert.That(Stop(_user, _episode, "skipped", 1400 * Second, true).Verdict.Counts, Is.False);
    }

    [Test]
    public void TwoUsersOnOneSessionHaveTheirOwnWatch() {
        var other = NewUser("other");
        Play(_user, "shared", 0, 1400);
        Observe(other, _episode, "shared", 0, false, false);
        Observe(other, _episode, "shared", 10 * Second, false, true);
        Observe(other, _episode, "shared", 1400 * Second, false, true);

        Assert.That(Stop(_user, _episode, "shared", 1400 * Second, true).Verdict.Counts, Is.True);
        Assert.That(Stop(other, _episode, "shared", 1400 * Second, true).Verdict.Counts, Is.False);
    }

    [Test]
    public void ReportsAfterACountedStopAreIgnoredAndARepeatedStopGetsTheSameVerdict() {
        Play(_user, "s", 0, 1300);
        var first = Stop(_user, _episode, "s", 1300 * Second, true);

        _clock.Now = _clock.Now.AddMinutes(1);
        var late = Observe(_user, _episode, "s", 1310 * Second, false, true);
        var second = Stop(_user, _episode, "s", 1440 * Second, true);

        Assert.That(first.Decision.Reason, Is.EqualTo(DecisionReason.Counted));
        Assert.That(late.Reason, Is.EqualTo(DecisionReason.AfterStop));
        Assert.That(second.Decision.Reason, Is.EqualTo(DecisionReason.RepeatedStop));
        Assert.That(second.Verdict, Is.SameAs(first.Verdict));
    }

    [Test]
    public void ARejectedStopIsJudgedAgainOnlyOnceThePlayerMoves() {
        Play(_user, "s", 0, 100);
        var first = Stop(_user, _episode, "s", 1400 * Second, true);
        var repeated = Stop(_user, _episode, "s", 1400 * Second, true);
        for (long position = 100; position <= 1400; position += 10) {
            _clock.Now = _clock.Now.AddSeconds(10);
            Observe(_user, _episode, "s", position * Second, false, true);
        }
        var watched = Stop(_user, _episode, "s", 1400 * Second, true);

        Assert.That(first.Verdict.Counts, Is.False);
        Assert.That(repeated.Decision.Reason, Is.EqualTo(DecisionReason.RepeatedStop));
        Assert.That(watched.Verdict.Counts, Is.True);
    }

    [Test]
    public void TheSavedPositionMakesAStartAResume() {
        _userData.Setup(manager => manager.GetUserData(_user, _episode)).Returns(new UserItemData { Key = "key", PlaybackPositionTicks = 576 * Second });

        Play(_user, "resume", 578, 1400);

        Assert.That(Stop(_user, _episode, "resume", 1400 * Second, true).Verdict.Counts, Is.True);
    }

    [Test]
    public void AStopWithoutAnyIdentifierIsJudgedOnItsOwn() {
        var verdict = Stop(_user, _episode, null, 1430 * Second, true).Verdict;

        Assert.That(verdict.Rule, Is.EqualTo(WatchRule.StopPosition));
        Assert.That(verdict.Counts, Is.True);
        Assert.That(Stop(_user, _episode, null, 1430 * Second, true).Decision.Reason, Is.EqualTo(DecisionReason.RepeatedStop));
    }

    [Test]
    public void AnItemWhosePlayersAreSilentForSixHoursLeavesTheMemory() {
        var other = new Episode { Id = Guid.NewGuid(), Name = "Episode 6", RunTimeTicks = 1440 * Second };
        Play(_user, "idle", 0, 100);

        _clock.Now = _clock.Now + WatchTracker.IdleLimit - TimeSpan.FromSeconds(1);
        Observe(_user, other, "other", 0, false, false);
        Assert.That(_tracker.Count, Is.EqualTo(2));

        for (int minute = 0; minute < 3; minute++) {
            _clock.Now = _clock.Now.AddMinutes(1);
            Observe(_user, other, "other", 0, false, true);
        }
        Assert.That(_tracker.Count, Is.EqualTo(1), "the idle watch is stored and gone, the recent one stays");
    }

    /// <summary>D14: neither time nor paused reports reopen a watch that counted.</summary>
    [TestCase(599)]
    [TestCase(601)]
    [TestCase(7 * 3600)]
    [TestCase(9 * 24 * 3600)]
    public async Task AFinishedWatchStaysClosedHoweverLongItIsPaused(int secondsAfterStop) {
        Play(_user, "s", 0, 1300, "session");
        Guid watch = Stop(_user, _episode, "s", 1300 * Second, true, "session").Decision.WatchId;
        _tracker.MarkRecorded(_user.Id, _episode.Id, watch);
        await _tracker.Flush();

        for (int reports = 0; reports < 4; reports++) {
            _clock.Now = _clock.Now.AddSeconds(secondsAfterStop);
            for (int report = 0; report < reports; report++)
                Assert.That(Observe(_user, _episode, "s", 1300 * Second, true, true, session: "session").Reason, Is.EqualTo(DecisionReason.AfterStop));
            var stop = Stop(_user, _episode, "s", 1300 * Second, true, "session").Decision;
            Assert.That((stop.Reason, stop.WatchId), Is.EqualTo((DecisionReason.RepeatedStop, watch)));
        }
    }

    [Test]
    public void AStopWithNoReportsIsForgottenAfterTenMinutes([Values(599, 601)] int secondsAfterStop) {
        Guid first = Stop(_user, _episode, null, 1400 * Second, true, "session").Decision.WatchId;
        _clock.Now = _clock.Now.AddSeconds(secondsAfterStop);
        var second = Stop(_user, _episode, null, 1400 * Second, true, "session");

        Assert.That(second.Verdict.Counts, Is.True);
        Assert.That(second.Decision.WatchId == first, Is.EqualTo(secondsAfterStop < 600));
    }

    [Test]
    public async Task OnceAPlayerHasFinishedTheItemAStopWithoutReportsProvesNothing() {
        Play(_user, "first", 0, 1400, "session");
        _tracker.MarkRecorded(_user.Id, _episode.Id, Stop(_user, _episode, "first", 1400 * Second, true, "session").Decision.WatchId);
        await _tracker.Flush();
        _clock.Now = _clock.Now.AddDays(1);

        Assert.That(Stop(_user, _episode, "unseen", 1400 * Second, true, "session").Decision.Recorded, Is.True, "it is the watch that counted, still open");
        Assert.That(Stop(_user, _episode, "unseen too", 1340 * Second, true, "session").Verdict.Counts, Is.False);
        Assert.That(Stop(_user, _episode, "elsewhere", 1400 * Second, true, "another session").Verdict.Counts, Is.True);
    }

    [Test]
    public void OnlyWatchesThatAreNotPlayingAreClosedWithTheOneThatCounted() {
        Observe(_user, _episode, "paused", 0, false, false, session: "a");
        Observe(_user, _episode, "paused", 5 * Second, true, true, session: "a");
        Observe(_user, _episode, "silent", 0, false, false, session: "b");
        Observe(_user, _episode, "silent", 5 * Second, false, true, session: "b");
        Observe(_user, _episode, "playing", 0, false, false, session: "c");
        Play(_user, "counted", 0, 1400, "d");
        Observe(_user, _episode, "playing", 1300 * Second, false, true, session: "c");
        Stop(_user, _episode, "counted", 1400 * Second, true, "d");

        Assert.That(Reason("paused", "a"), Is.EqualTo(DecisionReason.CountedElsewhere));
        Assert.That(Reason("silent", "b"), Is.EqualTo(DecisionReason.CountedElsewhere));
        Assert.That(Reason("playing", "c"), Is.EqualTo(DecisionReason.WaitingForExit));

        DecisionReason Reason(string play, string session) => Observe(_user, _episode, play, 1300 * Second, true, true, session: session).Reason;
    }

    [Test]
    public void AnotherUsersPausedWatchIsNotClosed() {
        var other = NewUser("other");
        Play(other, "theirs", 0, 100);
        Play(_user, "s", 0, 1400);
        Stop(_user, _episode, "s", 1400 * Second, true);

        Assert.That(Observe(other, _episode, "theirs", 110 * Second, true, true).Reason, Is.EqualTo(DecisionReason.WaitingForExit));
    }

    [Test]
    public void APlayerKnownOnlyByItsDeviceWaitsForTheStop() {
        var seen = new PlaybackObservation(PlaybackEventKind.Start, null, DeviceId: "device", PositionTicks: 0);
        _tracker.Observe(_user, _episode, seen, At(60));
        PlaybackDecision last = null!;
        for (long position = 10; position <= 1400; position += 10) {
            _clock.Now = _clock.Now.AddSeconds(10);
            last = _tracker.Observe(_user, _episode, seen with { Kind = PlaybackEventKind.Progress, PositionTicks = position * Second }, At(60));
            Assert.That(last.Reason, Is.AnyOf(DecisionReason.WaitingForExit));
        }

        Assert.That(last.Identity, Is.EqualTo(WatchIdentitySource.Device));
        Assert.That(_tracker.Stop(_user, _episode, seen with { Kind = PlaybackEventKind.Stop, PositionTicks = 1400 * Second, PlayedToCompletion = true }).Verdict.Counts, Is.True);
    }

    /// <summary>The key is the play session while that is unused, so a restart in the middle of a watch finds the row it already has.</summary>
    [Test]
    public void TheLedgerKeyNeverChangesWithinAWatchAndIsNewForAReplay() {
        Play(_user, "play", 0, 1400, "session");
        string? first = Stop(_user, _episode, "play", 1400 * Second, true, "session").Decision.LedgerKey;
        string? idle = Stop(_user, _episode, null, 1400 * Second, true, "session").Decision.LedgerKey;
        _clock.Now = _clock.Now.AddMinutes(1);
        Play(_user, "play", 0, 1400, "session");
        string? replay = Stop(_user, _episode, "play", 1400 * Second, true, "session").Decision.LedgerKey;

        Assert.That(first, Is.EqualTo("play"));
        Assert.That(idle, Is.EqualTo(first));
        Assert.That(replay, Is.Not.EqualTo(first));
        var restarted = Tracker(_clock, _userData);
        Assert.That(restarted.Observe(_user, _episode, new PlaybackObservation(PlaybackEventKind.Progress, "play", "session", PositionTicks: 0)).LedgerKey, Is.EqualTo(first));
    }

    [Test]
    public void EveryReplayUnderOnePlaySessionHasItsOwnKey() {
        var keys = new List<string?>();
        for (int watch = 0; watch < 4; watch++) {
            Play(_user, "loop", 0, 1400, "session");
            keys.Add(Stop(_user, _episode, "loop", 1400 * Second, true, "session").Decision.LedgerKey);
            _clock.Now = _clock.Now.AddMinutes(1);
        }

        Assert.That(keys, Is.Unique);
    }

    [Test]
    public async Task ARewatchResumedTheNextDayKeepsWhatItsFirstPartWatched() {
        Play(_user, "first", 0, 1400, "phone");
        Stop(_user, _episode, "first", 1400 * Second, true, "phone");
        _clock.Now = _clock.Now.AddDays(1);
        Play(_user, "rewatch", 0, 600, "tv");
        Stop(_user, _episode, "rewatch", 600 * Second, false, "tv");
        await _tracker.Flush();
        _userData.Setup(manager => manager.GetUserData(_user, _episode)).Returns(new UserItemData { Key = "key", PlaybackPositionTicks = 600 * Second });

        _clock.Now = _clock.Now.AddDays(1);
        Play(_user, "next day", 600, 1400, "tv");

        Assert.That(Stop(_user, _episode, "next day", 1400 * Second, true, "tv").Verdict.Counts, Is.True);
    }

    [Test]
    public void AnIdleStopBehindTheLastPositionRepeatsTheFirstOne() {
        Play(_user, "s", 0, 700);
        Stop(_user, _episode, "s", 1400 * Second, true);
        _clock.Now = _clock.Now.AddMinutes(5);

        Assert.That(Stop(_user, _episode, "s", 1390 * Second, true).Decision.Reason, Is.EqualTo(DecisionReason.RepeatedStop));
    }

    [Test]
    public void AClientThatKeepsStartingCannotFillTheMemory() {
        for (int start = 0; start < 100; start++) {
            _clock.Now = _clock.Now.AddSeconds(10);
            Observe(_user, _episode, null, 0, false, false, session: "session");
        }

        Assert.That(_tracker.Count, Is.EqualTo(WatchTracker.MaxPerItem));
    }

    /// <summary>Two stops 6 ms apart run on two threads: one counts and the other repeats it.</summary>
    [Test]
    public void SimultaneousStopsGiveOneCountedWatch() {
        Play(_user, "s", 0, 1400);
        var decisions = new StopDecision[8];
        Parallel.For(0, decisions.Length, index => decisions[index] = Stop(_user, _episode, "s", 1400 * Second, true));

        Assert.That(decisions.Count(stop => stop.Decision.Reason == DecisionReason.Counted), Is.EqualTo(1));
        Assert.That(decisions.Select(stop => stop.Decision.LedgerKey).Distinct().Count(), Is.EqualTo(1));
    }
}
