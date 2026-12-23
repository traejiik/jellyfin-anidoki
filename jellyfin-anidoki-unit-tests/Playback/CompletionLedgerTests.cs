using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

[TestFixture]
public class CompletionLedgerTests {
    private string _directory = null!;
    private MutableTime _clock = null!;
    private OperationStore _store = null!;
    private CompletionLedger _ledger = null!;
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _item = Guid.NewGuid();

    [SetUp]
    public void SetUp() {
        _directory = NewDirectory();
        _clock = new MutableTime(new DateTimeOffset(2026, 11, 21, 20, 0, 0, TimeSpan.Zero));
        (_store, _) = Create(_directory, _clock);
        _ledger = Ledger(_directory, _clock);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void ASecondCompletionOfOneCycleIsDropped() {
        Assert.That(_ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, Guid.NewGuid()), Is.True);
        Assert.That(_ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, Guid.NewGuid()), Is.False);
        Assert.That(_ledger.RecentFor(_user, _item, CompletionLedger.DedupeWindow), Has.Count.EqualTo(1));
    }

    [Test]
    public void EachUserOnOneCycleGetsTheirOwnCompletion() {
        Assert.That(_ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, Guid.NewGuid()), Is.True);
        Assert.That(_ledger.TryRecord(Guid.NewGuid(), _item, "session", CompletionTrigger.Stop, Guid.NewGuid()), Is.True);
    }

    [Test]
    public void ANewCycleOnTheSameItemIsARewatch() {
        Assert.That(_ledger.TryRecord(_user, _item, "first", CompletionTrigger.Stop, Guid.NewGuid()), Is.True);
        Assert.That(_ledger.TryRecord(_user, _item, "second", CompletionTrigger.Stop, Guid.NewGuid()), Is.True);
    }

    [Test]
    public void AToggleWithinSixHoursIsDroppedAndAfterIsRecorded() {
        _ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, Guid.NewGuid());

        _clock.Now += TimeSpan.FromMinutes(10);
        Assert.That(_ledger.TryRecord(_user, _item, "toggle-1", CompletionTrigger.Toggle, Guid.NewGuid(), CompletionLedger.DedupeWindow), Is.False);

        _clock.Now += TimeSpan.FromHours(7);
        Assert.That(_ledger.TryRecord(_user, _item, "toggle-2", CompletionTrigger.Toggle, Guid.NewGuid(), CompletionLedger.DedupeWindow), Is.True);
    }

    [Test]
    public void AToggleOfAnotherItemIsNotDropped() {
        _ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, Guid.NewGuid());

        Assert.That(_ledger.TryRecord(_user, Guid.NewGuid(), "toggle", CompletionTrigger.Toggle, Guid.NewGuid(), CompletionLedger.DedupeWindow), Is.True);
    }

    [Test]
    public void EndingTheWindowLetsTheNextToggleThrough() {
        _ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, Guid.NewGuid());

        Assert.That(_ledger.EndWindow(_user, _item), Is.EqualTo(1));

        Assert.That(_ledger.TryRecord(_user, _item, "toggle", CompletionTrigger.Toggle, Guid.NewGuid(), CompletionLedger.DedupeWindow), Is.True);
    }

    [Test]
    public async Task TwoReportsAtOnceRecordOneCompletion() {
        var start = new TaskCompletionSource();
        Task<bool>[] attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(async () => {
            await start.Task;
            return _ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, Guid.NewGuid());
        })).ToArray();

        start.SetResult();
        bool[] results = await Task.WhenAll(attempts);

        Assert.That(results.Count(recorded => recorded), Is.EqualTo(1));
    }

    [Test]
    public void OnlyCompletionsOfInterruptedOperationsNotYetRequeuedAreListed() {
        Guid interrupted = Guid.NewGuid();
        Guid finished = Guid.NewGuid();
        _store.Create(interrupted, _user, OperationKind.Playback, "Fixture Show · episode 5");
        _store.Create(finished, _user, OperationKind.Playback, "Fixture Show · episode 6");
        _store.Finish(finished, OperationState.Succeeded, null);
        _store.MarkInterrupted();
        _ledger.TryRecord(_user, _item, "interrupted", CompletionTrigger.Stop, interrupted);
        _ledger.TryRecord(_user, Guid.NewGuid(), "finished", CompletionTrigger.Stop, finished);

        var listed = _ledger.Interrupted().Single();
        Assert.That((listed.ItemId, listed.OperationId, listed.Trigger), Is.EqualTo((_item, (Guid?)interrupted, CompletionTrigger.Stop)));

        _ledger.Abandon(listed.Id);
        Assert.That(_ledger.Interrupted(), Is.Empty);
    }

    [Test]
    public void CompletionsArePrunedWithOperationsAfterThirtyDays() {
        _ledger.TryRecord(_user, _item, "old", CompletionTrigger.Stop, Guid.NewGuid());
        _clock.Now += TimeSpan.FromDays(29);
        _ledger.TryRecord(_user, _item, "recent", CompletionTrigger.Stop, Guid.NewGuid());
        _clock.Now += TimeSpan.FromDays(2);

        _store.DeleteFinishedBefore(OperationRunner.Retention);

        Assert.That(_ledger.RecentFor(_user, _item, TimeSpan.FromDays(365)).Select(row => row.CycleKey), Is.EqualTo(new[] { "recent" }));
    }

    private OperationRunner Runner() => new(_store, NullLogger<OperationRunner>.Instance);

    private static Task Nothing(OperationContext operation) => Task.CompletedTask;

    private WatchCheckpointStore Watches() => new(new AniDokiDatabase(Path.Combine(_directory, "anidoki.db")));

    private Guid StoreWatch(CheckpointState state, DateTimeOffset played) {
        Guid watch = Guid.NewGuid();
        Watches().Apply([new CheckpointChange.Save(new WatchCheckpoint(watch, _user, _item, "player", "source", null, 0, WatchCoverage.Empty, played, state, 1))]);
        return watch;
    }

    /// <summary>A crash or a busy database between the two would otherwise leave a completion that nothing ever acts on.</summary>
    [TestCase("operations")]
    [TestCase("watch_completions")]
    public async Task ACompletionAndItsOperationAreRecordedTogetherOrNotAtAll(string refused) {
        using OperationRunner runner = Runner();
        Guid watch = StoreWatch(CheckpointState.Finished, _clock.Now);
        Refuse(_directory, refused);

        var first = runner.EnqueueOnce(_user, OperationKind.Playback, "x", Nothing, _ledger.Once(_user, _item, "session", CompletionTrigger.Stop, watchId: watch));

        Assert.That(first, Is.InstanceOf<OperationRunner.Admission.Unavailable>());
        Assert.That(_ledger.RecentFor(_user, _item, TimeSpan.FromDays(1)), Is.Empty);
        Assert.That(_store.ReadForUser(_user), Is.Empty);
        Assert.That(_ledger.Unrecorded().Single().WatchId, Is.EqualTo(watch), "the stored watch still says it counted");

        Accept(_directory, refused);
        var second = runner.EnqueueOnce(_user, OperationKind.Playback, "x", Nothing, _ledger.Once(_user, _item, "session", CompletionTrigger.Stop, watchId: watch));
        await runner.Drain();

        Assert.That(second, Is.InstanceOf<OperationRunner.Admission.Started>());
        Assert.That(_ledger.RecentFor(_user, _item, TimeSpan.FromDays(1)).Single().OperationId, Is.EqualTo(_store.ReadForUser(_user).Single().OperationId));
        Assert.That(_ledger.Unrecorded(), Is.Empty);
        Assert.That(Watches().Load(_user, _item).Single().State, Is.EqualTo(CheckpointState.Closed));
    }

    [Test]
    public async Task AWatchIsRecordedOnceWhateverItsPlaySession() {
        using OperationRunner runner = Runner();
        Guid watch = Guid.NewGuid();

        var first = runner.EnqueueOnce(_user, OperationKind.Playback, "x", Nothing, _ledger.Once(_user, _item, "before the restart", CompletionTrigger.Stop, watchId: watch));
        var again = runner.EnqueueOnce(_user, OperationKind.Playback, "x", Nothing, _ledger.Once(_user, _item, "after the restart", CompletionTrigger.Stop, watchId: watch));
        await runner.Drain();

        Assert.That(first, Is.InstanceOf<OperationRunner.Admission.Started>());
        Assert.That(again, Is.InstanceOf<OperationRunner.Admission.Duplicate>());
        Assert.That(_store.ReadForUser(_user), Has.Count.EqualTo(1));
    }

    [Test]
    public void OnlyRecentWatchesWithoutACompletionAreUnrecorded() {
        StoreWatch(CheckpointState.Partial, _clock.Now);
        StoreWatch(CheckpointState.Closed, _clock.Now);
        StoreWatch(CheckpointState.Finished, _clock.Now - TimeSpan.FromDays(31));
        Guid counted = StoreWatch(CheckpointState.Finished, _clock.Now - TimeSpan.FromDays(29));

        Assert.That(_ledger.Unrecorded().Select(watch => watch.WatchId), Is.EqualTo(new[] { counted }));
    }

    [Test]
    public async Task ALateWatchIsDroppedWhenTheItemWasFinishedAgainSince() {
        using OperationRunner runner = Runner();
        StoreWatch(CheckpointState.Finished, _clock.Now);
        _clock.Now += TimeSpan.FromDays(2);
        _ledger.TryRecord(_user, _item, "marked by hand", CompletionTrigger.Toggle, Guid.NewGuid());
        _clock.Now += TimeSpan.FromDays(2);

        var late = runner.EnqueueOnce(_user, OperationKind.Playback, "x", Nothing, _ledger.Late(_ledger.Unrecorded().Single()));
        await runner.Drain();

        Assert.That(late, Is.InstanceOf<OperationRunner.Admission.Duplicate>());
    }

    private WatchCompletion Interrupt() {
        Guid operation = Guid.NewGuid();
        _store.Create(operation, _user, OperationKind.Playback, "x");
        _ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, operation);
        _store.MarkInterrupted();
        return _ledger.Interrupted().Single();
    }

    [Test]
    public async Task TwoRecoveriesAtOnceRunTheUpdateOnce() {
        using OperationRunner runner = Runner();
        WatchCompletion completion = Interrupt();
        var start = new TaskCompletionSource();
        Task<OperationRunner.Admission>[] attempts = Enumerable.Range(0, 4).Select(_ => Task.Run(async () => {
            await start.Task;
            return runner.EnqueueOnce(_user, OperationKind.Playback, "x", Nothing, _ledger.Again(completion));
        })).ToArray();

        start.SetResult();
        var results = await Task.WhenAll(attempts);
        await runner.Drain();

        Assert.That(results.OfType<OperationRunner.Admission.Started>().Count(), Is.EqualTo(1));
        Assert.That(_store.ReadForUser(_user), Has.Count.EqualTo(2));
    }

    [Test]
    public void AnUpdateOfAnItemMarkedUnwatchedSinceIsNotRunAgain() {
        using OperationRunner runner = Runner();
        WatchCompletion completion = Interrupt();
        _ledger.EndWindow(_user, _item);

        Assert.That(runner.EnqueueOnce(_user, OperationKind.Playback, "x", Nothing, _ledger.Again(completion)), Is.InstanceOf<OperationRunner.Admission.Duplicate>());
    }

    /// <summary>The server may have been off for longer than history is kept.</summary>
    [Test]
    public void AnInterruptedUpdateOutlivesTheHistoryUntilItIsSettled() {
        WatchCompletion completion = Interrupt();
        _clock.Now += OperationRunner.Retention + TimeSpan.FromDays(1);

        _store.DeleteFinishedBefore(OperationRunner.Retention);
        Assert.That(_ledger.Interrupted().Single().Id, Is.EqualTo(completion.Id));

        _ledger.Abandon(completion.Id);
        _store.DeleteFinishedBefore(OperationRunner.Retention);
        Assert.That(_store.ReadForUser(_user), Is.Empty);
        Assert.That(_ledger.RecentFor(_user, _item, TimeSpan.FromDays(365)), Is.Empty);
    }

    /// <summary>An operation that is gone was removed with old history, not lost, so its completion never runs again.</summary>
    [Test]
    public void ACompletionWithoutAnOperationIsHistory() {
        _ledger.TryRecord(_user, _item, "session", CompletionTrigger.Stop, Guid.NewGuid());

        Assert.That(_ledger.Interrupted(), Is.Empty);
        Assert.That(_ledger.Unrecorded(), Is.Empty);
    }
}
