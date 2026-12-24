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
    private string[] ProgressLines() => _logs.At(LogLevel.Debug).Where(line => Regex.IsMatch(line, "^\"[^\"]+\" at ")).ToArray();

    private string[] StopLines() => _logs.At(LogLevel.Debug).Where(line => line.Contains("\" stopped at ", StringComparison.Ordinal)).ToArray();

    /// <summary>The labels of the lines whose text contains <paramref name="text"/>: which watch each belongs to.</summary>
    private string?[] Labels(string text) => _logs.Entries.Where(entry => entry.Message.Contains(text, StringComparison.Ordinal))
        .Select(entry => entry.Scope.GetValueOrDefault("LogLabel")?.ToString()).ToArray();

    /// <summary>The full ID of the first watch that started.</summary>
    private Guid StartedWatch() => (Guid)_logs.Entries.First(entry => entry.Message.Contains("\" started at ", StringComparison.Ordinal)).Properties["WatchId"]!;

    [Test]
    public async Task AWatchLogsOneLineAMinuteAndOneWhenItPassesThePercentage() {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:10:00", 600);

        Assert.That(ProgressLines(), Has.Length.EqualTo(10), "the first report, at 10 s, and one a minute after it");

        player.PlayTo("17 05:20:00", 1200);

        Assert.That(ProgressLines(), Has.Length.EqualTo(21), "nine more minutes, the change at 1140 s, and a minute after that");
        Assert.That(ProgressLines().Where(line => line.Contains("target reached", StringComparison.Ordinal)),
            Is.EqualTo(new[] { "\"Episode 5\" at 19:00, credited 19:00 of 18:56 needed, target reached" }));
    }

    /// <summary>The full ID is written once; every later line carries its start, the counted line too.</summary>
    [Test]
    public async Task EveryLineOfAWatchCarriesItsShortId() {
        var user = await StartTrace();
        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:20:00", 1200).Stop("17 05:20:01", completed: false);
        await _runner.Drain();

        Assert.That(_logs.At(LogLevel.Debug), Has.One.EqualTo($"\"Episode 5\" started at 0:00, counts at 80% (ID {StartedWatch()}, user {user.Id})"));
        Assert.That(_logs.At(LogLevel.Debug), Has.One.EqualTo("\"Episode 5\" counted at 19:00"));
        Assert.That(Labels("\"Episode 5\"").Distinct(), Is.EqualTo(new[] { $"Playback {StartedWatch().ToString()[..8]}" }));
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

        Assert.That(StopLines(), Is.EqualTo(new[] {
            """
            "Episode 5" stopped at 5:00, not counted yet
            {
              "credited": "5:00 of 18:56 needed",
              "played": "5:00",
              "restored": "0:00",
              "skipped": {
                "recognised": "0:00",
                "other": "0:00",
                "allowed": "4:44"
              },
              "target": "80%, user's choice",
              "seekProtection": "Balanced",
              "reports": 30,
              "matchedBy": "play session"
            }
            """
        }));
    }

    [Test]
    public async Task AnUnfinishedStopOnPlayerExitSaysWhatIsMissing() {
        var user = await StartTrace();
        Threshold(user, TrackerThreshold.PlayerExit);

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:22:00", 1320).Stop("17 05:22:05", completed: false);

        Assert.That(StopLines().Single(), Does.Contain("not finished for Jellyfin").And.Contain("\"judgedBy\": \"NotPlayedToCompletion\"")
            .And.Contain("\"target\": \"stop, user's choice\""));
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

        Assert.That(StopLines().Single(), Does.StartWith("\"Episode 10\" stopped at 21:40, not counted yet").And.Contain("\"credited\": \"16:40 of 20:32 needed\"")
            .And.Contain("\"played\": \"10:32\"").And.Contain("\"restored\": \"1:00\"").And.Contain("\"other\": \"10:07\"").And.Contain("\"allowed\": \"5:08\""));
    }

    [Test]
    public async Task ARepeatedStopSaysSo() {
        var user = await StartTrace();

        Threshold(user, TrackerThreshold.PlayerExit);
        new Player(this, user, TraceEpisode(1420), null, "web").Start("17 05:00:00", 0).PlayTo("17 05:23:00", 1380).Stop("17 05:23:01").Stop("17 05:23:01.030");
        await _runner.Drain();

        Assert.That(StopLines(), Has.Length.EqualTo(2));
        Assert.That(StopLines()[0], Does.StartWith("\"Episode 5\" stopped at 23:00, counted\n").And.Contain("\"matchedBy\": \"Jellyfin session\""));
        Assert.That(StopLines()[1], Does.Contain("repeating a stop that counted"));
        Assert.That(Labels("\" stopped at ").Distinct().Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task AStopAfterThePercentageSaysItWasAlreadyCounted() {
        var user = await StartTrace();

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:19:30", 1170).Stop("17 05:19:31", completed: false);
        await _runner.Drain();

        Assert.That(StopLines().Single(), Does.StartWith("\"Episode 5\" stopped at 19:30, already counted\n"));
    }

    [Test]
    public async Task AStopWithNoEarlierReportDoesNotInventOne() {
        var user = await StartTrace();

        new Player(this, user, TraceEpisode(1420), null, "web").At("17 05:00:00", 1300).Stop("17 05:00:01");
        await _runner.Drain();

        Assert.That(StopLines().Single(), Does.Contain("stopped at 21:40").And.Contain("\"lastReport\": \"an unknown position\"")
            .And.Contain("\"reports\": 0").And.Contain("\"judgedBy\": \"StopPosition\""));
    }

    [Test]
    public async Task APlayerWithNoSessionAtAllSaysNothingIsMeasured() {
        var user = await StartTrace();

        for (int report = 0; report < 5; report++)
            _sessions.Raise(s => s.PlaybackProgress += null, new PlaybackProgressEventArgs { Users = [user], Item = TraceEpisode(1420), PlaybackPositionTicks = 100 * Second });

        Assert.That(ProgressLines(), Is.Not.Empty);
        Assert.That(ProgressLines(), Is.All.Contains("not measured: player sent no session"));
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
        Assert.That(Labels("\"Episode 5\" at ").Distinct().Count(), Is.EqualTo(2));
        string[] starts = _logs.At(LogLevel.Debug).Where(line => line.Contains("\" started at ", StringComparison.Ordinal)).ToArray();
        Assert.That(starts, Has.One.Contains("counts at 80%").And.One.Contains("counts at stop (admin default)"));
        Assert.That(starts, Has.One.Contains($"user {early.Id})").And.One.Contains($"user {late.Id})"));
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
