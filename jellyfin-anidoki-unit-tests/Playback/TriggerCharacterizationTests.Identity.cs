using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Storage;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>One watch updates trackers once, whatever the player does to its session, and a new watch still counts (H8.2, D14, D15).</summary>
public partial class TriggerCharacterizationTests {
    /// <summary>Jellyfin stops a silent player itself, and that stop never carries the play session the client used.</summary>
    [Test]
    public async Task JellyfinsOwnIdleStopBelongsToTheWatchItEnds([Values(TrackerThreshold.PlayerExit, 80)] int percent) {
        var user = await StartTrace();
        Threshold(user, percent);

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:22:00", 1320).Report("17 05:22:01", 1321, true)
            .Stop("17 05:22:02").Report("17 05:22:30", 1321, true).Under(null).Stop("17 05:30:00").Stop("17 06:30:00");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        Assert.That(Rejections(), Is.Zero);
    }

    [Test]
    public async Task ARealReplayOnTheSameJellyfinSessionCountsAgain([Values(TrackerThreshold.PlayerExit, 80)] int percent) {
        var user = await StartTrace();
        Threshold(user, percent);
        var player = new Player(this, user, TraceEpisode(1420), null, "web").Start("17 05:00:00", 0).PlayTo("17 05:23:00", 1380).Stop("17 05:23:01");

        player.Start("17 05:23:05", 0).PlayTo("17 05:46:05", 1380).Stop("17 05:46:06");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(2));
    }

    /// <summary>Jellyfin raises starts and stops on separate threads, so the old stop can arrive after the new start.</summary>
    [Test]
    public async Task ALateStopEndsTheOldWatchNotTheReplay() {
        var user = await StartTrace();
        Threshold(user, TrackerThreshold.PlayerExit);
        var episode = TraceEpisode(1420);
        var old = new Player(this, user, episode, null, "web").Start("17 05:00:00", 0).PlayTo("17 05:23:00", 1380);
        var replay = new Player(this, user, episode, null, "web").Start("17 05:23:01.000", 0);

        old.Stop("17 05:23:01.020");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1), "the first watch");

        replay.PlayTo("17 05:46:01.020", 1380).Stop("17 05:46:02");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(2), "the replay was still being measured");
    }

    [Test]
    public async Task ALateStopLeavesTheNextEpisodeAlone() {
        var user = await StartTrace();
        Threshold(user, TrackerThreshold.PlayerExit);
        var first = new Player(this, user, TraceEpisode(1420, 5), null, "web").Start("17 05:00:00", 0).PlayTo("17 05:23:00", 1380);
        var next = new Player(this, user, TraceEpisode(1420, 6), null, "web").Start("17 05:23:01", 0);

        first.Stop("17 05:23:01.020").Stop("17 05:23:01.040");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1));

        next.PlayTo("17 05:46:01", 1380).Stop("17 05:46:02");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(2));
    }

    /// <summary>A client gets a new play session when it changes the stream, without stopping or starting.</summary>
    [Test]
    public async Task AWatchWhosePlaySessionChangesKeepsItsCredit([Values(TrackerThreshold.PlayerExit, 80)] int percent) {
        var user = await StartTrace();
        Threshold(user, percent);

        new Player(this, user, TraceEpisode(1420), "direct", "phone").Start("17 05:00:00", 0).PlayTo("17 05:11:40", 700)
            .Under("transcode").PlayTo("17 05:23:00", 1380).Stop("17 05:23:01").Under("direct").Stop("17 05:23:01.030");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        Assert.That(Rejections(), Is.Zero);
    }

    [Test]
    public async Task AnUnfinishedWatchGoesOnAfterItsStop([Values] bool startsAgain) {
        var user = await StartTrace();
        Threshold(user, TrackerThreshold.PlayerExit);
        var episode = TraceEpisode(1420);
        var player = new Player(this, user, episode, null, "web").Start("17 05:00:00", 0).PlayTo("17 05:10:00", 600).Report("17 05:10:01", 600, true)
            .Stop("17 05:15:00", completed: false);
        Saved(user, episode, 600);

        if (startsAgain)
            player.Start("17 05:16:00", 600);
        else
            player.Report("17 05:16:00", 600);
        player.PlayTo("17 05:29:00", 1380).Stop("17 05:29:01");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>The abandoned tab of 19 December: left paused, while the episode is finished on another device.</summary>
    [Test]
    public async Task FinishingElsewhereClosesAPausedTab([Values(618, 1300)] int pausedAt) {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        var tab = new Player(this, user, episode, null, "web").Start("19 01:45:00", 0).PlayTo("19 02:10:00", Math.Min(pausedAt, 1100))
            .Report("19 02:10:01", Math.Min(pausedAt, 1100), true);
        for (int hour = 3; hour < 24; hour++)
            tab.Report($"19 {hour:00}:00:00", Math.Min(pausedAt, 1100), true);

        new Player(this, user, episode, "tablet play", "tablet").Start("20 02:00:00", 0).PlayTo("20 02:23:00", 1380).Stop("20 02:23:01");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1));

        tab.Report("20 02:30:00", pausedAt, true).Stop("20 02:38:37").Report("20 03:00:00", pausedAt, true).Stop("20 03:30:00").PlayTo("20 04:00:00", 1415).Stop("20 04:00:01");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1));
        Assert.That(Rejections(), Is.Zero);
    }

    /// <summary>Counted at 80% on one device and picked up on another for its last minutes: that is not a second watch.</summary>
    [Test]
    public async Task TheRestOfACountedWatchOnAnotherDeviceDoesNotCountAgain() {
        var user = await StartTrace();
        var episode = TraceEpisode(1420);
        new Player(this, user, episode, "phone play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:19:20", 1160).Stop("17 05:19:21", completed: false);
        Saved(user, episode, 1160);
        // Hours pass, so the watch leaves memory and is read back from the database, which it reached long before.
        await _checkpoints.Flush();

        new Player(this, user, episode, "tv play", "tv").Start("17 21:00:00", 1160).PlayTo("17 21:04:00", 1400).Stop("17 21:04:01");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
    }

    [Test]
    public async Task UnplayingLetsTheNextWatchCountButNotTheOldPausedTab([Values(TrackerThreshold.PlayerExit, 80)] int percent) {
        var user = await StartTrace();
        Threshold(user, percent);
        var episode = TraceEpisode(1420);
        var player = new Player(this, user, episode, null, "web").Start("17 05:00:00", 0).PlayTo("17 05:21:40", 1300).Report("17 05:21:41", 1300, true);
        if (percent == TrackerThreshold.PlayerExit)
            player.Stop("17 05:27:00");
        await _runner.Drain();
        _second = ToggleHost();
        await _second.StartAsync(CancellationToken.None);

        Toggle(user.Id, episode, false);
        player.Report("17 06:00:00", 1300, true).Stop("17 06:30:00");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1), "the old tab");

        player.Start("17 07:00:00", 0).PlayTo("17 07:23:00", 1380).Stop("17 07:23:01");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(2), "a real watch");
    }

    /// <summary>After a server restart AniDōki knows nothing of the tab, and paused reports at one position show no viewing.</summary>
    [Test]
    public async Task PausedReportsAloneNeverCount([Values(TrackerThreshold.PlayerExit, 80)] int percent, [Values(1, 3)] int reports) {
        var user = await StartTrace();
        Threshold(user, percent);
        var episode = TraceEpisode(1420);
        Saved(user, episode, 1300);
        var tab = new Player(this, user, episode, null, "web");

        for (int report = 0; report < reports; report++)
            tab.Report($"17 05:0{report}:00", 1300, true);
        tab.Stop("17 05:10:00").Report("17 05:20:00", 1300, true).Stop("17 05:30:00");
        await _runner.Drain();

        Assert.That(Operations(user), Is.Zero);
        Assert.That(Rejections(), Is.EqualTo(1), "an unchanged player is rejected once, not at every idle stop");
    }

    [Test]
    public async Task AClientThatOnlySendsStopsCountsEachWatchOnce() {
        var user = await StartTrace();
        var player = new Player(this, user, TraceEpisode(1420), null, "external").At("17 05:00:00", 1400);

        player.Stop("17 05:00:00").Stop("17 05:00:00.030").Stop("18 05:00:00");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(2), "one a day");
    }

    [Test]
    public async Task TwoDevicesPlayingAtOnceAreMeasuredApart() {
        var user = await StartTrace();
        Threshold(user, TrackerThreshold.PlayerExit);
        var episode = TraceEpisode(1420);
        var skipper = new Player(this, user, episode, null, "phone").Start("17 05:00:00", 0);
        var viewer = new Player(this, user, episode, null, "tv").Start("17 05:00:01", 0);
        for (int minute = 1; minute <= 22; minute++) {
            viewer.PlayTo($"17 05:{minute:00}:01", minute * 60);
            skipper.Report($"17 05:{minute:00}:02", 60);
        }

        skipper.Report("17 05:22:03", 1390).Stop("17 05:22:04");
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero, "the skipper borrows nothing from the viewer");

        viewer.Stop("17 05:22:05");
        await _runner.Drain();
        Assert.That(Operations(user), Is.EqualTo(1));
    }

    /// <summary>With storage down at the percentage, nothing was recorded, so the stop still gets its chance.</summary>
    [Test]
    public async Task AnUpdateThatCouldNotStartIsNotMarkedRecorded() {
        string file = Path.Combine(_directory, "not-a-directory");
        File.WriteAllText(file, "fixture");
        _ledger = Ledger(file, _clock);
        var database = new AniDokiDatabase(Path.Combine(file, "anidoki.db"));
        using var broken = new OperationRunner(new OperationStore(database, TimeProvider.System), _logs.For<OperationRunner>());
        var user = NewUser();
        Configure(user.Id);
        Threshold(user, 80);
        _loggerFactory = new PlaybackLogs(_logs);
        await StartPlayback(broken);

        new Player(this, user, TraceEpisode(1420), "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:23:00", 1380).Stop("17 05:23:01");

        Assert.That(_logs.At(LogLevel.Warning).Count(line => line.StartsWith("Could not save that \"Episode 5\" counted", StringComparison.Ordinal)), Is.EqualTo(1), "said once, though later reports and the stop tried again");
        Assert.That(_logs.At(LogLevel.Debug).Count(line => line.StartsWith("Could not save that \"Episode 5\" counted on try", StringComparison.Ordinal)), Is.GreaterThanOrEqualTo(1));
    }
}
