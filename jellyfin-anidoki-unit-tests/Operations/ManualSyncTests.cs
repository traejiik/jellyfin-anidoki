using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using jellyfin_anidoki;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Auth;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Characterization;
using Jellyfin.Database.Implementations.Entities;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Kitsu;
using jellyfin_anidoki_unit_tests.Trackers.Mal;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Operations;

[TestFixture, NonParallelizable]
public class ManualSyncTests {
    private string _directory = null!;
    private OperationStore _store = null!;
    private OperationRunner _runner = null!;
    private User _user = null!;
    private SyncOperationsController _controller = null!;

    [SetUp]
    public void SetUp() {
        _directory = NewDirectory();
        (_store, _runner) = Create(_directory);
        _user = new User("viewer", "authentication", "password-reset") { Id = Guid.NewGuid() };
        var users = new Mock<IUserManager>();
        users.Setup(manager => manager.GetUserById(_user.Id)).Returns(_user);
        var library = new Mock<ILibraryManager>();
        library.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem>());
        _controller = new SyncOperationsController(_runner, _store, users.Object, library.Object, NullLoggerFactory.Instance,
            new Mock<IHttpClientFactory>().Object, new Mock<IServerApplicationHost>().Object, new HttpContextAccessor(),
            IdServices.Arm(), IdServices.AnimeList(), new Mock<IUserDataManager>().Object, new MemoryCache(new MemoryCacheOptions()));
        // The controller reads the user's linked trackers from the plugin configuration.
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginsPath).Returns(_directory);
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(_directory);
        paths.SetupGet(p => p.DataPath).Returns(_directory);
        var xml = new Mock<IXmlSerializer>();
        xml.Setup(x => x.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>())).Returns(new PluginConfiguration {
            UserConfig = [new UserConfig {
                UserId = _user.Id,
                LibraryToCheck = [],
                UserApiAuth = [new UserApiAuth { Name = ApiName.AniList, AccessToken = "accessToken", RefreshToken = "refreshToken" }]
            }]
        });
        _ = new Plugin(paths.Object, new Mock<IServerConfigurationManager>().Object, xml.Object, NullLogger<Plugin>.Instance);
    }

    [TearDown]
    public async Task TearDown() {
        // Bounded, so a test that reintroduces a hang fails instead of hanging the whole run.
        try {
            await _runner.Drain().WaitAsync(TimeSpan.FromSeconds(10));
        } catch (TimeoutException) {
        }
        _runner.Dispose();
        Directory.Delete(_directory, true);
    }

    private ActionResult<OperationStarted> Start(SyncAction action = SyncAction.UpdateProvider, string? provider = TrackerChoice.All) =>
        _controller.StartSync(provider, _user.Id, SyncHelper.StatusFilter.Both, action);

    private static Guid IdOf(ActionResult<OperationStarted> result) => ((OperationStarted)((ObjectResult)result.Result!).Value!).OperationId;

    /// <summary>
    /// Versions 1.1.0 to 1.2.0 entered the user's gate in SyncFromLocal and again for every item, so the first item
    /// waited forever. Running an item through a SyncToTrackers operation must finish.
    /// </summary>
    [Test]
    public async Task ASyncToTrackersRunFinishesAfterUpdatingAnEpisode() {
        var library = new LibraryFixture();
        var episode = library.Episode("Fixture Show", 1, 5);
        var sync = new SyncProviderFromLocal(new Mock<IUserManager>().Object, library.Library.Object, NullLoggerFactory.Instance,
            new Mock<IHttpClientFactory>().Object, new Mock<IServerApplicationHost>().Object, new HttpContextAccessor(),
            IdServices.Arm(), IdServices.AnimeList(), new MemoryCache(new MemoryCacheOptions()), new Mock<IAsyncDelayer>().Object, _user.Id.ToString());

        var handle = _runner.Enqueue(_user.Id, OperationKind.SyncToTrackers, "test", operation => sync.SyncEpisodes([episode], operation))!;
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        var view = _store.Read(handle.OperationId)!;
        Assert.That(OperationStates.IsFinished(view.State), Is.True);
        Assert.That(view.Done, Is.EqualTo(1));
        Assert.That(view.Total, Is.EqualTo(1));
    }

    [Test]
    public async Task StartingASyncAnswersAcceptedAndRunsInTheBackground() {
        var result = Start();

        Assert.That(result.Result, Is.InstanceOf<AcceptedResult>());
        await _runner.Drain();
        var view = _store.Read(IdOf(result))!;
        Assert.That(view.Kind, Is.EqualTo(OperationKind.SyncToTrackers));
        Assert.That(view.State, Is.EqualTo(OperationState.NoChange));
        Assert.That(view.Message, Does.Contain("0 seasons"));
    }

    [Test]
    public async Task ASecondRunWhileOneIsActiveReturnsTheFirst() {
        ActionResult<OperationStarted> first;
        ActionResult<OperationStarted> second;
        using (await SyncExecutionGate.Shared.Enter(_user.Id)) {
            first = Start();
            second = Start();
        }

        Assert.That(second.Result, Is.InstanceOf<ConflictObjectResult>());
        Assert.That(IdOf(second), Is.EqualTo(IdOf(first)));
        await _runner.Drain();
    }

    [Test]
    public async Task TrackerToJellyfinRunsAsItsOwnKind() {
        var result = Start(SyncAction.UpdateJellyfin, "AniList");

        await _runner.Drain();
        var view = _store.Read(IdOf(result))!;
        Assert.That(view.Kind, Is.EqualTo(OperationKind.SyncFromTrackers));
        Assert.That(OperationStates.IsFinished(view.State), Is.True);
    }

    [Test]
    public void AnUnknownUserIsRejected() =>
        Assert.That(_controller.StartSync("AniList", Guid.NewGuid(), SyncHelper.StatusFilter.Both, SyncAction.UpdateProvider).Result,
            Is.InstanceOf<BadRequestObjectResult>());

    [TestCase(null)]
    [TestCase("All")]
    [TestCase("all")]
    public async Task OutboundWithAllOrNoTrackerRunsForEveryLinkedTracker(string? provider) {
        var result = Start(provider: provider);

        Assert.That(result.Result, Is.InstanceOf<AcceptedResult>());
        await _runner.Drain();
        Assert.That(_store.Read(IdOf(result))!.Source, Is.EqualTo("All linked trackers"));
    }

    [Test]
    public async Task OutboundCanRunForOneLinkedTracker() {
        var result = Start(provider: "anilist");

        Assert.That(result.Result, Is.InstanceOf<AcceptedResult>());
        await _runner.Drain();
        Assert.That(_store.Read(IdOf(result))!.Source, Is.EqualTo("AniList"));
    }

    [TestCase("Kitsu")]
    [TestCase("Nonsense")]
    [TestCase("1")]
    [TestCase("Mal,AniList")]
    public void OutboundRefusesATrackerThatIsNotLinkedOrNotATracker(string provider) {
        var result = Start(provider: provider);

        Assert.That(result.Result, Is.InstanceOf<BadRequestObjectResult>());
        Assert.That(_store.FindActive(_user.Id, OperationKind.SyncToTrackers), Is.Null);
    }

    [TestCase(null)]
    [TestCase("All")]
    [TestCase("Nonsense")]
    public void InboundNeedsOneTracker(string? provider) =>
        Assert.That(Start(SyncAction.UpdateJellyfin, provider).Result, Is.InstanceOf<BadRequestObjectResult>());

    [Test]
    public async Task OperationsCanBeReadAndUnknownOnesAreNotFound() {
        var result = Start();
        await _runner.Drain();

        Assert.That(((OkObjectResult)_controller.ReadOperation(IdOf(result)).Result!).Value, Is.InstanceOf<OperationView>());
        Assert.That(_controller.ReadOperation(Guid.NewGuid()).Result, Is.InstanceOf<NotFoundResult>());
    }

    [Test]
    public async Task AQueuedRunCanBeCancelledAndAFinishedOneCannot() {
        Guid id;
        using (await SyncExecutionGate.Shared.Enter(_user.Id)) {
            id = IdOf(Start());
            Assert.That(_controller.CancelOperation(id).Result, Is.InstanceOf<AcceptedResult>());
        }
        await _runner.Drain();

        Assert.That(_store.Read(id)!.State, Is.EqualTo(OperationState.Cancelled));
        Assert.That(_controller.CancelOperation(id).Result, Is.InstanceOf<ConflictObjectResult>());
    }

    /// <summary>Delegates to a fake tracker and runs <see cref="OnSearch"/> before the first search answers.</summary>
    private sealed class CancellingTracker(FakeTracker inner) : ITrackerClient {
        public Action? OnSearch { get; set; }

        public Task<List<Anime>?> SearchAnime(string query) {
            OnSearch?.Invoke();
            OnSearch = null;
            return inner.SearchAnime(query);
        }

        public Task<Anime?> GetAnime(int id, string? alternativeId = null, bool getRelated = false) => inner.GetAnime(id, alternativeId, getRelated);

        public Task<Anime?> GetAnime(ArmClient.OfflineDatabaseResponse ids, string title, bool getRelated = false) =>
            inner.GetAnime(ids, title, getRelated);

        public Task<UpdateAnimeStatusResponse?> UpdateAnime(int animeId, int numberOfWatchedEpisodes, Status status, bool? isRewatching = null,
            int? numberOfTimesRewatched = null, DateTime? startDate = null, DateTime? endDate = null, string? alternativeId = null,
            ArmClient.OfflineDatabaseResponse? ids = null, bool? isShow = null, int? scoreRaw = null, bool clearScore = false, TrackerDateEdit? dateEdit = null) =>
            inner.UpdateAnime(animeId, numberOfWatchedEpisodes, status, isRewatching, numberOfTimesRewatched, startDate, endDate, alternativeId, ids, isShow,
                scoreRaw, clearScore, dateEdit);
    }

    // Cancelling while an item is syncing ends the run as cancelled; the item's error handler must not swallow it.
    [Test]
    public async Task CancellingDuringAnItemEndsWithTheCancelledMessage() {
        using var harness = new SyncHarness();
        harness.ConfigureUser(_user.Id, false, false, ApiName.AniList);
        var fake = harness.Tracker(ApiName.AniList);
        fake.Add(SyncHarness.Entry(600, "Fixture Show", 12, null));
        fake.SearchResults.Add(SyncHarness.Entry(600, "Fixture Show", 12, null));
        var tracker = new CancellingTracker(fake);
        var episode = harness.Library.Episode("Fixture Show", 1, 5);
        var sync = new SyncProviderFromLocal(new Mock<IUserManager>().Object, harness.Library.Library.Object, NullLoggerFactory.Instance,
            new Mock<IHttpClientFactory>().Object, new Mock<IServerApplicationHost>().Object, new HttpContextAccessor(),
            IdServices.Arm(), IdServices.AnimeList(), new MemoryCache(new MemoryCacheOptions()), new Mock<IAsyncDelayer>().Object, _user.Id.ToString()) {
            ClientOverride = (_, _) => tracker
        };

        OperationRunner.Handle handle;
        using (await SyncExecutionGate.Shared.Enter(_user.Id)) {
            handle = _runner.Enqueue(_user.Id, OperationKind.SyncToTrackers, "test", operation => sync.SyncEpisodes([episode], operation))!;
            tracker.OnSearch = () => _runner.Cancel(handle.OperationId);
        }
        await _runner.Drain().WaitAsync(TimeSpan.FromSeconds(10));

        var view = _store.Read(handle.OperationId)!;
        Assert.That(view.State, Is.EqualTo(OperationState.Cancelled));
        Assert.That(view.Message, Is.EqualTo("Cancelled after 0 of 1 season. Updates already sent were kept."));
        Assert.That(fake.Writes, Is.Empty);
    }
}
