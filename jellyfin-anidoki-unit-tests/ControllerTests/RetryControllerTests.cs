using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Characterization;
using jellyfin_anidoki_unit_tests.Operations;
using jellyfin_anidoki_unit_tests.Playback;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.ControllerTests;

/// <summary>Phase 8 D9: who may run a queued retry now, and what each refusal answers.</summary>
[TestFixture, NonParallelizable]
public class RetryControllerTests {
    private string _directory = null!;
    private SyncHarness _harness = null!;
    private OperationStore _store = null!;
    private RetryQueue _retries = null!;
    private OperationRunner _runner = null!;
    private RetryWorker _worker = null!;
    private Mock<IUserManager> _users = null!;
    private DateTimeOffset? _rateLimitedUntil;
    private User _alice = null!;
    private User _bob = null!;
    private Episode _episode = null!;

    [SetUp]
    public void SetUp() {
        _directory = OperationTestSupport.NewDirectory();
        _alice = new User("alice", "authentication", "password-reset") { Id = Guid.NewGuid() };
        _bob = new User("bob", "authentication", "password-reset") { Id = Guid.NewGuid() };
        _users = new Mock<IUserManager>();
        foreach (var user in new[] { _alice, _bob })
            _users.Setup(manager => manager.GetUserById(user.Id)).Returns(user);

        _harness = new SyncHarness();
        _harness.Configuration.enableUserPages = true;
        _harness.ConfigureUser(_alice.Id, planToWatchOnly: false, rewatchCompleted: false, ApiName.AniList);
        _harness.SeedAll(SyncHarness.Entry(SyncHarness.EntryId, "Fixture Show", 12, new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 4 }));
        _episode = _harness.Library.Episode("Fixture Show", 1, 5);
        _harness.Library.Library.Setup(manager => manager.GetItemById(_episode.Id)).Returns(_episode);

        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        _store = new OperationStore(database, TimeProvider.System);
        _retries = new RetryQueue(database, TimeProvider.System, item => RetryWorker.SeriesKey(_harness.Library.Library.Object, item), _ => _rateLimitedUntil);
        _runner = new OperationRunner(_store, NullLogger<OperationRunner>.Instance, _retries);
        _worker = Worker(_retries, _runner);
    }

    [TearDown]
    public async Task TearDown() {
        await _runner.Drain();
        _runner.Dispose();
        _harness.Dispose();
        Directory.Delete(_directory, true);
    }

    private RetryWorker Worker(RetryQueue retries, OperationRunner runner) =>
        new(retries, runner, CompletionRequeueTests.Replay(_harness), _harness.Library.Library.Object, NullLogger<RetryWorker>.Instance);

    private RetryController As(User user, RetryWorker? worker = null) => new(worker ?? _worker, _users.Object) {
        ControllerContext = new ControllerContext {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimValues.UserId, user.Id.ToString())])) }
        }
    };

    // Forbid() carries no status of its own; Jellyfin's authentication answers it with 403.
    private static int? Code<T>(ActionResult<T> result) => result.Result switch {
        ForbidResult => 403,
        IStatusCodeActionResult status => status.StatusCode,
        _ => null
    };

    private static object? Body<T>(ActionResult<T> result) => ((ObjectResult)result.Result!).Value;

    /// <summary>Alice plays episode 5 with AniList unreachable, which queues a retry; returns its ID.</summary>
    private async Task<Guid> AlicesRetry() {
        _harness.Tracker(ApiName.AniList).ReadFailure = TrackerFailureKind.Transient;
        var handle = _runner.Enqueue(_alice.Id, OperationKind.Playback, OperationSources.Describe(_episode),
            operation => CompletionRequeueTests.Replay(_harness).Run(_episode, _alice.Id, OperationKind.Playback, null, operation),
            retry: new RetrySubject(_episode.Id, OperationKind.Playback))!;
        await handle.Completion;
        _harness.Tracker(ApiName.AniList).ReadFailure = null;
        return _retries.ForUser(_alice.Id).Single().Id;
    }

    [Test]
    public async Task WhileUserPagesAreOffTheRouteIsNotFound() {
        Guid id = await AlicesRetry();
        _harness.Configuration.enableUserPages = false;

        Assert.That(Code(As(_alice).RunNow(id, _alice.Id)), Is.EqualTo(404));
    }

    [Test]
    public async Task AUserCannotRunNowForSomeoneElse() {
        Guid id = await AlicesRetry();

        Assert.That(Code(As(_bob).RunNow(id, _alice.Id)), Is.EqualTo(403));
    }

    [Test]
    public async Task AnotherUsersRetryIsForbidden() {
        Guid id = await AlicesRetry();

        Assert.That(Code(As(_bob).RunNow(id, _bob.Id)), Is.EqualTo(403));
        Assert.That(_retries.ForUser(_alice.Id), Has.Count.EqualTo(1), "nothing ran");
    }

    [Test]
    public async Task AStartedRetryAnswersAcceptedWithItsOperation() {
        Guid id = await AlicesRetry();

        var result = As(_alice).RunNow(id, _alice.Id);
        await _runner.Drain();

        Assert.That(Code(result), Is.EqualTo(202));
        var retry = _store.ReadForUser(_alice.Id).Single(view => view.Kind == OperationKind.Retry);
        Assert.That(Body(result), Is.EqualTo(new RetryStarted(retry.OperationId)));
    }

    [Test]
    public async Task EachRefusalAnswersConflictWithItsReason() {
        Guid id = await AlicesRetry();
        var alice = As(_alice);

        var until = DateTimeOffset.UtcNow.AddMinutes(5);
        _rateLimitedUntil = until;
        var limited = alice.RunNow(id, _alice.Id);
        Assert.That(Code(limited), Is.EqualTo(409));
        Assert.That(Body(limited), Is.EqualTo(new RetryRefused(RetryRun.RateLimited, until)));
        _rateLimitedUntil = null;

        var hold = new TaskCompletionSource();
        _runner.Enqueue(_alice.Id, OperationKind.Playback, "Another Show · episode 1", _ => hold.Task);
        try {
            Assert.That(Code(alice.RunNow(id, _alice.Id)), Is.EqualTo(202));
            var running = alice.RunNow(id, _alice.Id);
            Assert.That(Code(running), Is.EqualTo(409));
            Assert.That(Body(running), Is.EqualTo(new RetryRefused(RetryRun.Running, null)));
        } finally {
            hold.SetResult();
        }
        await _runner.Drain();

        var gone = alice.RunNow(id, _alice.Id);
        Assert.That(Code(gone), Is.EqualTo(409));
        Assert.That(Body(gone), Is.EqualTo(new RetryRefused(RetryRun.Gone, null)));
    }

    [Test]
    public async Task UnavailableStorageAnswers503WithTheStorageBody() {
        Guid id = await AlicesRetry();
        File.WriteAllText(Path.Combine(_directory, "broken.db"), "not a database");
        var broken = new AniDokiDatabase(Path.Combine(_directory, "broken.db"));
        var queue = new RetryQueue(broken, TimeProvider.System, _ => "season");

        var result = As(_alice, Worker(queue, _runner)).RunNow(id, _alice.Id);

        Assert.That(Code(result), Is.EqualTo(503));
        Assert.That(Body(result), Is.InstanceOf<StorageUnavailable>());
    }

    [Test]
    public async Task ARetryTheRunnerCouldNotRecordAnswers503() {
        Guid id = await AlicesRetry();
        File.WriteAllText(Path.Combine(_directory, "broken.db"), "not a database");
        var brokenRunner = new OperationRunner(new OperationStore(new AniDokiDatabase(Path.Combine(_directory, "broken.db")), TimeProvider.System),
            NullLogger<OperationRunner>.Instance, _retries);
        try {
            var result = As(_alice, Worker(_retries, brokenRunner)).RunNow(id, _alice.Id);

            Assert.That(Code(result), Is.EqualTo(503));
            Assert.That(Body(result), Is.EqualTo("The retry was not started."));
        } finally {
            brokenRunner.Dispose();
        }
    }
}
