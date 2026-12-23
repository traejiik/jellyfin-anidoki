using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Characterization;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>A watch update cut off by a restart is enqueued once more at startup, and re-running it writes nothing twice.</summary>
[TestFixture, NonParallelizable]
public class CompletionRequeueTests {
    private string _directory = null!;
    private SyncHarness _harness = null!;
    private OperationStore _store = null!;
    private OperationRunner _runner = null!;
    private CompletionLedger _ledger = null!;
    private Episode _episode = null!;
    private readonly Guid _user = Guid.NewGuid();

    [SetUp]
    public void SetUp() {
        _directory = NewDirectory();
        _harness = new SyncHarness();
        (_store, _runner) = Create(_directory);
        _ledger = Ledger(_directory);
        _harness.ConfigureUser(_user, planToWatchOnly: false, rewatchCompleted: false, ApiName.AniList);
        // The interrupted run already wrote episode 5 before Jellyfin stopped.
        _harness.Tracker(ApiName.AniList).Add(SyncHarness.Entry(SyncHarness.EntryId, "Fixture Show", 12,
            new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 5 }));
        _episode = _harness.Library.Episode("Fixture Show", 1, 5, new Dictionary<string, string> { ["AniList"] = SyncHarness.EntryId.ToString() });
        _harness.Library.Library.Setup(manager => manager.GetItemById(_episode.Id)).Returns(_episode);
    }

    [TearDown]
    public async Task TearDown() {
        try {
            await _runner.Drain().WaitAsync(TimeSpan.FromSeconds(10));
        } catch (TimeoutException) {
        }
        _runner.Dispose();
        _harness.Dispose();
        Directory.Delete(_directory, true);
    }

    private CompletionRequeue Requeue() => new(_ledger, _runner, Replay(_harness), _harness.Library.Library.Object, NullLoggerFactory.Instance);

    /// <summary>The replay the requeue and the retry worker share, against the harness's fake trackers.</summary>
    internal static TriggerReplay Replay(SyncHarness harness) => new(NullLoggerFactory.Instance, harness.Http, harness.Library.Library.Object,
        new Mock<IServerApplicationHost>().Object, new HttpContextAccessor(), IdServices.Arm(harness.Http, harness.Configuration),
        IdServices.AnimeList(harness.Http, configuration: harness.Configuration), new MemoryCache(new MemoryCacheOptions())) {
        ClientOverride = (provider, _) => harness.Tracker(provider)
    };

    /// <summary>Leaves a recorded completion whose Playback operation was running when Jellyfin stopped, then starts again.</summary>
    private async Task<Guid> RestartDuringAPlaybackUpdate(BaseItem item) {
        Guid interrupted = Guid.NewGuid();
        _store.Create(interrupted, _user, OperationKind.Playback, OperationSources.Describe(item));
        _store.MarkRunning(interrupted);
        Assert.That(_ledger.TryRecord(_user, item.Id, "session-1", CompletionTrigger.Stop, interrupted), Is.True);
        await _runner.StartAsync(CancellationToken.None);
        await _runner.StopAsync(CancellationToken.None);
        _runner.Dispose();
        (_store, _runner) = Create(_directory);
        return interrupted;
    }

    [Test]
    public async Task AnInterruptedPlaybackUpdateRunsOnceMoreAndWritesNothingTwice() {
        Guid interrupted = await RestartDuringAPlaybackUpdate(_episode);
        int writes = _harness.Tracker(ApiName.AniList).Writes.Count;

        await Requeue().StartAsync(CancellationToken.None);
        await WaitUntil(() => _store.ReadForUser(_user).Count(view => OperationStates.IsFinished(view.State)) == 2);
        await _runner.Drain();

        var operations = _store.ReadForUser(_user);
        Assert.That(operations.Single(view => view.OperationId == interrupted).State, Is.EqualTo(OperationState.Interrupted));
        var requeued = operations.Single(view => view.OperationId != interrupted);
        Assert.That(requeued.Kind, Is.EqualTo(OperationKind.Playback));
        Assert.That(requeued.State, Is.EqualTo(OperationState.NoChange));
        Assert.That(requeued.Counts, Is.EqualTo(new Dictionary<string, int> { ["NoChange"] = 1 }));
        Assert.That(_harness.Tracker(ApiName.AniList).Writes, Has.Count.EqualTo(writes));
        Assert.That(_ledger.Interrupted(), Is.Empty);
    }

    /// <summary>A replay can be cut off too. It gets another chance, but an update that stops the server every time does not get one for ever.</summary>
    [Test]
    public async Task AnUpdateThatKeepsBeingCutOffIsRequeuedThreeTimes() {
        await RestartDuringAPlaybackUpdate(_episode);

        for (int restart = 1; restart <= 5; restart++) {
            await Requeue().StartAsync(CancellationToken.None);
            await _runner.Drain();
            Assert.That(_store.ReadForUser(_user), Has.Count.EqualTo(1 + Math.Min(restart, CompletionLedger.MaxReplays)));
            Run(_directory, "UPDATE operations SET state = 'Interrupted'");
        }
        Assert.That(_ledger.Interrupted(), Is.Empty);
    }

    [Test]
    public async Task AnUpdateThatCouldNotBeRequeuedWaitsForTheNextStart() {
        await RestartDuringAPlaybackUpdate(_episode);
        Refuse(_directory, "operations");

        await Requeue().StartAsync(CancellationToken.None);
        Assert.That(_ledger.Interrupted(), Has.Count.EqualTo(1));

        Accept(_directory, "operations");
        await Requeue().StartAsync(CancellationToken.None);
        await _runner.Drain();
        Assert.That(_store.ReadForUser(_user), Has.Count.EqualTo(2));
        Assert.That(_ledger.Interrupted(), Is.Empty);
    }

    /// <summary>AniList was done and Kitsu was not when Jellyfin stopped. The user has undone AniList since, which has to stay.</summary>
    [Test]
    public async Task OnlyTheTrackersThatWereLeftAreAskedAgain() {
        _harness.ConfigureUser(_user, planToWatchOnly: false, rewatchCompleted: false, ApiName.AniList, ApiName.Kitsu, ApiName.Shikimori);
        _harness.SeedAll(SyncHarness.Entry(SyncHarness.EntryId, "Fixture Show", 12, new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 4 }));
        Guid interrupted = await RestartDuringAPlaybackUpdate(_episode);
        _store.NoteTracker(interrupted, ApiName.AniList, false);
        _store.NoteTracker(interrupted, ApiName.AniList, true);
        _store.NoteTracker(interrupted, ApiName.Kitsu, false);

        await Requeue().StartAsync(CancellationToken.None);
        await _runner.Drain();

        Assert.That(_harness.Tracker(ApiName.AniList).Reads, Is.Empty);
        Assert.That(_harness.Tracker(ApiName.AniList).Writes, Is.Empty);
        Assert.That(_harness.Tracker(ApiName.Kitsu).Writes.Single().Progress, Is.EqualTo(5));
        Assert.That(_harness.Tracker(ApiName.Shikimori).Writes.Single().Progress, Is.EqualTo(5));
    }

    /// <summary>A real run notes how far it got, so the test above starts from what the update itself leaves behind.</summary>
    [Test]
    public async Task ARunNotesWhichTrackersAreDone() {
        _harness.ConfigureUser(_user, planToWatchOnly: false, rewatchCompleted: false, ApiName.AniList, ApiName.Kitsu, ApiName.Mal);
        _harness.SeedAll(SyncHarness.Entry(SyncHarness.EntryId, "Fixture Show", 12, new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 4 }));
        _harness.Tracker(ApiName.Kitsu).FailingWrites.Add(1);
        await RestartDuringAPlaybackUpdate(_episode);

        await Requeue().StartAsync(CancellationToken.None);
        await _runner.Drain();
        Run(_directory, "UPDATE operations SET state = 'Interrupted'");
        var earlier = _ledger.Earlier(_ledger.Interrupted().Single());

        Assert.That(earlier.Finished, Is.EquivalentTo(new[] { ApiName.AniList, ApiName.Mal }));
        Assert.That(earlier.Unfinished.Keys, Is.EqualTo(new[] { ApiName.Kitsu }), "an unconfirmed update may or may not have arrived");
        Assert.That(earlier.Unfinished[ApiName.Kitsu].PlannedAgainst.Single().List!.Progress, Is.EqualTo(4));
    }

    public enum Finale { Episode, Film }

    private BaseItem Seed(Finale kind, MyListStatus status) {
        BaseItem item = kind == Finale.Film ? _harness.Library.Movie("Fixture Movie") : _harness.Library.Episode("Fixture Show", 1, 12);
        _harness.Library.Library.Setup(manager => manager.GetItemById(item.Id)).Returns(item);
        _harness.SeedAll(SyncHarness.Entry(SyncHarness.EntryId, kind == Finale.Film ? "Fixture Movie" : "Fixture Show", kind == Finale.Film ? 1 : 12, status));
        return item;
    }

    private static MyListStatus Completed(Finale kind, int rewatches) =>
        new() { Status = Status.Completed, NumEpisodesWatched = kind == Finale.Film ? 1 : 12, RewatchCount = rewatches };

    /// <summary>
    /// The first watch's update arrived and Jellyfin stopped before it knew. The entry now looks like one that was completed before,
    /// so running the update again must not count a rewatch.
    /// </summary>
    [Test]
    public async Task AFinaleThatMayAlreadyBeWrittenIsNotCountedAsARewatch([Values] Finale kind, [Values(ApiName.AniList, ApiName.Mal, ApiName.Kitsu)] ApiName provider) {
        _harness.ConfigureUser(_user, planToWatchOnly: false, rewatchCompleted: true, provider);
        BaseItem item = Seed(kind, Completed(kind, 0));
        Guid interrupted = await RestartDuringAPlaybackUpdate(item);
        _store.NoteTracker(interrupted, provider, false);

        await Requeue().StartAsync(CancellationToken.None);
        await _runner.Drain();

        Assert.That(_harness.Tracker(provider).Writes, Is.Empty);
        var requeued = _store.ReadForUser(_user).Single(view => view.OperationId != interrupted);
        Assert.That(requeued.State, Is.EqualTo(OperationState.Skipped));
        Assert.That(_store.ReadActions(requeued.OperationId).Single().Step, Is.EqualTo("rewatch-unclear"), "the history says why, so the user can look");
    }

    /// <summary>Jellyfin stopped before the tracker's turn came, so this is a rewatch like any other.</summary>
    [Test]
    public async Task ARewatchThatNeverReachedTheTrackerIsCounted([Values] Finale kind) {
        _harness.ConfigureUser(_user, planToWatchOnly: false, rewatchCompleted: true, ApiName.AniList);
        await RestartDuringAPlaybackUpdate(Seed(kind, Completed(kind, 1)));

        await Requeue().StartAsync(CancellationToken.None);
        await _runner.Drain();

        Assert.That(_harness.Tracker(ApiName.AniList).Writes.Single().RewatchCount, Is.EqualTo(2));
    }

    private Guid StoreWatch(BaseItem item, DateTimeOffset played) {
        Guid watch = Guid.NewGuid();
        new WatchCheckpointStore(new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"))).Apply([new CheckpointChange.Save(
            new WatchCheckpoint(watch, _user, item.Id, "player", "source", null, 0, WatchCoverage.Empty, played, CheckpointState.Finished, 1))]);
        return watch;
    }

    [Test]
    public async Task AWatchThatCountedButWasNeverRecordedIsUpdatedOnceAtTheNextStart() {
        _harness.SeedAll(SyncHarness.Entry(SyncHarness.EntryId, "Fixture Show", 12, new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 4 }));
        StoreWatch(_episode, DateTimeOffset.UtcNow.AddHours(-1));

        await Requeue().StartAsync(CancellationToken.None);
        await Requeue().StartAsync(CancellationToken.None);
        await _runner.Drain();

        Assert.That(_store.ReadForUser(_user).Single().State, Is.EqualTo(OperationState.Succeeded));
        Assert.That(_harness.Tracker(ApiName.AniList).Writes.Single().Progress, Is.EqualTo(5));
        Assert.That(_ledger.Unrecorded(), Is.Empty);
    }

    [Test]
    public async Task AnUnrecordedWatchOfAnItemThatIsGoneIsClosed() {
        StoreWatch(_harness.Library.Episode("Fixture Show", 1, 6), DateTimeOffset.UtcNow);

        await Requeue().StartAsync(CancellationToken.None);

        Assert.That(_store.ReadForUser(_user), Is.Empty);
        Assert.That(_ledger.Unrecorded(), Is.Empty);
    }

    [Test]
    public async Task AnUpdateForAnItemThatIsGoneIsNotRequeued() {
        var gone = _harness.Library.Episode("Fixture Show", 1, 6);
        await RestartDuringAPlaybackUpdate(gone);

        await Requeue().StartAsync(CancellationToken.None);
        await _runner.Drain();

        Assert.That(_store.ReadForUser(_user), Has.Count.EqualTo(1));
        Assert.That(_ledger.Interrupted(), Is.Empty);
    }
}
