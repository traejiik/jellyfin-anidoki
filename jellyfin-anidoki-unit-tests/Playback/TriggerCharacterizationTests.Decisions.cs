using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>What the log says about each playback decision (H8.1): why it counted or not, once per change, without anything private.</summary>
public partial class TriggerCharacterizationTests {
    private string[] ProgressLines() => _logs.At(LogLevel.Debug).Where(line => line.Contains(" is at ", StringComparison.Ordinal)).ToArray();

    private string[] StopLines() => _logs.At(LogLevel.Debug).Where(line => line.Contains(" stopped at ", StringComparison.Ordinal)).ToArray();

    /// <summary>The line without its watch ID, which is new every time.</summary>
    private static string WithoutId(string line) => Regex.Replace(line, "watch [0-9a-f-]{36}", "watch #");

    private static string WatchId(string line) => Regex.Match(line, "watch ([0-9a-f-]{36})").Groups[1].Value;

    [Test]
    public async Task AWatchLogsOneLineAMinuteAndOneWhenItPassesThePercentage() {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:10:00", 600);

        Assert.That(ProgressLines(), Has.Length.EqualTo(10), "the first report, at 10 s, and one a minute after it");

        player.PlayTo("17 05:20:00", 1200);

        Assert.That(ProgressLines(), Has.Length.EqualTo(21), "nine more minutes, the change at 1140 s, and a minute after that");
        Assert.That(ProgressLines().Count(line => line.Contains("it reached the target", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(WithoutId(ProgressLines().Single(line => line.Contains("it reached the target", StringComparison.Ordinal))), Is.EqualTo(
            $"Playback of Episode 5 is at 1140 s, paused False, for user {user.Id}: it reached the target; credited 1140 s of the 1136 s needed "
            + "(played 1140 s, skipped 0 s with 284 s allowed, recognised 0 s, restored 0 s), 114 progress reports, watch # by play session, target 80%, the user's choice, seek protection Balanced"));
    }

    [Test]
    public async Task HoursOfPausedReportsLogOneLine() {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:05:00", 300);
        int before = ProgressLines().Length;

        for (int hour = 6; hour < 11; hour++) {
            for (int minute = 0; minute < 60; minute++)
                player.Report($"17 {hour:00}:{minute:00}:00", 300, true);
        }

        Assert.That(ProgressLines(), Has.Length.EqualTo(before + 1));
    }

    [Test]
    public async Task AnUnfinishedStopSaysWhy() {
        var user = await StartTrace();

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:05:00", 300).Stop("17 05:05:05", completed: false);

        Assert.That(StopLines().Select(WithoutId), Is.EqualTo(new[] {
            $"Playback of Episode 5 stopped at 300 s, last reported at 300 s, for user {user.Id}: it stayed below the target; credited 300 s of the 1136 s needed "
            + "(played 300 s, skipped 0 s with 284 s allowed, recognised 0 s, restored 0 s), 30 progress reports judged by Measured, watch # by play session, "
            + "target 80%, the user's choice, seek protection Balanced"
        }));
        Assert.That(WatchId(StopLines().Single()), Is.EqualTo(WatchId(ProgressLines()[0])));
    }

    [Test]
    public async Task AnUnfinishedStopOnPlayerExitSaysWhatIsMissing() {
        var user = await StartTrace();
        Threshold(user, TrackerThreshold.PlayerExit);

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:22:00", 1320).Stop("17 05:22:05", completed: false);

        Assert.That(StopLines().Single(), Does.Contain("Jellyfin did not count it as finished").And.Contain("judged by NotPlayedToCompletion")
            .And.Contain("target player exit, the user's choice"));
    }

    /// <summary>The line Episode 10 needed: the re-seek was charged, and only the allowance came back.</summary>
    [Test]
    public async Task ARejectedStopShowsWhatWasSkipped() {
        var user = await StartTrace();
        var episode = TraceEpisode(1540, 10);
        Saved(user, episode, 60);

        new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 60).PlayTo("17 05:05:00", 360)
            .Report("17 05:05:01", 1000).PlayTo("17 05:10:01", 1300).Report("17 05:10:01.500", 1300).Stop("17 05:10:02");
        // The skip may have been an ending, so the stop waits for the segments.
        await WaitUntil(() => StopLines().Length > 0);

        Assert.That(WithoutId(StopLines().Single()), Does.StartWith(
            $"Playback of Episode 10 stopped at 1300 s, last reported at 1300 s, for user {user.Id}: it stayed below the target; credited 1000 s of the 1232 s needed "
            + "(played 632 s, skipped 607 s with 308 s allowed, recognised 0 s, restored 60 s)"));
    }

    [Test]
    public async Task ARepeatedStopSaysSo() {
        var user = await StartTrace();

        Threshold(user, TrackerThreshold.PlayerExit);
        new Player(this, user, TraceEpisode(1420), null, "web").Start("17 05:00:00", 0).PlayTo("17 05:23:00", 1380).Stop("17 05:23:01").Stop("17 05:23:01.030");
        await _runner.Drain();

        Assert.That(StopLines(), Has.Length.EqualTo(2));
        Assert.That(StopLines()[0], Does.Contain("it counted").And.Contain("by Jellyfin session"));
        Assert.That(StopLines()[1], Does.Contain("it repeats a stop that counted"));
        Assert.That(WatchId(StopLines()[1]), Is.EqualTo(WatchId(StopLines()[0])));
    }

    [Test]
    public async Task AStopAfterThePercentageSaysItWasAlreadyCounted() {
        var user = await StartTrace();

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:19:30", 1170).Stop("17 05:19:31", completed: false);
        await _runner.Drain();

        Assert.That(StopLines().Single(), Does.Contain("it was already counted during playback"));
    }

    [Test]
    public async Task AStopWithNoEarlierReportDoesNotInventOne() {
        var user = await StartTrace();

        new Player(this, user, TraceEpisode(1420), null, "web").At("17 05:00:00", 1300).Stop("17 05:00:01");
        await _runner.Drain();

        Assert.That(StopLines().Single(), Does.Contain("stopped at 1300 s, last reported at (null) s").And.Contain("0 progress reports judged by StopPosition"));
    }

    [Test]
    public async Task APlayerWithNoSessionAtAllSaysNothingIsMeasured() {
        var user = await StartTrace();

        for (int report = 0; report < 5; report++)
            _sessions.Raise(s => s.PlaybackProgress += null, new PlaybackProgressEventArgs { Users = [user], Item = TraceEpisode(1420), PlaybackPositionTicks = 100 * Second });

        Assert.That(ProgressLines(), Is.Not.Empty);
        Assert.That(ProgressLines(), Is.All.Contains("it is not measured, because the client sent no session"));
    }

    [Test]
    public async Task ReportsWithoutAPositionDoNotFloodTheLog() {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        var player = new Player(this, user, episode, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:00:30", 30);
        int before = ProgressLines().Length;

        for (int second = 31; second < 59; second++) {
            _sessions.Raise(s => s.PlaybackProgress += null, new PlaybackProgressEventArgs { Users = [user], Item = episode, DeviceId = "device", PlaySessionId = "play" });
            player.Report($"17 05:00:{second}", second);
        }

        Assert.That(ProgressLines(), Has.Length.EqualTo(before));
    }

    [Test]
    public async Task EveryUserOnAPlayerGetsTheirOwnReason() {
        var early = await StartTrace();
        var late = NewUser("late");
        _harness.Configuration.UserConfig = [.. _harness.Configuration.UserConfig!, new UserConfig { UserId = late.Id, LibraryToCheck = [], UserApiAuth = [] }];
        var episode = TraceEpisode(1420);

        Report("shared", episode, 0, true, early, late);
        Report("shared", episode, 10, false, early, late);

        Assert.That(ProgressLines(), Has.Length.EqualTo(2));
        Assert.That(ProgressLines().Select(WatchId).Distinct().Count(), Is.EqualTo(2));
        Assert.That(ProgressLines(), Has.One.Contains($"for user {early.Id}").And.One.Contains($"for user {late.Id}"));
        Assert.That(ProgressLines(), Has.One.Contains("target 80%, the user's choice").And.One.Contains("target player exit, the admin's default"));
    }

    [Test]
    public async Task NoSessionOrDeviceIdentifierIsLogged() {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);

        new Player(this, user, episode, "play-token", "jellyfin-session").Start("17 05:00:00", 0).PlayTo("17 05:23:00", 1380).Stop("17 05:23:01").Stop("17 05:23:02");
        new Player(this, user, episode, null, "jellyfin-session").Start("17 06:00:00", 0).PlayTo("17 06:23:00", 1380).Stop("17 06:23:01");
        await _runner.Drain();

        string[] secrets = ["play-token", "jellyfin-session"];
        IEnumerable<string> written = _logs.Entries.SelectMany(entry => entry.Properties.Values.Select(value => value?.ToString() ?? "").Append(entry.Message));
        Assert.That(written.Where(text => secrets.Any(secret => text.Contains(secret, StringComparison.OrdinalIgnoreCase))), Is.Empty);
    }
}
