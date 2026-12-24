using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>
/// A stop is held to the same percentage as playback (H8.6, D8). The episode lasts 1420 s, the user updates at 80% (1136 s) and
/// the server counts it as played at 85% (1207 s), so a stop between the two is unfinished for Jellyfin.
/// </summary>
public partial class TriggerCharacterizationTests {
    private CompletionTrigger[] Triggers(Guid user, BaseItem item) =>
        _ledger.RecentFor(user, item.Id, CompletionLedger.DedupeWindow).Select(completion => completion.Trigger).ToArray();

    /// <summary>79%, exactly 80% and 83%, all reached only by the stop: the last report was at 1110 s.</summary>
    [TestCase(1122, 0)]
    [TestCase(1135, 0)]
    [TestCase(1136, 1)]
    [TestCase(1179, 1)]
    public async Task AnUnfinishedStopCountsFromThePercentageOn(long seconds, int operations) {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        var player = new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:18:30", 1110);

        player.StopAt("17 05:19:40", seconds, false).Stop("17 05:19:40.030", completed: false).Stop("17 05:24:40", completed: false);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(operations));
        Assert.That(Triggers(user.Id, episode), Is.EqualTo(Enumerable.Repeat(CompletionTrigger.Threshold, operations)));
        Assert.That(Rejections(), Is.Zero, "leaving early is not worth a line for everyone");
    }

    [Test]
    public async Task PlayerExitStillNeedsJellyfinsCompletion() {
        var user = await StartTrace();
        Threshold(user, TrackerThreshold.PlayerExit);
        var episode = TraceEpisode(1420);

        var player = new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:22:00", 1320).Stop("17 05:22:01", completed: false);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero);

        player.Report("17 05:23:00", 1320).PlayTo("17 05:23:20", 1340).Stop("17 05:23:21");
        await _runner.Drain();
        Assert.That(Triggers(user.Id, episode), Is.EqualTo(new[] { CompletionTrigger.Stop }));
    }

    [Test]
    public async Task APercentagePassedWhilePlayingIsNotCountedAgainByTheStop([Values] bool completed) {
        var user = await StartTrace();

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:19:40", 1180)
            .Stop("17 05:19:41", completed).Stop("17 05:19:42", completed: true);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>Two players could share a device's watch, so it is judged once the player stops, then by the same percentage.</summary>
    [Test]
    public async Task AClientKnownOnlyByItsDeviceCountsAtTheStop([Values] bool withPosition) {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), null, "box", deviceOnly: true).Start("17 05:00:00", 0).PlayTo("17 05:19:40", 1180);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero);

        player.Stop("17 05:19:41", completed: false, withPosition: withPosition);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>A client that sends only stops shows nothing of what was watched. Only Jellyfin's own completion speaks for it, as before.</summary>
    [TestCase(1180, false, 0)]
    [TestCase(1400, false, 0)]
    [TestCase(1180, true, 0)]
    [TestCase(1400, true, 1)]
    public async Task AStopWithNoReportsProvesNoPercentage(long seconds, bool completed, int operations) {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);

        new Player(this, user, episode, "play", "tv").StopAt("17 05:19:40", seconds, completed);
        await _runner.Drain();

        Assert.That(Triggers(user.Id, episode), Is.EqualTo(Enumerable.Repeat(CompletionTrigger.Stop, operations)));
    }

    /// <summary>A client that reports only its start and stop: the time between them says it was played.</summary>
    [TestCase("17 05:19:40", 1)]
    [TestCase("17 05:01:00", 0)]
    public async Task AStartAndAStopCountWhenTheTimeBetweenAllowsIt(string stopped, int operations) {
        var user = await StartTrace();

        new Player(this, user, TraceEpisode(1420), "play", "tv").Start("17 05:00:00", 0).StopAt(stopped, 1180, false);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(operations));
    }

    [TestCase(false, 0)]
    [TestCase(true, 1)]
    public async Task ResumingPastThePercentageCountsOnlyWhenItIsPlayed(bool plays, int operations) {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        Saved(user, episode, 1180);

        var player = new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 1180);
        if (plays)
            player.StopAt("17 05:00:15", 1195, false);
        else
            player.Report("17 05:00:05", 1180, true).Stop("17 05:00:15", completed: false);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(operations));
    }

    [Test]
    public async Task WithoutARuntimeOnlyJellyfinsCompletionCounts([Values] bool completed) {
        var user = await StartTrace();
        var episode = _harness.Library.Episode("Fixture Show", 1, 5);

        new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:19:40", 1180).Stop("17 05:19:41", completed);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(completed ? 1 : 0));
    }

    /// <summary>The runtime was not known yet while the episode played, so the stop is the first chance to judge it.</summary>
    [Test]
    public async Task ARuntimeThatArrivesByTheStopIsUsed() {
        var user = await StartTrace();
        var episode = _harness.Library.Episode("Fixture Show", 1, 5);
        var player = new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:19:40", 1180);

        episode.RunTimeTicks = 1420 * Second;
        player.Stop("17 05:19:41", completed: false);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    [Test]
    public async Task AnIgnoredItemOrAStopWithoutUsersStartsNothing() {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        episode.Tags = ["jas-ignore"];

        new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:18:30", 1110).StopAt("17 05:19:40", 1180, false).Stop("17 05:19:41");
        Stop(TraceEpisode(1420), true);
        await _runner.Drain();

        Assert.That(Operations(user), Is.Zero);
    }

    // ---- Settings that change during a watch ----

    [Test]
    public async Task ANewPercentageAppliesFromTheNextWatch() {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:05:00", 300);
        Threshold(user, 60);

        player.PlayTo("17 05:15:00", 900);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero, "past 60%, but this watch began with 80%");
        player.PlayTo("17 05:19:00", 1140);
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1));

        new Player(this, user, TraceEpisode(1420, 6), "next", "phone").Start("17 05:30:00", 0).PlayTo("17 05:44:20", 860);
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(2));
    }

    [Test]
    public async Task ChoosingPlayerExitDuringAWatchLeavesItsPercentageAlone() {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:18:30", 1110);
        Threshold(user, TrackerThreshold.PlayerExit);

        player.StopAt("17 05:19:40", 1180, false);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>The server's own limit applies at once: a percentage above it was never one the user could have.</summary>
    [Test]
    public async Task LoweringTheServersLimitBelowThePercentageLeavesItToThePlayersExit() {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        var player = new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:15:00", 900);
        _configuration.MaxResumePct = 75;

        player.PlayTo("17 05:19:10", 1150);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero);
        player.Stop("17 05:19:11");
        await _runner.Drain();

        Assert.That(Triggers(user.Id, episode), Is.EqualTo(new[] { CompletionTrigger.Stop }));
    }

    [Test]
    public async Task AUserWithoutSettingsAtTheStopIsNotUpdated() {
        var user = await StartTrace(TraceProviders);
        var episode = Seed(TraceItem.MidSeason, 1420);
        var player = new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:18:30", 1110);
        _harness.Configuration.UserConfig = [];

        player.StopAt("17 05:19:40", 1180, false);
        await _runner.Drain();

        Assert.That(TraceProviders.SelectMany(provider => _harness.Tracker(provider).Writes), Is.Empty);
    }

    // ---- Positions nobody reported ----

    /// <summary>24 December, on an anime episode: silent from the start, stopped by Jellyfin after eight minutes, back at 784 s and played to the end.</summary>
    [Test]
    public async Task AnEpisodeCountsWhenItsPlayerWasSilentAndJellyfinStoppedIt(
        [Values(SeekProtection.Relaxed, SeekProtection.Balanced, SeekProtection.Strict)] SeekProtection protection) {
        var user = await StartTrace();
        _harness.Configuration.UserConfig!.Single(config => config.UserId == user.Id).SeekProtection = protection;
        var player = new Player(this, user, TraceEpisode(1440), "play", "tv").Start("17 01:05:16", 0);
        for (int second = 1; second <= 481; second++)
            player.Guess($"17 01:{5 + (16 + second) / 60:00}:{(16 + second) % 60:00}", second);
        player.Under(null).StopAt("17 01:13:20", 0, completed: false);
        player.Under("play").Report("17 01:19:16", 784).PlayTo("17 01:30:12", 1440).Stop("17 01:30:13");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>The app was killed at 1080 s. Jellyfin guesses on for five minutes, past 80%, then stops the playback where it was left.</summary>
    [Test]
    public async Task ThePercentageIsNeverReachedByAGuess() {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:18:00", 1080);
        for (int second = 10; second <= 300; second += 10)
            player.Guess($"17 05:{18 + second / 60:00}:{second % 60:00}", 1080 + second);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero);

        player.Stop("17 05:23:30", completed: false);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero);
        Assert.That(ProgressLines().Count(line => line.Contains("it is waiting for the player to confirm the position", StringComparison.Ordinal)), Is.EqualTo(5), "one a minute");
    }

    [Test]
    public async Task ThePlayersOwnReportConfirmsAGuess() {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:18:50", 1130)
            .Guess("17 05:18:57", 1137);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero);

        player.Report("17 05:19:00", 1140);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    // ---- Together with a watched mark ----

    /// <summary>Jellyfin leaves the episode unplayed at 83%, so the user may well tick it themselves.</summary>
    [Test]
    public async Task TickingTheEpisodeAfterTheStopAddsNothing() {
        var user = await StartTrace();
        _second = ToggleHost();
        await _second.StartAsync(default);
        var episode = TraceEpisode(1420);

        new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:18:30", 1110).StopAt("17 05:19:40", 1179, false);
        await _runner.Drain();
        Toggle(user.Id, episode, true);
        await Task.Delay(WatchedToggleTrigger.CoalesceWindow + TimeSpan.FromMilliseconds(500));
        await _runner.Drain();

        Assert.That(_store.ReadForUser(user.Id).Select(view => view.Kind), Is.EqualTo(new[] { OperationKind.Playback }));
    }

    // ---- A stop before the segments are known ----

    private TaskCompletionSource<IEnumerable<MediaSegmentDto>> _reading = null!;

    [SetUp]
    public void NothingIsReadYet() => _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The episode was watched to 800 s, then its last scenes and its ending were skipped by the stop at 1400 s: 600 s, more than
    /// the 284 s allowed. Its segments are still being read. They will say that the ending starts at 1000 s.
    /// </summary>
    private async Task<(User User, BaseItem Episode, Player Player)> StopBeforeTheSegments(int percent, bool completed) {
        var manager = new Mock<IMediaSegmentManager>();
        Task<IEnumerable<MediaSegmentDto>> none = Task.FromResult<IEnumerable<MediaSegmentDto>>([]);
        bool first = true;
        manager.Setup(m => m.GetSegmentsAsync(It.IsAny<BaseItem>(), It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()))
            .Returns(() => {
                bool isFirst = first;
                first = false;
                return isFirst ? _reading.Task : none;
            });
        _segments = new PlaybackSegmentReader(manager.Object, new Mock<ILibraryManager>().Object, NullLogger<PlaybackSegmentReader>.Instance);
        var user = await StartTrace();
        Threshold(user, percent);
        var episode = TraceEpisode(1420);
        var player = new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:13:20", 800).StopAt("17 05:13:22", 1400, completed);
        return (user, episode, player);
    }

    private void Answer(BaseItem episode) => _reading.SetResult([
        new MediaSegmentDto { ItemId = episode.Id, Type = MediaSegmentType.Outro, StartTicks = 1000 * Second, EndTicks = 1400 * Second }]);

    [TestCase(80, false, CompletionTrigger.Threshold)]
    [TestCase(80, true, CompletionTrigger.Threshold)]
    [TestCase(TrackerThreshold.PlayerExit, true, CompletionTrigger.Stop)]
    public async Task AStopWaitsForSegmentsThatCouldMakeItCount(int percent, bool completed, CompletionTrigger trigger) {
        var (user, episode, player) = await StopBeforeTheSegments(percent, completed);
        player.Stop("17 05:13:22.006", completed);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero);

        Answer(episode);
        await Finished(user.Id, 1);
        await _host!.StopAsync(default);

        Assert.That(Triggers(user.Id, episode), Is.EqualTo(new[] { trigger }));
        Assert.That(Rejections(), Is.Zero);
        Assert.That(StopLines().Count(line => line.Contains("it counted", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public async Task AfterTheWaitTheStopIsJudgedWithoutThem() {
        _segmentWait = TimeSpan.FromMilliseconds(50);
        var (user, episode, player) = await StopBeforeTheSegments(80, true);
        await WaitUntil(() => StopLines().Length == 1);
        Assert.That(_logs.At(LogLevel.Debug), Has.Some.StartsWith("Stopped waiting for the media segments of Episode 5"));

        Answer(episode);
        await _watches.SegmentsOf(user.Id, episode.Id, Guid.Parse(WatchId(StopLines()[0])))!;
        player.Stop("17 05:18:30");
        await _host!.StopAsync(default);
        await _runner.Drain();

        Assert.That(Operations(user), Is.Zero, "decided, so what arrives later changes nothing");
        Assert.That(Rejections(), Is.EqualTo(1));
    }

    [Test]
    public async Task SegmentsThatCannotBeReadEndTheWait() {
        var (user, _, _) = await StopBeforeTheSegments(80, true);

        _reading.SetException(new InvalidOperationException("database is locked"));
        await WaitUntil(() => Rejections() == 1);
        await _runner.Drain();

        Assert.That(Operations(user), Is.Zero);
        Assert.That(_logs.At(LogLevel.Debug), Has.None.StartsWith("Stopped waiting"));
    }

    [Test]
    public async Task TheNextEpisodeDoesNotDisturbAStopThatWaits() {
        var (user, episode, _) = await StopBeforeTheSegments(80, true);
        new Player(this, user, TraceEpisode(1420, 6), "next", "phone").Start("17 05:13:23", 0).PlayTo("17 05:14:23", 60);

        Answer(episode);

        Assert.That((await Finished(user.Id, 1)).Single().Source, Is.EqualTo("Fixture Show · episode 5"));
    }

    /// <summary>The viewer goes back and watches on. The old stop decides nothing, and the watch counts once, by its own reports.</summary>
    [Test]
    public async Task AWatchThatGoesOnDropsTheStopThatWaits() {
        var (user, episode, player) = await StopBeforeTheSegments(80, true);
        player.Report("17 05:13:30", 700);

        Answer(episode);
        await WaitUntil(() => _logs.At(LogLevel.Debug).Any(line => line.StartsWith("Dropped a stop for Episode 5 that waited", StringComparison.Ordinal)));
        player.PlayTo("17 05:20:00", 1090).StopAt("17 05:20:01", 1091, false);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>Jellyfin raises events on their own threads, so a report can arrive just after the stop it came before.</summary>
    [Test]
    public async Task AReportThatCrossesWithTheStopDoesNotCancelIt() {
        var (user, episode, player) = await StopBeforeTheSegments(TrackerThreshold.PlayerExit, true);
        player.Report("17 05:13:22.020", 800);

        Answer(episode);

        Assert.That(await Finished(user.Id, 1), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task ShuttingDownWaitsForTheStop([Values] bool answered) {
        _segmentWait = TimeSpan.FromMilliseconds(answered ? 30_000 : 50);
        var (user, episode, _) = await StopBeforeTheSegments(80, true);

        Task stopping = _host!.StopAsync(default);
        if (answered)
            Answer(episode);
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(StopLines(), Has.Length.EqualTo(1));
        Assert.That(_ledger.RecentFor(user.Id, episode.Id, CompletionLedger.DedupeWindow), Has.Count.EqualTo(answered ? 1 : 0));
    }

    /// <summary>Nothing skipped, or too little watched for any marker to help: the answer is known at once.</summary>
    [TestCase(1200, 1210, 1)]
    [TestCase(300, 300, 0)]
    [TestCase(60, 1400, 0)]
    public async Task AStopWaitsForNothingThatCannotMatter(long played, long stopped, int operations) {
        _segments = new PlaybackSegmentReader(Mock.Of<IMediaSegmentManager>(m => m.GetSegmentsAsync(It.IsAny<BaseItem>(), It.IsAny<IEnumerable<MediaSegmentType>>(),
            It.IsAny<LibraryOptions>(), It.IsAny<bool>()) == _reading.Task), new Mock<ILibraryManager>().Object, NullLogger<PlaybackSegmentReader>.Instance);
        var user = await StartTrace();
        Threshold(user, TrackerThreshold.PlayerExit);

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo($"17 05:{played / 60:00}:{played % 60:00}", played)
            .StopAt($"17 05:{(played + 11) / 60:00}:{(played + 11) % 60:00}", stopped, true);

        Assert.That(StopLines(), Has.Length.EqualTo(1));
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(operations));
    }
}
