using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Events.Users;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki_unit_tests.Logging;
using jellyfin_anidoki_unit_tests.Operations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>
/// What a watch keeps of an earlier, unfinished one: after a restart, on the same player and on another (H8.5, D5, D6, D12, D13).
/// The item is 1440 s long.
/// </summary>
[TestFixture]
public class WatchResumeTests {
    private static readonly long Second = TimeSpan.TicksPerSecond;
    private MutableTime _clock = null!;
    private Mock<IUserDataManager> _userData = null!;
    private string _file = null!;
    private WatchCheckpointWriter _checkpoints = null!;
    private WatchTracker _tracker = null!;
    private User _user = null!;
    private Episode _episode = null!;

    [SetUp]
    public void SetUp() {
        _clock = new MutableTime(new DateTimeOffset(2026, 12, 22, 20, 0, 0, TimeSpan.Zero));
        _userData = new Mock<IUserDataManager>();
        _file = TestDatabases.NewFile();
        _user = NewUser();
        _episode = NewEpisode();
        Open();
    }

    private static User NewUser() => new("viewer", "authentication", "password-reset") { Id = Guid.NewGuid() };

    private static Episode NewEpisode() => new() { Id = Guid.NewGuid(), Name = "Episode 5", RunTimeTicks = 1440 * Second };

    private void Open() {
        _checkpoints = WatchTrackerTests.Checkpoints(_file);
        _tracker = WatchTrackerTests.Tracker(_clock, _userData, checkpoints: _checkpoints);
    }

    private async Task Restart() {
        await _tracker.Flush();
        Open();
    }

    /// <summary>The server process dies: only what was already handed to the writer is there afterwards.</summary>
    private async Task Crash() {
        await _checkpoints.Flush();
        Open();
    }

    private async Task<IReadOnlyList<WatchCheckpoint>> Rows(BaseItem? item = null, User? user = null) {
        await _checkpoints.Flush();
        return _checkpoints.Load((user ?? _user).Id, (item ?? _episode).Id);
    }

    private static IEnumerable<(long, long)> Seconds(TickRanges ranges) => ranges.Ranges.Select(range => (range.Start / Second, range.End / Second));

    /// <summary>One player of one user. Every report comes from the client itself unless it says otherwise.</summary>
    private sealed class Device(WatchResumeTests test, string id, BaseItem? item = null, string? source = null, User? user = null) {
        private string _play = $"{id} {Guid.NewGuid()}";
        private long _at;

        public PlaybackDecision Last { get; private set; } = null!;

        /// <summary>A new playback, so with a new play session.</summary>
        public Device Start(long seconds) {
            _play = $"{id} {Guid.NewGuid()}";
            return See(PlaybackEventKind.Start, seconds, false, false);
        }

        public Device Report(long seconds, bool paused = false, bool automated = false) => See(PlaybackEventKind.Progress, seconds, paused, automated);

        /// <summary>Plays on, reporting every 10 s of the clock.</summary>
        public Device PlayTo(long seconds, bool automated = false) {
            while (_at < seconds) {
                long step = Math.Min(10, seconds - _at);
                test._clock.Now = test._clock.Now.AddSeconds(step);
                Report(_at + step, automated: automated);
            }
            return this;
        }

        public StopDecision Stop(long? seconds = null, bool completed = false) => test._tracker.Stop(user ?? test._user, item ?? test._episode,
            new PlaybackObservation(PlaybackEventKind.Stop, _play, id, id, source, (seconds ?? _at) * Second, PlayedToCompletion: completed));

        /// <summary>Jellyfin stops a player it has not heard from, where that last reported and without its play session.</summary>
        public StopDecision StopByJellyfin(long seconds) => test._tracker.Stop(user ?? test._user, item ?? test._episode,
            new PlaybackObservation(PlaybackEventKind.Stop, null, id, id, source, seconds * Second));

        private Device See(PlaybackEventKind kind, long seconds, bool paused, bool automated) {
            _at = seconds;
            Last = test._tracker.Observe(user ?? test._user, item ?? test._episode,
                new PlaybackObservation(kind, _play, id, id, source, seconds * Second, paused, IsAutomated: automated), WatchTrackerTests.At(80));
            return this;
        }
    }

    private Device On(string id, BaseItem? item = null, string? source = null, User? user = null) => new(this, id, item, source, user);

    private void Wait(double seconds) => _clock.Now = _clock.Now.AddSeconds(seconds);

    // ---- Where a seek lands ----

    /// <summary>481 s watched the day before, then a start at zero and one seek. Up to 30 s past the old end is given; the rest is a skip.</summary>
    [TestCase(415, 0, 481)]
    [TestCase(481, 0, 481)]
    [TestCase(505, 0, 505)]
    [TestCase(511, 0, 511)]
    [TestCase(512, 1, 511)]
    [TestCase(560, 49, 511)]
    public async Task ASeekBackToWhereItStoppedRestoresWhatWasCovered(long lands, long skipped, long restored) {
        On("phone").Start(0).PlayTo(481).Stop();
        await Restart();
        Wait(3600);
        var phone = On("phone").Start(0);
        phone.Report(lands);

        Assert.That((phone.Last.RestoredTicks / Second, phone.Last.SkippedTicks / Second), Is.EqualTo((restored, skipped)));
    }

    [TestCase(415)]
    [TestCase(505)]
    [TestCase(560)]
    public void TheSameSeekWithoutAnythingCoveredIsASkip(long lands) {
        var phone = On("phone").Start(0);
        phone.Report(lands);

        Assert.That((phone.Last.RestoredTicks, phone.Last.SkippedTicks / Second), Is.EqualTo((0L, lands)));
    }

    [TestCase(505, 505, 0)]
    [TestCase(560, 511, 49)]
    public void StartingAtThatPlaceIsTreatedLikeSeekingToIt(long starts, long restored, long skipped) {
        On("phone").Start(0).PlayTo(481).Stop();
        var phone = On("phone").Start(starts);

        Assert.That((phone.Last.RestoredTicks / Second, phone.Last.SkippedTicks / Second), Is.EqualTo((restored, skipped)));
    }

    /// <summary>A skip button pressed again and again starts from the end of what was watched each time, and never gets the grace.</summary>
    [Test]
    public void SkippingAheadInStepsIsNeverGivenTheGrace() {
        var phone = On("phone").Start(0).PlayTo(100);
        for (long position = 130; position <= 400; position += 30) {
            Wait(2);
            phone.Report(position, paused: true);
            Wait(2);
            phone.Report(position - 1, paused: true);
        }

        Assert.That(phone.Last.RestoredTicks, Is.Zero);
        Assert.That(phone.Last.SkippedTicks / Second, Is.InRange(260, 300));
    }

    [Test]
    public void GoingBackWithinOneWatchAndForwardAgainGetsTheGrace() {
        var phone = On("phone").Start(0).PlayTo(900).Report(900, paused: true);
        Wait(5);
        phone.Report(200, paused: true);
        Wait(5);
        phone.Report(920, paused: true);

        Assert.That((phone.Last.RestoredTicks / Second, phone.Last.SkippedTicks), Is.EqualTo((20L, 0L)));
    }

    /// <summary>Jellyfin saved 900 s, but only two parts were watched: the parts count, not everything before 900 s.</summary>
    [Test]
    public async Task TheSavedPositionAddsNothingToWhatIsKnown() {
        var phone = On("phone").Start(0).PlayTo(200);
        phone.Report(800, paused: true).Report(800).PlayTo(900).Stop();
        _userData.Setup(manager => manager.GetUserData(_user, _episode)).Returns(new UserItemData { Key = "key", PlaybackPositionTicks = 900 * Second });
        await Restart();
        phone = On("phone").Start(900);

        Assert.That(phone.Last.RestoredTicks / Second, Is.InRange(300, 340));
        Assert.That(phone.Last.SkippedTicks / Second, Is.InRange(560, 600));
    }

    [Test]
    public void WithoutAnythingKnownTheSavedPositionStillMakesAResume() {
        _userData.Setup(manager => manager.GetUserData(_user, _episode)).Returns(new UserItemData { Key = "key", PlaybackPositionTicks = 600 * Second });

        Assert.That(On("phone").Start(610).Last.RestoredTicks / Second, Is.EqualTo(610));
    }

    // ---- Restarts ----

    [Test]
    public async Task PlayingOnThroughARestartKeepsEverythingAndTheWatch([Values] bool stopped) {
        var phone = On("phone").Start(0).PlayTo(600);
        Guid watch = phone.Last.WatchId;
        if (stopped)
            phone.Stop();
        await Restart();
        Wait(20);
        phone.Report(605).PlayTo(1140);

        Assert.That(phone.Last.WatchId, Is.EqualTo(watch));
        Assert.That(phone.Last.Crossed, Is.False);
        Assert.That(phone.PlayTo(1160).Last.Reason, Is.EqualTo(DecisionReason.ReachedTarget).Or.EqualTo(DecisionReason.AlreadyCounted));
    }

    [Test]
    public async Task StartingFromZeroKeepsWhatWasCovered() {
        On("phone").Start(0).PlayTo(600).Stop();
        await Restart();
        var phone = On("phone").Start(0).PlayTo(60);
        phone.Stop();
        await Restart();

        Assert.That(On("phone").Start(600).Last.RestoredTicks / Second, Is.EqualTo(600));
    }

    /// <summary>A crash costs at most the 30 s since the last save.</summary>
    [Test]
    public async Task ACrashLosesNoMoreThanTheLastHalfMinute() {
        for (int seconds = 100; seconds <= 160; seconds += 10) {
            _file = TestDatabases.NewFile();
            Open();
            On("phone").Start(0).PlayTo(seconds);
            await Crash();
            Assert.That(On("phone").Start(0).Last.RestoredTicks / Second, Is.InRange(seconds - 30, seconds), $"after {seconds} s");
        }
    }

    [Test]
    public async Task AWatchIsStoredEveryHalfMinuteAndWhenItPausesOrStops() {
        var phone = On("phone").Start(0);
        Assert.That(await Rows(), Is.Empty, "nothing was watched yet");
        long before = 0;
        phone.PlayTo(300);
        Assert.That(before = (await Rows()).Single().Revision, Is.InRange(9, 11), "30 reports in 300 s");
        phone.PlayTo(310).Report(315, paused: true);
        Assert.That((await Rows()).Single().PositionTicks / Second, Is.EqualTo(315));
        phone.Report(315).PlayTo(320);
        phone.Stop(325);

        var row = (await Rows()).Single();
        Assert.That(row.PositionTicks / Second, Is.EqualTo(325));
        Assert.That(row.Revision - before, Is.LessThanOrEqualTo(4));
    }

    [Test]
    public async Task TheStoredRowHoldsTheWatchAndNoIdentifierOfThePlayer() {
        On("phone", source: _episode.Id.ToString("N")).Start(0).PlayTo(100).Stop();

        var row = (await Rows()).Single();
        Assert.That(Seconds(row.Coverage.Watched), Is.EqualTo(new[] { (0L, 100L) }));
        Assert.That(row.State, Is.EqualTo(CheckpointState.Partial));
        Assert.That(row.RuntimeTicks, Is.EqualTo(1440 * Second));
        Assert.That(row.Player + row.Source, Does.Not.Contain("phone").And.Not.Contain(_episode.Id.ToString("N")));
    }

    [Test]
    public async Task APausedTabIsNeitherStoredNorRefreshed() {
        var tab = On("tab");
        for (int minute = 0; minute < 10; minute++) {
            Wait(60);
            tab.Report(618, paused: true);
        }
        tab.Stop();
        Assert.That(await Rows(), Is.Empty);

        On("phone").Start(0).PlayTo(100).Report(100, paused: true);
        DateTimeOffset played = (await Rows()).Single().LastPlayedUtc;
        await Restart();
        Wait(7200);
        var phone = On("phone").Report(100, paused: true).Report(100, paused: true);
        phone.Stop();

        Assert.That((await Rows()).Single().LastPlayedUtc, Is.EqualTo(played));
    }

    /// <summary>After an app is killed Jellyfin goes on reporting for five minutes, guessing the position. Nobody watched that.</summary>
    [Test]
    public async Task WhatJellyfinGuessesAfterAClientVanishesIsNotStored() {
        var phone = On("phone").Start(0).PlayTo(480);
        phone.PlayTo(780, automated: true);
        phone.Stop(480);
        await Restart();

        Assert.That(On("phone").Start(0).Last.RestoredTicks / Second, Is.EqualTo(480));
    }

    [Test]
    public void AClientThatComesBackIsMeasuredFromItsOwnLastReport() {
        var phone = On("phone").Start(0).PlayTo(480);
        phone.PlayTo(700, automated: true);
        Wait(5);
        Assert.That(phone.Report(481).Last.CreditedTicks / Second, Is.EqualTo(481), "it had stood still");

        phone.PlayTo(700, automated: true);
        Wait(1);
        Assert.That(phone.Report(701).Last.CreditedTicks / Second, Is.EqualTo(701), "it had played on");
        Assert.That(phone.Last.SkippedTicks, Is.Zero);
    }

    /// <summary>
    /// 24 December: a player sent nothing after its start, Jellyfin stopped it after eight minutes, and it reported 784 s at the
    /// fourteenth. It had played on, so that is not a skip.
    /// </summary>
    [Test]
    public void APlayerThatPlayedOnAfterJellyfinStoppedItIsNotChargedForTheSilence([Values(false, true)] bool pausedOnReturn) {
        var tv = On("tv").Start(0);
        tv.PlayTo(481, automated: true);
        tv.StopByJellyfin(0);
        Wait(359);
        tv.Report(784, pausedOnReturn);

        Assert.That((tv.Last.PlayedTicks / Second, tv.Last.SkippedTicks / Second), Is.EqualTo((784, 0)));
    }

    /// <summary>A first stop that did not count says nothing about the last one, once the episode counted in between.</summary>
    [Test]
    public void TheStopOfAnEpisodeThatCountedAfterAnEarlierStopSaysSo() {
        var tv = On("tv").Start(0).PlayTo(600);
        Assert.That(tv.Stop().Decision.Reason, Is.EqualTo(DecisionReason.BelowTarget));

        tv.PlayTo(1300);

        Assert.That(tv.Stop().Decision.Reason, Is.EqualTo(DecisionReason.AlreadyCounted));
    }

    /// <summary>The silence covers only what could have been played in it, and only once.</summary>
    [Test]
    public void ASeekAfterTheSilenceIsStillASkip() {
        var tv = On("tv").Start(0).PlayTo(60);
        tv.StopByJellyfin(60);
        Wait(100);
        tv.Report(1060);
        Assert.That(tv.Last.SkippedTicks / Second, Is.GreaterThan(700));

        long skipped = tv.Last.SkippedTicks;
        Wait(1);
        tv.Report(1300);
        Assert.That((tv.Last.SkippedTicks - skipped) / Second, Is.GreaterThan(200));
    }

    /// <summary>A paused player that Jellyfin stopped did not play, a killed app starts again, and a player's own stop is a stop.</summary>
    [TestCase("paused")]
    [TestCase("started again")]
    [TestCase("stopped itself")]
    public void OnlyAPlayerThatWasPlayingAndGoesOnGetsTheSilence(string how) {
        var tv = On("tv").Start(0).PlayTo(60);
        if (how == "paused")
            tv.Report(60, paused: true);
        if (how == "stopped itself")
            tv.Stop(60);
        else
            tv.StopByJellyfin(60);
        Wait(600);
        if (how == "started again")
            tv.Start(60);
        tv.Report(600);

        Assert.That(tv.Last.SkippedTicks / Second, Is.GreaterThan(500));
    }

    [Test]
    public async Task AWatchOfAFileThatWasReplacedIsForgotten() {
        On("phone").Start(0).PlayTo(600).Stop();
        await Restart();
        _episode.RunTimeTicks = 1500 * Second;

        Assert.That(On("phone").Start(600).Last.RestoredTicks, Is.Zero);
        Assert.That(await Rows(), Is.Empty);
    }

    [Test]
    public async Task AStopIsMeasuredFromWhatWasCoveredNotJudgedByItsPosition([Values(100, 1300)] int covered) {
        On("phone").Start(0).PlayTo(1);
        _file = TestDatabases.NewFile();
        Open();
        // Player exit decides here, so nothing counts before the stop.
        var seen = new PlaybackObservation(PlaybackEventKind.Start, null, "phone", "phone", PositionTicks: 0);
        _tracker.Observe(_user, _episode, seen);
        for (long position = 10; position <= covered; position += 10) {
            Wait(10);
            _tracker.Observe(_user, _episode, seen with { Kind = PlaybackEventKind.Progress, PositionTicks = position * Second });
        }
        await Restart();

        var stop = _tracker.Stop(_user, _episode, seen with { Kind = PlaybackEventKind.Stop, PositionTicks = 1400 * Second, PlayedToCompletion = true });

        Assert.That(stop.Verdict.Counts, Is.EqualTo(covered == 1300));
    }

    // ---- Another device ----

    /// <summary>D13: the watch goes over once the other player has not played for two minutes, not a second sooner.</summary>
    [Test]
    public async Task AnotherDeviceGoesOnTwoMinutesAfterTheLastPlayingReport([Values(119, 120)] int seconds, [Values] bool pausedMeanwhile, [Values] bool restarts) {
        var phone = On("phone").Start(0).PlayTo(600);
        if (restarts)
            await Restart();
        for (int waited = 0; waited < seconds; waited++) {
            Wait(1);
            if (pausedMeanwhile)
                phone.Report(600, paused: true);
        }

        var tablet = On("tablet").Start(600);
        Assert.That(tablet.Last.RestoredTicks / Second, Is.EqualTo(seconds == 120 ? 600 : 0));

        // Moving over sooner loses nothing: the tablet gets it when the two minutes are up.
        Wait(1);
        Assert.That(tablet.Report(601).Last.RestoredTicks / Second, Is.EqualTo(600));
        Assert.That((await Rows()).Count(row => row.State == CheckpointState.Partial), Is.EqualTo(1), "one watch, not two");
    }

    [Test]
    public void TurningThePhoneOffAFewSecondsAfterStartingTheTabletLosesNothing() {
        var phone = On("phone").Start(0).PlayTo(600);
        var tablet = On("tablet").Start(600);
        phone.PlayTo(620).Stop();
        tablet.PlayTo(1150);

        Assert.That(tablet.PlayTo(1160).Last.CreditedTicks / Second, Is.EqualTo(1160));
    }

    [Test]
    public void TwoDevicesPlayingAtOnceShareNothing() {
        var one = On("phone").Start(0);
        var two = On("tablet").Start(0);
        for (int minute = 1; minute <= 10; minute++) {
            one.PlayTo(minute * 60);
            _clock.Now = _clock.Now.AddSeconds(-60);
            two.PlayTo(minute * 60 / 2);
            Wait(30);
        }
        one.Stop();
        Wait(600);

        Assert.That(two.Report(301).Last.RestoredTicks, Is.Zero, "one account, two people");
    }

    /// <summary>Two people stopped at different places. A third player goes on from the later one only.</summary>
    [Test]
    public void AWatchTakesOverOnlyOnce() {
        var one = On("phone").Start(0);
        var two = On("tablet").Start(900);
        for (int step = 0; step < 20; step++) {
            Wait(10);
            one.Report((step + 1) * 10);
            two.Report(900 + (step + 1) * 10);
        }
        one.Stop();
        Wait(10);
        two.Report(1110);
        two.Stop();
        Wait(600);
        var third = On("tv").Start(1110);
        Assert.That(third.Last.RestoredTicks / Second, Is.InRange(200, 215));

        Assert.That(third.PlayTo(1200).Last.RestoredTicks / Second, Is.InRange(200, 215));
    }

    [Test]
    public async Task AnotherUserTakesNothing() {
        On("phone").Start(0).PlayTo(600).Stop();
        Wait(600);

        Assert.That(On("phone", user: NewUser()).Start(600).Last.RestoredTicks, Is.Zero);
        Assert.That(await Rows(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AnotherVersionOrItemTakesNothing([Values] bool restarts) {
        On("phone").Start(0).PlayTo(600).Stop();
        if (restarts)
            await Restart();
        Wait(600);
        var sameTitle = NewEpisode();

        Assert.That(On("tablet", source: Guid.NewGuid().ToString("N")).Start(600).Last.RestoredTicks, Is.Zero, "another version");
        Assert.That(On("tablet", sameTitle).Start(600).Last.RestoredTicks, Is.Zero, "another item of the same name");
        Assert.That(On("tablet", source: _episode.Id.ToString("D")).Start(600).Last.RestoredTicks / Second, Is.EqualTo(600), "the version Jellyfin assumes when none is given");
    }

    /// <summary>The phone left paused plays again after the tablet took over: a watch of its own, measured on its own.</summary>
    [Test]
    public async Task TheOldDeviceBeginsAWatchOfItsOwn() {
        var phone = On("phone").Start(0).PlayTo(600).Report(600, paused: true);
        Guid first = phone.Last.WatchId;
        Wait(120);
        var tablet = On("tablet").Start(600).PlayTo(700);

        Assert.That(phone.Report(600, paused: true).Last.Reason, Is.EqualTo(DecisionReason.HandedOff));
        Assert.That(phone.Stop(completed: true), Has.Property("Verdict").Property("Counts").False);
        phone.Report(600);
        phone.PlayTo(650);
        Assert.That(phone.Last.WatchId, Is.Not.EqualTo(first));
        Assert.That(phone.Last.RestoredTicks, Is.Zero);
        Assert.That(tablet.PlayTo(710).Last.RestoredTicks / Second, Is.EqualTo(600));
        Assert.That((await Rows()).Select(row => row.State), Is.EqualTo(new[] { CheckpointState.Partial, CheckpointState.Partial }));
    }

    [Test]
    public void AStopLateFromTheOldDeviceDoesNotCountForBoth() {
        // Player exit: the phone reached 1350 s and was put away, the tablet plays the rest.
        var phone = new PlaybackObservation(PlaybackEventKind.Start, "p", "phone", "phone", PositionTicks: 0);
        _tracker.Observe(_user, _episode, phone);
        for (long position = 10; position <= 1350; position += 10) {
            Wait(10);
            _tracker.Observe(_user, _episode, phone with { Kind = PlaybackEventKind.Progress, PositionTicks = position * Second });
        }
        Wait(200);
        var tablet = new PlaybackObservation(PlaybackEventKind.Start, "t", "tablet", "tablet", PositionTicks: 1350 * Second);
        _tracker.Observe(_user, _episode, tablet);
        var late = _tracker.Stop(_user, _episode, phone with { Kind = PlaybackEventKind.Stop, PositionTicks = 1350 * Second, PlayedToCompletion = true });
        Wait(60);
        var end = _tracker.Stop(_user, _episode, tablet with { Kind = PlaybackEventKind.Stop, PositionTicks = 1400 * Second, PlayedToCompletion = true });

        Assert.That(late.Decision.Reason, Is.EqualTo(DecisionReason.HandedOff));
        Assert.That((late.Verdict.Counts, end.Verdict.Counts), Is.EqualTo((false, true)));
    }

    // ---- Finished watches ----

    [Test]
    public async Task AFinishedWatchGivesNothingToTheNext([Values] bool recorded, [Values] bool restarts) {
        var phone = On("phone").Start(0).PlayTo(1200);
        Guid watch = phone.Last.WatchId;
        if (recorded)
            _tracker.MarkRecorded(_user.Id, _episode.Id, watch);
        Assert.That((await Rows()).Single().State, Is.EqualTo(recorded ? CheckpointState.Closed : CheckpointState.Finished));
        phone.Stop();
        if (restarts)
            await Restart();
        _userData.Setup(manager => manager.GetUserData(_user, _episode)).Returns(new UserItemData { Key = "key", PlaybackPositionTicks = 1200 * Second });
        Wait(3600);

        Assert.That(On("phone").Start(0).Last.RestoredTicks, Is.Zero);
        Assert.That(On("tablet").Start(1200).Last.RestoredTicks, Is.Zero, "the rest of a counted watch is not a second one");
    }

    /// <summary>The server died after the watch counted and before the ledger had it: the same player can still bring it there.</summary>
    [Test]
    public async Task AWatchThatCountedButWasNotRecordedCanCountAfterARestart() {
        var phone = On("phone").Start(0).PlayTo(1200);
        Guid watch = phone.Last.WatchId;
        await Restart();
        phone.Report(1200).PlayTo(1210);

        Assert.That(phone.Last.WatchId, Is.EqualTo(watch));
        Assert.That(phone.Last.Crossed, Is.True);
    }

    [Test]
    public async Task FinishingClosesTheStoredWatchesOfEveryPlayer() {
        var tab = On("tab").Start(0).PlayTo(300).Report(300, paused: true);
        await Restart();
        Wait(20);
        var phone = On("phone").Start(0).PlayTo(1200);
        _tracker.MarkRecorded(_user.Id, _episode.Id, phone.Last.WatchId);
        await Restart();

        Assert.That((await Rows()).Select(row => (row.State, row.Coverage.Watched.Length)), Is.EqualTo(new[] { (CheckpointState.Closed, 0L), (CheckpointState.Closed, 0L) }));
        Assert.That(tab.Report(300).PlayTo(1430).Last.Reason, Is.EqualTo(DecisionReason.AfterStop));
        Assert.That(tab.Stop(completed: true).Decision.Recorded, Is.True);
    }

    [Test]
    public async Task ARewatchAfterARestartCountsAgain() {
        var phone = On("phone").Start(0).PlayTo(1200);
        _tracker.MarkRecorded(_user.Id, _episode.Id, phone.Last.WatchId);
        phone.Stop();
        await Restart();
        Wait(60);
        var again = On("phone").Start(0).PlayTo(1140);
        Assert.That(again.Last.Reason, Is.EqualTo(DecisionReason.BelowTarget));

        Assert.That(again.PlayTo(1160).Last.Reason, Is.EqualTo(DecisionReason.ReachedTarget).Or.EqualTo(DecisionReason.AlreadyCounted));
    }

    // ---- What is forgotten ----

    [Test]
    public async Task UnplayingForgetsAnUnfinishedWatchUnlessItIsPlaying([Values] bool playing, [Values] bool restarts) {
        var phone = On("phone").Start(0).PlayTo(600);
        if (!playing)
            phone.Report(600, paused: true);
        if (restarts)
            await Restart();

        _tracker.ForgetUnfinished(_user.Id, _episode.Id);

        Assert.That(await Rows(), playing && !restarts ? Has.Count.EqualTo(1) : Is.Empty);
        Wait(600);
        Assert.That(On("phone").Start(0).Last.RestoredTicks / Second, Is.EqualTo(playing && !restarts ? 600 : 0));
    }

    [Test]
    public async Task ADeletedUserOrItemLeavesNothingBehind() {
        var other = NewEpisode();
        var library = new Mock<ILibraryManager>();
        var cleanup = new WatchCheckpointCleanup(library.Object, _tracker);
        await cleanup.StartAsync(CancellationToken.None);
        On("phone").Start(0).PlayTo(60);
        On("phone", other).Start(0).PlayTo(60);

        library.Raise(manager => manager.ItemRemoved += null, library.Object, new ItemChangeEventArgs { Item = _episode });
        Assert.That(await Rows(), Is.Empty);
        Assert.That(await Rows(other), Has.Count.EqualTo(1));

        await cleanup.OnEvent(new UserDeletedEventArgs(_user));
        Assert.That(await Rows(other), Is.Empty);
        Assert.That(_tracker.Count, Is.Zero);
        await cleanup.StopAsync(CancellationToken.None);
        library.VerifyRemove(manager => manager.ItemRemoved -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once);
    }

    [Test]
    public async Task MusicIsNotStored() {
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song", RunTimeTicks = 1440 * Second };
        On("phone", song).Start(0).PlayTo(200).Stop();

        Assert.That(await Rows(song), Is.Empty);
    }

    /// <summary>A client that jumps about leaves hundreds of parts. The limit holds in memory too, so what is played after it is measured.</summary>
    [Test]
    public async Task AClientThatJumpsAboutIsKeptWithinTheLimit() {
        var logs = new CapturedLogs();
        _checkpoints = new WatchCheckpointWriter(new WatchCheckpointStore(new AniDokiDatabase(_file)), logs.For<WatchCheckpointWriter>());
        _tracker = WatchTrackerTests.Tracker(_clock, _userData, checkpoints: _checkpoints);
        var film = new Episode { Id = Guid.NewGuid(), Name = "Long", RunTimeTicks = 14400 * Second };
        var phone = On("phone", film).Start(0);
        for (int jump = 1; jump < 700; jump++) {
            Wait(1);
            phone.Report(jump * 10);
        }
        phone.Report(6990, paused: true);
        phone.Stop();

        var row = (await Rows(film)).Single();
        int parts = row.Coverage.Watched.Ranges.Count + row.Coverage.Skipped.Ranges.Count;
        Assert.That(parts, Is.InRange(400, WatchCoverage.MaxRanges));
        Wait(5);
        int trims = logs.At(LogLevel.Debug).Count();
        phone.Report(6990).PlayTo(7050);
        phone.Stop();
        Assert.That(trims, Is.Positive);
        Assert.That(logs.At(LogLevel.Debug).Count(), Is.LessThanOrEqualTo(trims + 1), "only the one new part makes it drop another");
        var later = (await Rows(film)).Single();
        Assert.That(later.Coverage.Watched.Ranges.Count + later.Coverage.Skipped.Ranges.Count, Is.InRange(parts - 2, parts + 2));
        Assert.That((later.Coverage.Watched.Length - row.Coverage.Watched.Length) / Second, Is.InRange(50, 62));
    }

    /// <summary>Two devices start at the same moment: only one of them gets what was covered.</summary>
    [Test]
    public async Task OnlyOneOfTwoSimultaneousStartsTakesOver() {
        On("phone").Start(0).PlayTo(600).Stop();
        await Restart();
        Wait(600);
        var decisions = new PlaybackDecision[8];
        Parallel.For(0, decisions.Length, index => decisions[index] = On($"device {index}").Start(600).Last);

        Assert.That(decisions.Count(decision => decision.RestoredTicks > 0), Is.EqualTo(1));
        Assert.That((await Rows()).Count, Is.EqualTo(1));
    }
}
