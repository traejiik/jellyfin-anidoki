using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Characterization;
using jellyfin_anidoki_unit_tests.Operations;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Kitsu;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>
/// D6 end to end: a playback update that one tracker failed is retried later for that tracker alone, re-planned from the
/// tracker's current state, and the retry survives a restart.
/// </summary>
[TestFixture, NonParallelizable]
public class RetryWorkerTests {
    private static readonly DateTimeOffset Start = new(2026, 11, 22, 20, 0, 0, TimeSpan.Zero);
    private string _directory = null!;
    private SyncHarness _harness = null!;
    private MutableTime _clock = null!;
    private OperationStore _store = null!;
    private RetryQueue _retries = null!;
    private OperationRunner _runner = null!;
    private TriggerReplay _replay = null!;
    private Episode _episode = null!;
    private readonly Guid _user = Guid.NewGuid();

    [SetUp]
    public void SetUp() {
        _directory = NewDirectory();
        _clock = new MutableTime(Start);
        _harness = new SyncHarness();
        _harness.ConfigureUser(_user, planToWatchOnly: false, rewatchCompleted: false, ApiName.AniList, ApiName.Kitsu);
        _harness.SeedAll(SyncHarness.Entry(SyncHarness.EntryId, "Fixture Show", 12, new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 4 }));
        _episode = _harness.Library.Episode("Fixture Show", 1, 5);
        _harness.Library.Library.Setup(manager => manager.GetItemById(_episode.Id)).Returns(_episode);
        _replay = CompletionRequeueTests.Replay(_harness);
        Restart();
    }

    [TearDown]
    public async Task TearDown() {
        await _runner.Drain();
        _runner.Dispose();
        _harness.Dispose();
        Directory.Delete(_directory, true);
    }

    /// <summary>A new store, queue and runner on the same database file, as after a restart.</summary>
    private void Restart() {
        _runner?.Dispose();
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        _store = new OperationStore(database, _clock);
        _retries = new RetryQueue(database, _clock, item => RetryWorker.SeriesKey(_harness.Library.Library.Object, item));
        _runner = new OperationRunner(_store, NullLogger<OperationRunner>.Instance, _retries);
    }

    private RetryWorker Worker() => new(_retries, _runner, _replay, _harness.Library.Library.Object, NullLogger<RetryWorker>.Instance);

    /// <summary>Plays episode 5 to the end with AniList unreachable: Kitsu is written, AniList fails and gets a retry.</summary>
    private async Task PlayWithAniListDown() {
        _harness.Tracker(ApiName.AniList).ReadFailure = TrackerFailureKind.Transient;
        var handle = _runner.Enqueue(_user, OperationKind.Playback, OperationSources.Describe(_episode),
            operation => _replay.Run(_episode, _user, OperationKind.Playback, null, operation), retry: new RetrySubject(_episode.Id, OperationKind.Playback))!;
        await handle.Completion;
        _harness.Tracker(ApiName.AniList).ReadFailure = null;
    }

    private async Task<OperationView> RunTheRetry() {
        int started = Worker().RunDue();
        Assert.That(started, Is.EqualTo(1));
        await _runner.Drain();
        return _store.ReadForUser(_user).Single(view => view.Kind == OperationKind.Retry);
    }

    [Test]
    public async Task AFailedTrackerIsRetriedAloneAndLandsOnce() {
        await PlayWithAniListDown();
        Assert.That(_harness.Tracker(ApiName.Kitsu).Writes, Has.Count.EqualTo(1));
        Assert.That(_retries.ForUser(_user).Single().Provider, Is.EqualTo(ApiName.AniList));

        Assert.That(Worker().RunDue(), Is.Zero, "not due before two minutes");
        _clock.Now = Start.AddMinutes(2);
        var retry = await RunTheRetry();

        Assert.That(retry.State, Is.EqualTo(OperationState.Succeeded));
        Assert.That(retry.RetryAttempt, Is.EqualTo(1));
        Assert.That(_harness.Tracker(ApiName.AniList).Writes.Single().Progress, Is.EqualTo(5));
        Assert.That(_harness.Tracker(ApiName.Kitsu).Writes, Has.Count.EqualTo(1), "the tracker that worked is not touched again");
        Assert.That(_retries.ForUser(_user), Is.Empty);
    }

    [Test]
    public async Task AStaleRetryReplansToNoChange() {
        await PlayWithAniListDown();
        // The user moved AniList on by hand while the retry waited.
        _harness.Tracker(ApiName.AniList).Add(SyncHarness.Entry(SyncHarness.EntryId, "Fixture Show", 12,
            new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 7 }));

        _clock.Now = Start.AddMinutes(2);
        var retry = await RunTheRetry();

        Assert.That(retry.State, Is.EqualTo(OperationState.NoChange));
        Assert.That(_harness.Tracker(ApiName.AniList).Writes, Is.Empty);
        Assert.That(_retries.ForUser(_user), Is.Empty);
    }

    [Test]
    public async Task ARetryThatFailsAgainMovesToTheNextAttempt() {
        await PlayWithAniListDown();
        _harness.Tracker(ApiName.AniList).ReadFailure = TrackerFailureKind.RateLimited;

        _clock.Now = Start.AddMinutes(2);
        var retry = await RunTheRetry();

        Assert.That(retry.State, Is.EqualTo(OperationState.Failed));
        var row = _retries.ForUser(_user).Single();
        Assert.That(row.Attempt, Is.EqualTo(2));
        Assert.That(row.DueUtc, Is.EqualTo(Start.AddMinutes(12)));
        Assert.That(row.LastStep, Is.EqualTo("rate-limited"));
    }

    [Test]
    public async Task ARetryForAnItemThatIsGoneIsDropped() {
        await PlayWithAniListDown();
        _harness.Library.Library.Setup(manager => manager.GetItemById(_episode.Id)).Returns((Episode?)null);

        _clock.Now = Start.AddMinutes(2);
        Assert.That(Worker().RunDue(), Is.Zero);

        Assert.That(_retries.ForUser(_user), Is.Empty);
        Assert.That(_store.ReadForUser(_user).Any(view => view.Kind == OperationKind.Retry), Is.False);
    }

    [Test]
    public async Task ADueRetrySurvivesARestart() {
        await PlayWithAniListDown();
        await _runner.Drain();

        Restart();
        _clock.Now = Start.AddMinutes(5);
        var retry = await RunTheRetry();

        Assert.That(retry.State, Is.EqualTo(OperationState.Succeeded));
        Assert.That(_harness.Tracker(ApiName.AniList).Writes, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ARunningRetryIsNotStartedTwice() {
        await PlayWithAniListDown();
        _clock.Now = Start.AddMinutes(2);
        var worker = Worker();

        Assert.That(worker.RunDue(), Is.EqualTo(1));
        Assert.That(worker.RunDue(), Is.Zero, "the lease holds it back");
        await _runner.Drain();
    }

    // Retry now (Phase 8 D9)

    [Test]
    public async Task RunNowStartsTheRetryAtOnceWithTheSameAttempt() {
        await PlayWithAniListDown();
        var row = _retries.ForUser(_user).Single();
        Assert.That(row.Attempt, Is.EqualTo(1));

        var run = Worker().RunNow(row.Id, _user);
        await _runner.Drain();

        var retry = _store.ReadForUser(_user).Single(view => view.Kind == OperationKind.Retry);
        Assert.That(run, Is.EqualTo(new RetryRun.Started(retry.OperationId)));
        Assert.That(retry.RetryAttempt, Is.EqualTo(1), "a try that ran early is not an extra try");
        Assert.That(retry.State, Is.EqualTo(OperationState.Succeeded));
        Assert.That(_harness.Tracker(ApiName.AniList).Writes.Single().Progress, Is.EqualTo(5));
        Assert.That(_retries.ForUser(_user), Is.Empty);
    }

    [Test]
    public async Task ARunNowThatFailsAgainSchedulesTheNextBackoffFromNow() {
        await PlayWithAniListDown();
        _harness.Tracker(ApiName.AniList).ReadFailure = TrackerFailureKind.Transient;
        _clock.Now = Start.AddSeconds(30);

        Assert.That(Worker().RunNow(_retries.ForUser(_user).Single().Id, _user), Is.InstanceOf<RetryRun.Started>());
        await _runner.Drain();

        var row = _retries.ForUser(_user).Single();
        Assert.That(row.Attempt, Is.EqualTo(2));
        Assert.That(row.DueUtc, Is.EqualTo(_clock.Now + RetryQueue.Backoff[1]));
    }

    [Test]
    public async Task RunNowAfterATickLeasedTheRowSaysRunning() {
        await PlayWithAniListDown();
        Guid id = _retries.ForUser(_user).Single().Id;
        // Holds the user's queue, so the retry stays queued behind it.
        var hold = new TaskCompletionSource();
        _runner.Enqueue(_user, OperationKind.Playback, "Another Show · episode 1", _ => hold.Task);
        var worker = Worker();
        try {
            Assert.That(worker.RunNow(id, _user), Is.InstanceOf<RetryRun.Started>());
            // Past the row's own due time, inside the lease.
            _clock.Now = Start.AddMinutes(5);
            Assert.That(worker.RunDue(), Is.Zero, "the lease holds it back from the timer");
            Assert.That(worker.RunNow(id, _user), Is.EqualTo(new RetryRun.Refused(RetryRun.Running)));
        } finally {
            hold.SetResult();
        }
        await _runner.Drain();
        Assert.That(_store.ReadForUser(_user).Count(view => view.Kind == OperationKind.Retry), Is.EqualTo(1));
    }

    [Test]
    public async Task RunNowOnAnItemThatIsGoneRemovesTheRowAndSaysGone() {
        await PlayWithAniListDown();
        _harness.Library.Library.Setup(manager => manager.GetItemById(_episode.Id)).Returns((Episode?)null);

        Assert.That(Worker().RunNow(_retries.ForUser(_user).Single().Id, _user), Is.EqualTo(new RetryRun.Refused(RetryRun.Gone)));

        Assert.That(_retries.ForUser(_user), Is.Empty);
        Assert.That(_store.ReadForUser(_user).Any(view => view.Kind == OperationKind.Retry), Is.False);
    }

    [Test]
    public async Task RunNowPassesOnTheQueuesRefusals() {
        await PlayWithAniListDown();

        Assert.That(Worker().RunNow(_retries.ForUser(_user).Single().Id, Guid.NewGuid()), Is.InstanceOf<RetryRun.Forbidden>());
        Assert.That(Worker().RunNow(Guid.NewGuid(), _user), Is.EqualTo(new RetryRun.Refused(RetryRun.Gone)));
    }

    /// <summary>
    /// Watches a completed film or finale again while the tracker answers its write with an error, then runs the retry.
    /// </summary>
    /// <param name="arrived">The rewatch count the tracker holds afterwards, whatever it answered.</param>
    private async Task<OperationView> RetryARewatch(ApiName provider, bool film, int arrived, TrackerFailureKind error = TrackerFailureKind.Transient) {
        _harness.ConfigureUser(_user, planToWatchOnly: false, rewatchCompleted: true, provider);
        BaseItem item = film ? _harness.Library.Movie("Fixture Movie") : _harness.Library.Episode("Fixture Show", 1, 12);
        _harness.Library.Library.Setup(manager => manager.GetItemById(item.Id)).Returns(item);
        FakeTracker tracker = _harness.Tracker(provider);
        _harness.SeedAll(Entry(1));
        tracker.FailingWrites.Add(1);
        tracker.WriteFailure = error;
        await _runner.Enqueue(_user, OperationKind.Playback, OperationSources.Describe(item),
            operation => _replay.Run(item, _user, OperationKind.Playback, null, operation), retry: new RetrySubject(item.Id, OperationKind.Playback))!.Completion;
        Assert.That(tracker.Writes, Has.Count.EqualTo(1));
        tracker.Add(Entry(arrived));
        _clock.Now = Start.AddMinutes(2);
        return await RunTheRetry();

        Anime Entry(int count) => SyncHarness.Entry(SyncHarness.EntryId, film ? "Fixture Movie" : "Fixture Show", film ? 1 : 12,
            new MyListStatus { Status = Status.Completed, NumEpisodesWatched = film ? 1 : 12, RewatchCount = count });
    }

    [Test]
    public async Task ARewatchThatArrivedDespiteTheErrorIsNotCountedTwice([Values] bool film) {
        var retry = await RetryARewatch(ApiName.AniList, film, 2);

        Assert.That(_harness.Tracker(ApiName.AniList).Writes, Has.Count.EqualTo(1));
        Assert.That(retry.State, Is.EqualTo(OperationState.NoChange));
        Assert.That(_retries.ForUser(_user), Is.Empty);
    }

    [Test]
    public async Task ARewatchTheTrackerNeverGotIsCountedByTheRetry([Values] bool film) {
        var retry = await RetryARewatch(ApiName.AniList, film, 1);

        Assert.That(_harness.Tracker(ApiName.AniList).Writes.Last().RewatchCount, Is.EqualTo(2));
        Assert.That(retry.State, Is.EqualTo(OperationState.Succeeded));
    }

    /// <summary>MyAnimeList never says how often a title was rewatched, so nothing shows whether the first try arrived.</summary>
    [Test]
    public async Task ARewatchNobodyCanCheckIsLeftToTheUser() {
        var retry = await RetryARewatch(ApiName.Mal, false, 1);

        Assert.That(_harness.Tracker(ApiName.Mal).Writes, Has.Count.EqualTo(1));
        Assert.That(retry.State, Is.EqualTo(OperationState.Skipped));
        Assert.That(_store.ReadActions(retry.OperationId).Single().Step, Is.EqualTo("rewatch-unclear"));
    }

    /// <summary>A tracker that limits requests has not made the change, so there is nothing to check.</summary>
    [Test]
    public async Task ARewatchTheTrackerTurnedAwayIsCountedByTheRetry() {
        var retry = await RetryARewatch(ApiName.Mal, false, 1, TrackerFailureKind.RateLimited);

        // MyAnimeList is asked for its count first, so one rewatch is two writes.
        Assert.That(_harness.Tracker(ApiName.Mal).Writes.Last().RewatchCount, Is.EqualTo(2));
        Assert.That(retry.State, Is.EqualTo(OperationState.Succeeded));
    }

    /// <summary>The second try never reached the tracker, so the third still has to look at what the first sent.</summary>
    [Test]
    public async Task ALaterRetryStillKnowsWhatTheFirstTrySent() {
        FakeTracker tracker = _harness.Tracker(ApiName.AniList);
        _harness.ConfigureUser(_user, planToWatchOnly: false, rewatchCompleted: true, ApiName.AniList);
        BaseItem item = _harness.Library.Episode("Fixture Show", 1, 12);
        _harness.Library.Library.Setup(manager => manager.GetItemById(item.Id)).Returns(item);
        _harness.SeedAll(Entry(1));
        tracker.FailingWrites.Add(1);
        tracker.WriteFailure = TrackerFailureKind.Transient;
        await _runner.Enqueue(_user, OperationKind.Playback, OperationSources.Describe(item),
            operation => _replay.Run(item, _user, OperationKind.Playback, null, operation), retry: new RetrySubject(item.Id, OperationKind.Playback))!.Completion;
        tracker.Add(Entry(2));
        tracker.ReadFailure = TrackerFailureKind.Transient;
        _clock.Now = Start.AddMinutes(2);
        await RunTheRetry();
        tracker.ReadFailure = null;

        _clock.Now = Start.AddMinutes(12);
        Assert.That(Worker().RunDue(), Is.EqualTo(1));
        await _runner.Drain();

        Assert.That(tracker.Writes, Has.Count.EqualTo(1));

        static Anime Entry(int count) => SyncHarness.Entry(SyncHarness.EntryId, "Fixture Show", 12,
            new MyListStatus { Status = Status.Completed, NumEpisodesWatched = 12, RewatchCount = count });
    }
}
