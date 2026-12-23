using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Characterization;
using jellyfin_anidoki_unit_tests.Logging;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>
/// Playback as the server logs of 14–17 December 2026 show it, replayed on a fake clock. The logs are summaries: AniDōki
/// wrote about one line a minute, so the reports between two lines are reconstructed, runtimes are assumed from the
/// seconds a stop needed, and every ID is made up. A test named "today" pins a fault that a later H8 task fixes.
/// </summary>
public partial class TriggerCharacterizationTests {
    private static readonly ApiName[] TraceProviders = [ApiName.AniList, ApiName.Mal, ApiName.Kitsu];

    /// <summary>What a user's list holds before the trace: a season one episode short of its end, or an unstarted film.</summary>
    public enum TraceItem { MidSeason, Finale, Film }

    /// <summary>Sends one player's reports. Without a play session only the Jellyfin session tells them apart.</summary>
    /// <param name="session">The Jellyfin session and the device.</param>
    /// <param name="deviceOnly">The client is known by its device alone.</param>
    private sealed class Player(TriggerCharacterizationTests test, User user, BaseItem item, string? playSession, string session, bool deviceOnly = false) {
        private string? _playSession = playSession;
        private readonly SessionInfo _session = new(test._sessions.Object, NullLogger.Instance) { Id = session, UserId = user.Id, DeviceId = session };
        private long _position;
        private bool _paused;

        public Player Start(string time, long seconds) {
            At(time);
            _position = seconds;
            _paused = false;
            test._sessions.Raise(s => s.PlaybackStart += null, Fill(new PlaybackProgressEventArgs()));
            return this;
        }

        /// <summary>One report, at a position the player may have jumped to.</summary>
        public Player Report(string time, long seconds, bool paused = false) {
            At(time);
            Send(seconds, paused);
            return this;
        }

        /// <summary>A report Jellyfin made up itself, as it does every second between the client's own.</summary>
        public Player Guess(string time, long seconds) {
            At(time);
            var guess = Fill(new PlaybackProgressEventArgs());
            guess.PlaybackPositionTicks = seconds * Second;
            guess.IsAutomated = true;
            test._sessions.Raise(s => s.PlaybackProgress += null, guess);
            return this;
        }

        /// <summary>Plays on to <paramref name="seconds"/>, reporting every 10 s up to <paramref name="time"/>.</summary>
        public Player PlayTo(string time, long seconds) {
            DateTimeOffset from = test._clock.Now, to = Parse(time);
            long start = _position;
            int steps = Math.Max(1, (int)((to - from).TotalSeconds / 10));
            for (int step = 1; step <= steps; step++) {
                test._clock.Now = from + (to - from) * step / steps;
                Send(start + (seconds - start) * step / steps, false);
            }
            return this;
        }

        /// <summary>The player goes on under another play session, or under none, as Jellyfin's own idle stop does.</summary>
        public Player Under(string? other) {
            _playSession = other;
            return this;
        }

        /// <summary>Stops at <paramref name="seconds"/>, which no report has mentioned.</summary>
        public Player StopAt(string time, long seconds, bool completed) {
            _position = seconds;
            return Stop(time, completed);
        }

        public Player Stop(string time, bool completed = true, bool withPosition = true) {
            At(time);
            var stop = (PlaybackStopEventArgs)Fill(new PlaybackStopEventArgs());
            if (!withPosition)
                stop.PlaybackPositionTicks = null;
            stop.PlayedToCompletion = completed;
            test._sessions.Raise(s => s.PlaybackStopped += null, stop);
            return this;
        }

        private void Send(long seconds, bool paused) {
            _position = seconds;
            _paused = paused;
            test._sessions.Raise(s => s.PlaybackProgress += null, Fill(new PlaybackProgressEventArgs()));
        }

        private PlaybackProgressEventArgs Fill(PlaybackProgressEventArgs report) {
            report.Users = [user];
            report.Item = item;
            report.PlaySessionId = _playSession;
            report.Session = deviceOnly ? null : _session;
            report.DeviceId = session;
            report.PlaybackPositionTicks = _position * Second;
            report.IsPaused = _paused;
            return report;
        }

        /// <summary>Moves the player without a report, for a client that sends none.</summary>
        public Player At(string time, long seconds) {
            At(time);
            _position = seconds;
            return this;
        }

        private void At(string time) => test._clock.Now = Parse(time);

        private static DateTimeOffset Parse(string time) =>
            DateTimeOffset.ParseExact("2026-12-" + time, "yyyy-MM-dd HH:mm:ss.FFF", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    /// <summary>
    /// Captures the playback lines only: the pipeline's Debug diagnostics read Series.Children, which the mocked library cannot build.
    /// </summary>
    private sealed class PlaybackLogs(CapturedLogs logs) : ILoggerFactory {
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(PlaybackListener).FullName ? logs.CreateLogger(categoryName) : NullLogger.Instance;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }

    /// <summary>The server the logs came from: 85% counts as played, every user updates at 80%, and rewatches are counted.</summary>
    private async Task<User> StartTrace(ApiName[]? providers = null) {
        var user = NewUser();
        _harness.ConfigureUser(user.Id, planToWatchOnly: true, rewatchCompleted: true, providers ?? []);
        Threshold(user, 80);
        _maxResumePct = 85;
        _loggerFactory = new PlaybackLogs(_logs);
        await StartPlayback();
        return user;
    }

    private BaseItem TraceEpisode(long runtimeSeconds, int number = 5) {
        var episode = _harness.Library.Episode("Fixture Show", 1, number);
        episode.RunTimeTicks = runtimeSeconds * Second;
        return episode;
    }

    private BaseItem Seed(TraceItem kind, long runtimeSeconds) {
        BaseItem item;
        if (kind == TraceItem.Film) {
            item = _harness.Library.Movie("Fixture Movie");
            item.RunTimeTicks = runtimeSeconds * Second;
            _harness.SeedAll(SyncHarness.Entry(500, "Fixture Movie", 1, new MyListStatus { Status = Status.Plan_to_watch, RewatchCount = 0 }));
        } else {
            item = TraceEpisode(runtimeSeconds, kind == TraceItem.Finale ? 12 : 4);
            _harness.SeedAll(SyncHarness.Entry(500, "Fixture Show", 12,
                new MyListStatus { Status = Status.Watching, NumEpisodesWatched = kind == TraceItem.Finale ? 11 : 3, RewatchCount = 0 }));
        }
        return item;
    }

    private void Saved(User user, BaseItem item, long seconds) =>
        _userData.Setup(manager => manager.GetUserData(user, item)).Returns(new UserItemData { Key = "key", PlaybackPositionTicks = seconds * Second });

    private int Operations(User user) => _store.ReadForUser(user.Id).Count(view => view.Kind == OperationKind.Playback);

    private int Rejections() => _logs.At(LogLevel.Information).Count(line => line.StartsWith("Did not count", StringComparison.Ordinal));

    /// <summary>
    /// The rewatch counts a tracker was sent, in order. MAL's reads carry no count, so it gets two writes for a rewatch: one
    /// that finishes the entry and one with the count its reply gave.
    /// </summary>
    private IEnumerable<int> RewatchCounts(ApiName provider) =>
        _harness.Tracker(provider).Writes.Where(write => write.RewatchCount != null).Select(write => write.RewatchCount.GetValueOrDefault());

    /// <summary>
    /// Episode 10, 14–15 December: finished on the second evening, and never counted then. What the first evening covered is
    /// stored, so it counts at 80% during playback, whether or not the server restarted in between.
    /// </summary>
    [Test]
    public async Task Episode10CountsAtThePercentageFromWhatTheFirstEveningCovered([Values] bool restarts) {
        var user = await StartTrace();
        var episode = TraceEpisode(1540, 10);

        new Player(this, user, episode, "first evening", "phone").Start("14 23:56:56.194", 0).PlayTo("15 00:04:57.184", 481);
        if (restarts)
            await Restart();
        var second = new Player(this, user, episode, "second evening", "phone").Start("15 15:18:10.900", 0)
            .Report("15 15:18:16.032", 194).Report("15 15:18:16.040", 194, true)
            .Report("15 15:18:18.049", 270).Report("15 15:18:19.775", 340).Report("15 15:18:21.892", 415)
            .PlayTo("15 15:20:11.810", 524).Report("15 15:20:11.816", 524, true).Report("15 15:20:25.988", 524)
            .PlayTo("15 15:31:46.000", 1220);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero, "80% of 1540 s is 1232 s");

        second.PlayTo("15 15:32:06.000", 1240);
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1), "live, as the 80% passes");

        second.PlayTo("15 15:33:11.295", 1304).PlayTo("15 15:33:56.900", 1349).Report("15 15:33:57.901", 1539).Stop("15 15:33:58.008");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1));
        Assert.That(Rejections(), Is.Zero);
    }

    /// <summary>
    /// The abandoned tab, 19–21 December: paused at 618 s in a browser for days, while the episode is finished on a tablet from
    /// there. The tablet goes on from what the tab covered; the tab never counts, before or after a restart.
    /// </summary>
    [Test]
    public async Task TheTabletGoesOnFromTheAbandonedTabWhichNeverCounts([Values] bool restartsBefore) {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        var tab = new Player(this, user, episode, null, "web").Start("19 01:45:00", 0).PlayTo("19 01:55:18", 618).Report("19 01:55:19", 618, true);
        for (int hour = 2; hour < 24; hour++)
            tab.Report($"19 {hour:00}:00:00", 618, true).Stop($"19 {hour:00}:30:00", completed: false);
        if (restartsBefore)
            await Restart();
        tab.Report("20 02:28:00", 618, true);

        var tablet = new Player(this, user, episode, "tablet play", "tablet").Start("20 02:28:37", 618).PlayTo("20 02:37:07", 1128);
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero, "80% of 1420 s is 1136 s");
        tab.Report("20 02:37:08", 618, true);
        tablet.PlayTo("20 02:37:27", 1147);
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1));

        tab.Report("20 02:37:28", 618, true).Stop("20 02:38:37");
        tablet.PlayTo("20 02:42:00", 1410).Stop("20 02:42:01");
        await Restart();
        tab.Report("20 21:01:00", 618, true).Stop("20 21:31:00").Report("21 09:00:00", 618, true).Stop("21 09:30:00", completed: false);
        await Restart();
        tab.Report("21 10:00:00", 618, true);
        await _runner.Drain();
        await _checkpoints.Flush();

        Assert.That(Operations(user), Is.EqualTo(1));
        Assert.That(Rejections(), Is.Zero);
        Assert.That(_checkpoints.Load(user.Id, episode.Id).Select(row => row.State), Is.All.EqualTo(CheckpointState.Closed), "nothing is left unfinished");
    }

    /// <summary>Day of Atonement with two server restarts while the finished episode stays paused, then played to its end.</summary>
    [Test]
    public async Task AFinishedWatchStaysClosedAcrossRestarts([Values] TraceItem kind, [Values(TrackerThreshold.PlayerExit, 80)] int percent, [Values(null, "play")] string? play) {
        var user = await StartTrace(TraceProviders);
        Threshold(user, percent);
        var item = Seed(kind, 1430);
        var player = new Player(this, user, item, play, "web").Start("17 06:35:15", 0).PlayTo("17 06:56:31", 1276).Report("17 06:56:32", 1276, true).Stop("17 07:22:52");
        await _runner.Drain();

        await Restart();
        player.Report("17 09:00:00", 1276, true).Stop("17 09:30:00");
        await Restart();
        player.Report("17 14:01:09", 1276, true).Report("17 14:38:10", 1276).PlayTo("17 14:40:40", 1426).Stop("17 14:40:45");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        AssertFalseRewatches(0);
        Assert.That(Rejections(), Is.Zero);
    }

    /// <summary>The server restarts: what is in memory is gone, and the players go on reporting.</summary>
    private async Task Restart() {
        await _host!.StopAsync(CancellationToken.None);
        _checkpoints = WatchTrackerTests.Checkpoints(Path.Combine(_directory, "anidoki.db"));
        await StartPlayback();
    }

    /// <summary>The log has no report between 1304 s and the ending, so the trace above assumes the playing in between. It counts without it too.</summary>
    [Test]
    public async Task Episode10CountsWithoutTheAssumedReports() {
        var user = await StartTrace();

        new Player(this, user, TraceEpisode(1540, 10), "second evening", "phone").Start("15 15:18:10.900", 0)
            .Report("15 15:18:16.032", 194).Report("15 15:18:18.049", 270).Report("15 15:18:19.775", 340).Report("15 15:18:21.892", 415)
            .PlayTo("15 15:33:11.295", 1304).Report("15 15:33:57.901", 1539).Stop("15 15:33:58.008");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>New Hope, 15–16 December: watched over three sessions without a play session, then stopped twice 38 ms apart.</summary>
    [Test]
    public async Task NewHopeIsUpdatedOnceAtThePercentage() {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);

        new Player(this, user, episode, "afternoon", "phone").Start("15 16:26:22.014", 0)
            .PlayTo("15 16:35:00.000", 518).Report("15 16:35:01.000", 1).PlayTo("15 16:44:39.422", 579).Report("15 16:44:39.500", 616, true);
        Saved(user, episode, 616);
        new Player(this, user, episode, null, "web").Start("15 21:36:15.348", 616).Report("15 21:36:18.119", 619, true);
        Saved(user, episode, 619);
        var night = new Player(this, user, episode, null, "web night").Start("16 00:00:12.176", 619)
            .PlayTo("16 00:00:43.254", 650).Report("16 00:00:43.300", 650, true).Report("16 00:02:15.633", 650)
            .PlayTo("16 00:03:59.093", 754).Report("16 00:03:59.100", 754, true).Report("16 00:04:38.076", 754)
            .PlayTo("16 00:05:29.760", 805).Report("16 00:05:29.800", 805, true).Report("16 00:07:52.003", 805)
            .PlayTo("16 00:11:16.662", 1010).Report("16 00:11:16.700", 1010, true).Report("16 00:21:03.671", 1010)
            .PlayTo("16 00:26:04.000", 1310).Report("16 00:26:20.491", 1415);
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1), "80% of 1420 s is 1136 s, passed during playback");

        night.Stop("16 00:26:25.759").Stop("16 00:26:25.797");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>Dungeon Attack, 16 December: resumed the next morning without a play session.</summary>
    [Test]
    public async Task DungeonAttackIsUpdatedAtThePercentage() {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);

        new Player(this, user, episode, null, "web night").Start("16 00:26:26.624", 0)
            .PlayTo("16 00:28:11.000", 104).Report("16 00:28:11.406", 194).PlayTo("16 00:29:25.500", 267).Report("16 00:29:25.501", 267, true);
        Saved(user, episode, 309);
        var morning = new Player(this, user, episode, null, "web morning").Start("16 10:05:43.686", 309)
            .PlayTo("16 10:18:08.515", 1053).PlayTo("16 10:22:38.000", 1323);
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1), "80% of 1420 s is 1136 s, passed during playback");

        morning.Report("16 10:24:05.732", 1415).Stop("16 10:24:11.072");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        Assert.That(Rejections(), Is.Zero);
    }

    /// <summary>With a play session the percentage and both stops share one key, so a finale is written once.</summary>
    [TestCase(TraceItem.Finale)]
    [TestCase(TraceItem.Film)]
    public async Task AWatchCountedAtThePercentageIsWrittenOnceWhateverStopsFollow(TraceItem kind) {
        var user = await StartTrace(TraceProviders);
        var item = Seed(kind, 1420);

        new Player(this, user, item, "play", "phone").Start("17 05:00:00.000", 0).PlayTo("17 05:23:00.000", 1380)
            .Stop("17 05:23:01.000").Stop("17 05:23:01.030");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        AssertFalseRewatches(0);
        Assert.That(TraceProviders.Select(provider => _harness.Tracker(provider).Writes.Count), Is.All.EqualTo(1));
    }

    /// <summary>
    /// Black Guardian and four others: a player without a play session sent its stop twice, 6 to 64 ms apart. The second
    /// operation waited for the first, so the log shows it starting 7 to 8 s later.
    /// </summary>
    [Test]
    public async Task ASecondStopWithoutAPlaySessionAddsNothing([Values] TraceItem kind, [Values(TrackerThreshold.PlayerExit, 80)] int percent) {
        var user = await StartTrace(TraceProviders);
        Threshold(user, percent);
        var item = Seed(kind, 1420);

        new Player(this, user, item, null, "web").Start("17 06:14:21.822", 0).PlayTo("17 06:35:11.000", 1250)
            .Stop("17 06:35:11.892").Stop("17 06:35:11.898");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        AssertFalseRewatches(0);
    }

    /// <summary>
    /// Day of Atonement, 17 December: stopped by Jellyfin while paused at 1276 s, then left paused for seven hours. The
    /// stops, the first report after each and the ending are from the log. The reports marked "assumed" are not: the log
    /// says only how many a stop was judged on.
    /// </summary>
    [Test]
    public async Task APausedFinishedWatchIsUpdatedOnceHoweverLongItStays([Values] TraceItem kind, [Values(TrackerThreshold.PlayerExit, 80)] int percent) {
        var user = await StartTrace(TraceProviders);
        Threshold(user, percent);
        var item = Seed(kind, 1430);
        var player = new Player(this, user, item, null, "web").Start("17 06:35:15.188", 0)
            .PlayTo("17 06:42:22.440", 427).Report("17 06:42:22.445", 427, true).Report("17 06:42:25.582", 427)
            .PlayTo("17 06:56:34.940", 1276).Report("17 06:56:34.950", 1276, true).Stop("17 07:22:52.777");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1), "the watch itself");

        (string FirstReport, string[] Assumed, string Stop)[] idle = [
            ("07:25:20.561", [], "07:32:52.801"),
            ("07:45:17.747", [], "07:50:17.770"),
            ("07:54:58.713", ["08:01:46.476"], "08:06:46.476"),
            ("08:15:19.362", ["08:35:24.040"], "08:40:24.040"),
            ("08:45:25.000", ["08:55:26.959"], "09:00:26.959"),
            ("09:02:39.000", ["09:15:31.065", "09:25:31.065"], "09:30:31.065"),
            ("09:35:32.000", ["09:45:36.177"], "09:50:36.177"),
            ("09:53:27.000", [], "10:00:36.170"),
            ("10:03:35.000", ["10:15:36.177"], "10:20:36.177"),
            ("10:21:06.000", ["10:35:00.000", "10:41:03.827"], "10:46:03.827"),
            ("10:51:06.000", [], "10:56:06.474"),
            ("11:01:07.000", [], "11:06:07.268"),
            ("11:11:04.000", ["11:20:00.000", "11:31:10.381"], "11:36:10.381"),
            ("11:47:06.360", ["11:55:24.689"], "12:00:24.689"),
            ("12:05:42.227", ["12:12:00.000", "12:17:06.127"], "12:22:06.127"),
            ("12:32:50.772", ["12:44:25.682"], "12:49:25.682"),
            ("12:50:55.377", ["13:20:00.000", "13:40:00.291"], "13:45:00.291"),
        ];
        foreach (var (first, assumed, stop) in idle) {
            foreach (string report in assumed.Prepend(first))
                player.Report("17 " + report, 1276, true);
            player.Stop("17 " + stop);
            await _runner.Drain();
        }
        Assert.That(Operations(user), Is.EqualTo(1), "every idle stop belongs to the one watch");

        player.Report("17 14:01:09.617", 1276, true).Report("17 14:38:10.030", 1276).PlayTo("17 14:39:10.021", 1336)
            .Report("17 14:39:14.148", 1430).Stop("17 14:39:14.253");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1), "the real ending");
        Assert.That(Rejections(), Is.Zero);
        AssertFalseRewatches(0);
    }

    /// <summary>The first operation completes the entry; every repeat after it is written as one more rewatch, on all three trackers.</summary>
    private void AssertFalseRewatches(int expected) {
        foreach (ApiName provider in TraceProviders)
            Assert.That(RewatchCounts(provider), Is.EqualTo(Enumerable.Range(1, expected)), provider.ToString());
    }

    /// <summary>
    /// 1420 s at 80% needs 1136 s. Playing 0–600 and 840–1140 is 900 s, so the 240 s skipped have to count: Balanced allows 284 s,
    /// Strict 142 s.
    /// </summary>
    [TestCase(SeekProtection.Balanced, null, 1)]
    [TestCase(SeekProtection.Strict, null, 0)]
    [TestCase(SeekProtection.Strict, SeekProtection.Relaxed, 1)]
    [TestCase(SeekProtection.Relaxed, SeekProtection.Strict, 0)]
    public async Task TheAdminsSeekProtectionAppliesUnlessTheUserChoseTheirOwn(SeekProtection admin, SeekProtection? own, int updates) {
        var user = await StartTrace();
        _harness.Configuration.DefaultSeekProtection = admin;
        _harness.Configuration.UserConfig!.Single(config => config.UserId == user.Id).SeekProtection = own;

        SkipFourMinutes(user);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(updates));
    }

    private Player SkipFourMinutes(User user) =>
        new Player(this, user, TraceEpisode(1420), "skips", "phone").Start("18 20:00:00", 0).PlayTo("18 20:10:00", 600).Report("18 20:10:01", 840).PlayTo("18 20:15:01", 1140);

    [Test]
    public async Task WithSeekProtectionOffAJumpToThePercentageCounts() {
        var user = await StartTrace();
        _harness.Configuration.UserConfig!.Single(config => config.UserId == user.Id).SeekProtection = SeekProtection.Off;

        new Player(this, user, TraceEpisode(1420), "jump", "phone").Start("18 20:00:00", 0).Report("18 20:00:10", 10).Report("18 20:00:11", 1140);
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    [Test]
    public async Task AChangedSeekProtectionAppliesFromTheNextWatch() {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        var player = new Player(this, user, episode, "first", "phone").Start("18 20:00:00", 0).PlayTo("18 20:10:00", 600);
        _harness.Configuration.UserConfig!.Single(config => config.UserId == user.Id).SeekProtection = SeekProtection.Strict;

        player.Report("18 20:10:01", 840).PlayTo("18 20:15:01", 1140).Stop("18 20:15:02");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1), "this watch began under Balanced");

        new Player(this, user, TraceEpisode(1420, 6), "second", "phone").Start("18 21:00:00", 0).PlayTo("18 21:10:00", 600).Report("18 21:10:01", 840).PlayTo("18 21:15:01", 1140);
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1), "the next one is judged by Strict");
    }
}
