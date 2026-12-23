using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>A watch that counts while the database refuses it is not lost: it is tried again, and still updates the trackers once.</summary>
public partial class TriggerCharacterizationTests {
    private int Lines(LogLevel level, string start) => _logs.At(level).Count(line => line.StartsWith(start, StringComparison.Ordinal));

    /// <summary>Plays past 80% while the database refuses new rows in <paramref name="table"/>.</summary>
    private async Task<(User User, BaseItem Item, Player Player)> CountWhileRefused(string table = "operations", TraceItem kind = TraceItem.MidSeason) {
        var user = await StartTrace(TraceProviders);
        var item = Seed(kind, 1420);
        _harness.Library.Library.Setup(library => library.GetItemById(item.Id)).Returns(item);
        Refuse(_directory, table);
        var player = new Player(this, user, item, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:19:00", 1140);
        Assert.That(Operations(user), Is.Zero);
        Assert.That(Lines(LogLevel.Warning, "Playback update for"), Is.EqualTo(1));
        return (user, item, player);
    }

    private async Task Settled() {
        await WaitUntil(() => Lines(LogLevel.Information, "Recorded the watch of") > 0);
        await _runner.Drain();
    }

    [TestCase("operations")]
    [TestCase("watch_completions")]
    public async Task AWatchTheDatabaseRefusedIsRecordedByALaterReport(string table) {
        var (user, _, player) = await CountWhileRefused(table);
        Accept(_directory, table);

        player.Report("17 05:19:05", 1145);
        await ((PlaybackListener)_host!).Settled();
        await _runner.Drain();
        Assert.That(Operations(user), Is.Zero, "the wait after the first refusal is 10 s");

        player.Report("17 05:19:11", 1151);
        await Settled();
        player.PlayTo("17 05:23:30", 1410).Stop("17 05:23:31").Stop("17 05:23:32");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        Assert.That(_harness.Tracker(ApiName.AniList).Writes.Single().Progress, Is.EqualTo(4));
    }

    [Test]
    public async Task TheStopRecordsAWatchTheDatabaseRefused([Values] TraceItem kind) {
        var (user, _, player) = await CountWhileRefused(kind: kind);
        Accept(_directory, "operations");

        player.Stop("17 05:19:02").Stop("17 05:19:03").Stop("17 07:00:00");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        AssertFalseRewatches(0);
    }

    /// <summary>The stop was refused too, and the user went on to the next episode.</summary>
    [Test]
    public async Task TheNextEpisodeRecordsTheOneTheDatabaseRefused() {
        var (user, item, player) = await CountWhileRefused();
        player.Stop("17 05:19:02");
        Accept(_directory, "operations");

        new Player(this, user, TraceEpisode(1420, 5), "next", "phone").Start("17 05:19:40", 0);
        await Settled();

        Assert.That(Operations(user), Is.EqualTo(1));
        Assert.That(Triggers(user.Id, item), Is.EqualTo(new[] { CompletionTrigger.Threshold }));
    }

    [Test]
    public async Task AWatchMarkedUnwatchedWhileItWaitedIsDropped() {
        var (user, item, player) = await CountWhileRefused();
        _watches.ForgetUnfinished(user.Id, item.Id);
        Accept(_directory, "operations");

        player.Report("17 05:19:30", 1170).Report("17 05:20:30", 1230).Stop("17 05:20:31");
        await _host!.StopAsync(CancellationToken.None);
        await _runner.Drain();

        Assert.That(Operations(user), Is.Zero);
    }

    /// <summary>It is tried ten times at most, and the log says so at the start and at the end only.</summary>
    [Test]
    public async Task AWatchTheDatabaseKeepsRefusingIsGivenUpWithAReason() {
        var (user, _, player) = await CountWhileRefused();

        for (int minute = 20; minute < 60; minute++)
            player.Stop($"17 05:{minute}:00");
        await _host!.StopAsync(CancellationToken.None);

        Assert.That(Lines(LogLevel.Warning, "Gave up starting the playback update"), Is.GreaterThan(0));
        Assert.That(Lines(LogLevel.Debug, "Could not start the playback update for"), Is.GreaterThanOrEqualTo(PlaybackListener.MaxRefusals - 2));
        Assert.That(Operations(user), Is.Zero);
    }

    /// <summary>Nothing played after the refusal, so only the stored watch knows of it. The old player is still open afterwards.</summary>
    [Test]
    public async Task ARestartRecordsAWatchTheDatabaseRefused([Values] TraceItem kind) {
        var (user, item, player) = await CountWhileRefused(kind: kind);
        player.Report("17 05:19:01", 1140, true);
        await _host!.StopAsync(CancellationToken.None);
        Accept(_directory, "operations");

        await new CompletionRequeue(_ledger, _runner, CompletionRequeueTests.Replay(_harness), _harness.Library.Library.Object, NullLoggerFactory.Instance).StartAsync(CancellationToken.None);
        await Restart();
        player.Under("another play session").Report("17 09:00:00", 1140, true).PlayTo("17 09:04:00", 1380).Stop("17 09:04:01");
        await _runner.Drain();

        Assert.That(Operations(user), Is.EqualTo(1));
        AssertFalseRewatches(0);
    }
}
