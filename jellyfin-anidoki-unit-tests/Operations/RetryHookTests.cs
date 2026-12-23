using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Operations;

/// <summary>The runner hands each finished update's outcomes to the retry queue, and only updates that may be retried.</summary>
[TestFixture]
public class RetryHookTests {
    private string _directory = null!;
    private OperationStore _store = null!;
    private RetryQueue _retries = null!;
    private OperationRunner _runner = null!;
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _item = Guid.NewGuid();

    [SetUp]
    public void SetUp() {
        _directory = NewDirectory();
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        _store = new OperationStore(database, TimeProvider.System);
        _retries = new RetryQueue(database, TimeProvider.System, _ => "season");
        _runner = new OperationRunner(_store, NullLogger<OperationRunner>.Instance, _retries);
    }

    [TearDown]
    public void TearDown() {
        _runner.Dispose();
        Directory.Delete(_directory, true);
    }

    private static Func<OperationContext, Task> Fails(string step) => operation => {
        operation.Record(new ProviderWriteOutcome(ApiName.AniList, "500", "Fixture Show", OutcomeKind.Failed, null, null, false, step, false));
        return Task.CompletedTask;
    };

    [Test]
    public async Task AFailedPlaybackUpdateLeavesARetry() {
        var handle = _runner.Enqueue(_user, OperationKind.Playback, "Fixture Show · episode 5", Fails("transient"),
            retry: new RetrySubject(_item, OperationKind.Playback))!;

        await handle.Completion;

        var row = _retries.ForUser(_user).Single();
        Assert.That(row.LastOperationId, Is.EqualTo(handle.OperationId));
        Assert.That(row.Trigger, Is.EqualTo(OperationKind.Playback));
    }

    [Test]
    public async Task AnUpdateWithoutASubjectIsNeverRetried() {
        // Manual syncs, previews and applies pass no subject: an admin is watching them.
        var handle = _runner.Enqueue(_user, OperationKind.SyncToTrackers, "AniList", Fails("transient"))!;

        await handle.Completion;

        Assert.That(_retries.ForUser(_user), Is.Empty);
    }

    [Test]
    public async Task ACancelledUpdateIsNotRetried() {
        var started = new TaskCompletionSource();
        var handle = _runner.Enqueue(_user, OperationKind.Playback, "Fixture Show · episode 5", async operation => {
            operation.Record(new ProviderWriteOutcome(ApiName.AniList, "500", "Fixture Show", OutcomeKind.Failed, null, null, false, "transient", false));
            started.SetResult();
            await Task.Delay(Timeout.Infinite, operation.CancellationToken);
        }, retry: new RetrySubject(_item, OperationKind.Playback))!;
        await started.Task;

        _runner.Cancel(handle.OperationId);
        await handle.Completion;

        Assert.That(_retries.ForUser(_user), Is.Empty);
    }

    [Test]
    public async Task ARetryOperationRecordsItsAttempt() {
        var handle = _runner.Enqueue(_user, OperationKind.Retry, "Fixture Show · episode 5", Fails("transient"),
            retry: new RetrySubject(_item, OperationKind.Playback, 2, ApiName.AniList))!;

        await handle.Completion;

        var view = _store.Read(handle.OperationId)!;
        Assert.That(view.Kind, Is.EqualTo(OperationKind.Retry));
        Assert.That(view.RetryAttempt, Is.EqualTo(2));
        var ordinary = _runner.Enqueue(_user, OperationKind.Playback, "x", _ => Task.CompletedTask)!;
        await ordinary.Completion;
        Assert.That(_store.Read(ordinary.OperationId)!.RetryAttempt, Is.Null);
    }

    [Test]
    public async Task ARetryRecordsTheUpdateItFollowedSoHistoryShowsThemAsOne() {
        var original = _runner.Enqueue(_user, OperationKind.Playback, "Fixture Show · episode 5", Fails("transient"),
            retry: new RetrySubject(_item, OperationKind.Playback))!;
        await original.Completion;
        var retry = _runner.Enqueue(_user, OperationKind.Retry, "Fixture Show · episode 5", operation => {
            operation.Record(new ProviderWriteOutcome(ApiName.AniList, "500", "Fixture Show", OutcomeKind.Confirmed, 5, null, false, "progress", true));
            return Task.CompletedTask;
        }, retry: new RetrySubject(_item, OperationKind.Playback, 1, ApiName.AniList, original.OperationId))!;
        await retry.Completion;

        var entry = new HistoryReader(new AniDokiDatabase(Path.Combine(_directory, "anidoki.db")), TimeProvider.System).Read(_user, 0, 10).Entries.Single();

        Assert.That(entry.OperationId, Is.EqualTo(original.OperationId));
        Assert.That(entry.Results.Single(), Is.EqualTo(new HistoryResult("AniList", "Updated", 2)));
    }

    private static ProviderWriteOutcome Failure(ApiName provider, string target, string step) =>
        new(provider, target, "Fixture Show", OutcomeKind.Failed, null, null, false, step, false);

    /// <summary>As each run function does: settle only after the update finished, then mark the outcomes its messages read.</summary>
    private static Func<OperationContext, Task> Publishes(PlaybackOutcomeCollector collector, Func<PlaybackOutcomeCollector, Task> update,
        Action<ProviderWriteOutcome[]> publish) => async operation => {
            bool finished = false;
            try {
                await update(collector);
                finished = true;
            } finally {
                if (finished)
                    collector.NoteRetries(operation.SettleRetries());
                publish(collector.Outcomes);
            }
        };

    [Test]
    public async Task AFinishedUpdateSaysWhichTrackersWillBeRetriedBeforeItsMessagesGoOut() {
        ProviderWriteOutcome[] published = [];
        int rowsWhenPublished = -1;
        PlaybackOutcomeCollector collector = null!;
        var handle = _runner.Enqueue(_user, OperationKind.Playback, "Fixture Show · episode 5", operation => {
            collector = new PlaybackOutcomeCollector(operation.Record);
            return Publishes(collector, c => {
                // A sequel walk: two AniList entries, one may pass and one was refused; the season's one retry covers both.
                c.Record(Failure(ApiName.AniList, "1", "transient"));
                c.Record(Failure(ApiName.AniList, "2", "rejected"));
                c.Record(Failure(ApiName.Kitsu, "3", "rejected"));
                return Task.CompletedTask;
            }, outcomes => {
                published = outcomes;
                rowsWhenPublished = _retries.ForUser(_user).Count;
            })(operation);
        }, retry: new RetrySubject(_item, OperationKind.Playback))!;

        await handle.Completion;

        Assert.That(rowsWhenPublished, Is.EqualTo(1), "the retry was queued before the messages");
        Assert.That(published.Where(o => o.Provider == ApiName.AniList).Select(o => o.Retrying), Is.All.True);
        Assert.That(published.Single(o => o.Provider == ApiName.Kitsu).Retrying, Is.False);
        var row = _retries.ForUser(_user).Single();
        Assert.That((row.Provider, row.Attempt), Is.EqualTo((ApiName.AniList, 1)), "the runner did not queue it a second time");
    }

    [Test]
    public async Task ACancelledUpdateNeverSaysItWillRetry() {
        ProviderWriteOutcome[] published = [];
        var started = new TaskCompletionSource();
        var handle = _runner.Enqueue(_user, OperationKind.Playback, "Fixture Show · episode 5", operation =>
            Publishes(new PlaybackOutcomeCollector(operation.Record), async c => {
                c.Record(Failure(ApiName.AniList, "1", "transient"));
                started.SetResult();
                await Task.Delay(Timeout.Infinite, operation.CancellationToken);
            }, outcomes => published = outcomes)(operation), retry: new RetrySubject(_item, OperationKind.Playback))!;
        await started.Task;

        _runner.Cancel(handle.OperationId);
        await handle.Completion;

        Assert.That(published.Single().Retrying, Is.False);
        Assert.That(_retries.ForUser(_user), Is.Empty);
    }

    [Test]
    public async Task AnUpdateThatThrowsAfterAFailureNeverSaysItWillRetry() {
        ProviderWriteOutcome[] published = [];
        var handle = _runner.Enqueue(_user, OperationKind.Playback, "Fixture Show · episode 5", operation =>
            Publishes(new PlaybackOutcomeCollector(operation.Record), c => {
                c.Record(Failure(ApiName.AniList, "1", "transient"));
                throw new InvalidDataException("Kitsu answered nonsense");
            }, outcomes => published = outcomes)(operation), retry: new RetrySubject(_item, OperationKind.Playback))!;

        await handle.Completion;

        Assert.That(published.Single().Retrying, Is.False);
        Assert.That(_retries.ForUser(_user), Is.Empty);
        Assert.That(_store.Read(handle.OperationId)!.State, Is.EqualTo(OperationState.Failed));
    }

    [Test]
    public async Task WorkThatForgoesRetriesLeavesNoneEvenThoughItReturned() {
        // A manual mark that stopped early catches the error, says it will not retry, and returns normally.
        var handle = _runner.Enqueue(_user, OperationKind.ConfirmedManual, "Fixture Show · episode 5", operation => {
            operation.Record(Failure(ApiName.AniList, "1", "transient"));
            operation.ForgoRetries();
            return Task.CompletedTask;
        }, retry: new RetrySubject(_item, OperationKind.ConfirmedManual))!;

        await handle.Completion;

        Assert.That(_retries.ForUser(_user), Is.Empty);
    }

    [Test]
    public async Task SettlingTwiceGivesTheFirstAnswer() {
        IReadOnlySet<ApiName>? first = null, second = null;
        var handle = _runner.Enqueue(_user, OperationKind.Playback, "Fixture Show · episode 5", operation => {
            operation.Record(Failure(ApiName.AniList, "1", "transient"));
            first = operation.SettleRetries();
            operation.Record(Failure(ApiName.Kitsu, "2", "transient"));
            second = operation.SettleRetries();
            return Task.CompletedTask;
        }, retry: new RetrySubject(_item, OperationKind.Playback))!;

        await handle.Completion;

        Assert.That(second, Is.SameAs(first));
        Assert.That(first, Is.EquivalentTo(new[] { ApiName.AniList }));
        Assert.That(_retries.ForUser(_user).Select(row => row.Provider), Is.EquivalentTo(new[] { ApiName.AniList }));
    }

    [Test]
    public async Task AnUpdateThatIsNeverRetriedSettlesToNone() {
        IReadOnlySet<ApiName>? settled = null;
        var handle = _runner.Enqueue(_user, OperationKind.SyncToTrackers, "AniList", operation => {
            operation.Record(Failure(ApiName.AniList, "1", "transient"));
            settled = operation.SettleRetries();
            return Task.CompletedTask;
        })!;

        await handle.Completion;

        Assert.That(settled, Is.Empty);
    }

    [Test]
    public async Task ALastRetrySaysItWillNotRetryAgain() {
        IReadOnlySet<ApiName>? settled = null;
        var handle = _runner.Enqueue(_user, OperationKind.Retry, "Fixture Show · episode 5", operation => {
            operation.Record(Failure(ApiName.AniList, "1", "transient"));
            settled = operation.SettleRetries();
            return Task.CompletedTask;
        }, retry: new RetrySubject(_item, OperationKind.Playback, RetryQueue.MaxAttempts, ApiName.AniList))!;

        await handle.Completion;

        Assert.That(settled, Is.Empty);
    }

    [Test]
    public async Task AnUnavailableRetryQueueDoesNotFailTheUpdate() {
        File.WriteAllText(Path.Combine(_directory, "file-not-a-folder"), "x");
        var broken = new RetryQueue(new AniDokiDatabase(Path.Combine(_directory, "file-not-a-folder", "x.db")), TimeProvider.System, _ => "season");
        using var runner = new OperationRunner(_store, NullLogger<OperationRunner>.Instance, broken);

        var handle = runner.Enqueue(_user, OperationKind.Playback, "Fixture Show · episode 5", Fails("transient"),
            retry: new RetrySubject(_item, OperationKind.Playback))!;
        await handle.Completion;

        Assert.That(_store.Read(handle.OperationId)!.State, Is.EqualTo(OperationState.Failed));
    }
}
