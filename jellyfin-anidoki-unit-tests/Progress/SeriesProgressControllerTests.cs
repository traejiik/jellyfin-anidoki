using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using jellyfin_anidoki;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Matching;
using jellyfin_anidoki_unit_tests.Operations;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Kitsu;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Matching.MatchTestSupport;

namespace jellyfin_anidoki_unit_tests.Progress;

public class SeriesProgressControllerTests {
    private ProgressFixture _fixture = null!;
    private Plugin _plugin = null!;
    private OperationStore _store = null!;
    private OperationRunner _runner = null!;
    private EntryEditor _editor = null!;

    [SetUp]
    public void SetUp() {
        _fixture = new ProgressFixture();
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(item => item.PluginsPath).Returns(_fixture.Match.Directory);
        paths.SetupGet(item => item.PluginConfigurationsPath).Returns(_fixture.Match.Directory);
        paths.SetupGet(item => item.DataPath).Returns(_fixture.Match.Directory);
        var xml = new Mock<IXmlSerializer>();
        xml.Setup(serializer => serializer.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>())).Returns(new PluginConfiguration());
        _plugin = new Plugin(paths.Object, new Mock<IServerConfigurationManager>().Object, xml.Object, NullLogger<Plugin>.Instance);
        _plugin.Configuration.enableUserPages = true;
        (_store, _runner) = OperationTestSupport.Create(_fixture.Match.Directory);
        _editor = new EntryEditor(_fixture.Items, _fixture.Reader, _fixture.Match.Trackers, NullLogger<EntryEditor>.Instance);
        _fixture.Shared(_fixture.Match.Season, Range(1, 48, A));
        _fixture.Match.Catalogue.Add(A, 48, new ListState(TrackerStatus.Watching, 4, false, 0));
        _fixture.Match.Trackers.Link(_fixture.Alice, new WritableTracker(_fixture.Match.Catalogue));
    }

    [TearDown]
    public void TearDown() => _fixture.Dispose();

    private SeriesProgressController As(User user) => new(_fixture.Reader, _editor, null!, new SeriesInbound(_fixture.Reader, new FakePlayedEpisodes(),
        NullLogger<SeriesInbound>.Instance, new MemoryCache(new MemoryCacheOptions())), _fixture.Items, _fixture.Match.Trackers, _runner, _store, _fixture.Match.Users.Object) {
        ControllerContext = new ControllerContext {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimValues.UserId, user.Id.ToString())])) }
        }
    };

    private EditRequest Request(int entry, int progress = 5) =>
        new(_fixture.Series.Id, [new EntryEditContract(ApiName.AniList, entry, null, new ShownStateContract(TrackerStatus.Watching, 4, null),
            TrackerStatus.Watching, progress, null, false)]);

    [Test]
    public async Task TheSeriesViewIsTheSignedInUsersOwn() {
        var result = await As(_fixture.Match.Alice).ReadSeries(_fixture.Series.Id, null, CancellationToken.None);

        Assert.That(((OkObjectResult)result.Result!).Value, Is.TypeOf<SeriesViewContract>());
    }

    [Test]
    public async Task ReadSeriesReturnsIsoDateFields() {
        _fixture.Shared(_fixture.Match.Season, Range(1, 4, A));
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 3, false, 0, StartedOn: new TrackerDate(2024, 5, null)));

        var result = await As(_fixture.Match.Alice).ReadSeries(_fixture.Series.Id, null, CancellationToken.None);
        var series = (SeriesViewContract)((OkObjectResult)result.Result!).Value!;
        var entry = System.Text.Json.JsonSerializer.SerializeToElement(series.Seasons[0].Trackers.Single().Entries.Single());

        Assert.That(entry.GetProperty("startedOn").GetString(), Is.EqualTo("2024-05"));
        Assert.That(entry.GetProperty("finishedOn").ValueKind, Is.EqualTo(System.Text.Json.JsonValueKind.Null));
    }

    [Test]
    public async Task MatchRangesKeepTrackerOffsetsAndEpisodeExceptions() {
        _fixture.Match.Catalogue.Add(B, 48);
        _fixture.Personal(_fixture.Match.Season, [Range(1, 4, A, 13)], [SendTo(2, B, 4), Skip(3)]);

        var result = await As(_fixture.Match.Alice).ReadSeries(_fixture.Series.Id, null, CancellationToken.None);
        var view = (SeriesViewContract)((OkObjectResult)result.Result!).Value!;
        var tracker = view.Seasons[0].Trackers.Single();
        var json = JsonSerializer.SerializeToElement(tracker);

        Assert.That(tracker.Origin, Is.EqualTo(MatchOrigin.Personal));
        Assert.That(json.TryGetProperty("matchRanges", out var ranges), Is.True);
        Assert.That(ranges.EnumerateArray().Select(row => (
            row.GetProperty("sourceStart").GetInt32(), row.GetProperty("sourceEnd").GetInt32(),
            row.GetProperty("targetStart").GetInt32(), row.GetProperty("targetEnd").GetInt32(),
            row.GetProperty("entry").GetProperty("id").GetInt32())),
            Is.EqualTo(new[] { (1, 1, 13, 13, A), (2, 2, 4, 4, B), (4, 4, 16, 16, A) }));
    }

    [Test]
    public async Task EveryRouteIsNotFoundWhileTheUserPagesAreOff() {
        _plugin.Configuration.enableUserPages = false;
        var controller = As(_fixture.Match.Alice);

        Assert.That((await controller.ReadSeries(_fixture.Series.Id, null, CancellationToken.None)).Result, Is.TypeOf<NotFoundResult>());
        Assert.That(controller.Summary(_fixture.Series.Id), Is.TypeOf<NotFoundResult>());
        Assert.That((await controller.Edit(Request(A), CancellationToken.None)).Result, Is.TypeOf<NotFoundResult>());
        Assert.That(controller.ReadEdit(Guid.NewGuid()).Result, Is.TypeOf<NotFoundResult>());
    }

    [Test]
    public async Task EditingAnEntryTheUsersMatchesDoNotPointAtIsForbidden() {
        _fixture.Match.Catalogue.Add(999, 12);

        Assert.That((await As(_fixture.Match.Alice).Edit(Request(999), CancellationToken.None)).Result, Is.TypeOf<ForbidResult>());
    }

    [Test]
    public async Task AnInvalidEditIsUnprocessable() {
        Assert.That((await As(_fixture.Match.Alice).Edit(Request(A, progress: 49), CancellationToken.None)).Result, Is.TypeOf<UnprocessableEntityObjectResult>());
    }

    [Test]
    public void AnotherUsersEditIsForbiddenAndOtherOperationsAreNotFound() {
        Guid bobs = Guid.NewGuid();
        _store.Create(bobs, _fixture.Match.Bob.Id, OperationKind.Edit, "Long Show");
        Guid sync = Guid.NewGuid();
        _store.Create(sync, _fixture.Match.Alice.Id, OperationKind.SyncToTrackers, "Long Show");

        Assert.That(As(_fixture.Match.Alice).ReadEdit(bobs).Result, Is.TypeOf<ForbidResult>());
        Assert.That(As(_fixture.Match.Alice).ReadEdit(sync).Result, Is.TypeOf<NotFoundResult>());
    }

    [Test]
    public void ASyncWhileAnotherInTheSameDirectionRunsIsAConflict() {
        Guid running = Guid.NewGuid();
        _store.Create(running, _fixture.Alice, OperationKind.SyncFromTrackers, "All");

        var result = As(_fixture.Match.Alice).SyncToJellyfin(new SeriesSyncRequest(_fixture.Series.Id, ApiName.AniList)).Result;

        Assert.That(((ConflictObjectResult)result!).Value, Is.EqualTo(new OperationStarted(running)));
    }

    [Test]
    public void SyncingAnUnlinkedTrackerOrAMovieToTrackersIsUnprocessable() {
        var movie = _fixture.Items.Add(_fixture.Series with { Id = Guid.NewGuid(), IsMovie = true });
        var controller = As(_fixture.Match.Alice);

        Assert.That(controller.SyncToJellyfin(new SeriesSyncRequest(_fixture.Series.Id, ApiName.Kitsu)).Result, Is.TypeOf<UnprocessableEntityObjectResult>());
        Assert.That(controller.SyncToTrackers(new SeriesSyncRequest(movie.Id, ApiName.AniList)).Result, Is.TypeOf<UnprocessableEntityObjectResult>());
    }

    [Test]
    public void SyncingASeriesTheUserCannotSeeIsNotFound() {
        var hidden = _fixture.Items.Add(_fixture.Series with { Id = Guid.NewGuid() }, _fixture.Match.Bob.Id);

        Assert.That(As(_fixture.Match.Alice).SyncToJellyfin(new SeriesSyncRequest(hidden.Id, ApiName.AniList)).Result, Is.TypeOf<NotFoundResult>());
    }

    [Test]
    public async Task ASavedEditIsAcceptedAndItsResultCanBeRead() {
        var controller = As(_fixture.Match.Alice);
        var accepted = (AcceptedResult)(await controller.Edit(Request(A), CancellationToken.None)).Result!;
        Guid id = ((OperationStarted)accepted.Value!).OperationId;
        await OperationTestSupport.WaitUntil(() => _store.Read(id) is { } view && OperationStates.IsFinished(view.State));

        var outcome = (EditOutcomeContract)((OkObjectResult)controller.ReadEdit(id).Result!).Value!;
        Assert.That(outcome.Finished, Is.True);
        Assert.That(outcome.Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
    }

    [Test]
    public async Task ReadSeriesCarriesOverviewAndPremiereDate() {
        var premiere = new DateTime(1998, 4, 3, 0, 0, 0, DateTimeKind.Utc);
        _fixture.Items.Add(_fixture.Series with { Overview = "Space bounty hunters", PremiereDate = premiere });

        var view = (SeriesViewContract)((OkObjectResult)(await As(_fixture.Match.Alice).ReadSeries(_fixture.Series.Id, null, CancellationToken.None)).Result!).Value!;

        Assert.That(view.Overview, Is.EqualTo("Space bounty hunters"));
        Assert.That(view.PremiereDate, Is.EqualTo(premiere));
    }

    [Test]
    public void AvailableIsNoContentForAnAnimeSeriesWithALinkedTracker() =>
        Assert.That(As(_fixture.Match.Alice).Available(_fixture.Series.Id), Is.TypeOf<NoContentResult>());

    [Test]
    public void AvailableIsNotFoundWhenTheItemIsMissing() =>
        Assert.That(As(_fixture.Match.Alice).Available(Guid.NewGuid()), Is.TypeOf<NotFoundResult>());

    [Test]
    public void AvailableIsNotFoundOutsideAnimeLibraries() {
        SeriesItem plain = _fixture.Items.Add(_fixture.Series with { Id = Guid.NewGuid(), Name = "Plain show", SourceKeys = ["series:not-in-an-anime-library:1"] });

        Assert.That(As(_fixture.Match.Alice).Available(plain.Id), Is.TypeOf<NotFoundResult>());
    }

    [Test]
    public void AvailableIsNotFoundWithNoLinkedTracker() =>
        Assert.That(As(_fixture.Match.Bob).Available(_fixture.Series.Id), Is.TypeOf<NotFoundResult>());

    [Test]
    public void AvailableIsNotFoundWhenUserPagesAreOff() {
        _plugin.Configuration.enableUserPages = false;

        Assert.That(As(_fixture.Match.Alice).Available(_fixture.Series.Id), Is.TypeOf<NotFoundResult>());
    }

    [Test]
    public void AvailableNeverReadsATracker() {
        int before = _fixture.Match.Catalogue.Reads;

        As(_fixture.Match.Alice).Available(_fixture.Series.Id);

        Assert.That(_fixture.Match.Catalogue.Reads, Is.EqualTo(before));
    }

    [Test]
    public void SummaryNeedsItemAccessAndDoesNotReadTrackers() {
        _fixture.Items.Add(_fixture.Series, _fixture.Alice);
        int before = _fixture.Match.Catalogue.Reads;

        var result = (OkObjectResult)As(_fixture.Match.Alice).Summary(_fixture.Series.Id);
        JsonElement summary = JsonSerializer.SerializeToElement(result.Value);
        Assert.That(summary.GetProperty("year").GetInt32(), Is.EqualTo(2020));
        Assert.That(summary.GetProperty("endYear").GetInt32(), Is.EqualTo(2021));
        Assert.That(summary.GetProperty("communityRating").GetSingle(), Is.EqualTo(8.5f));
        Assert.That(summary.GetProperty("officialRating").GetString(), Is.EqualTo("TV-14"));
        Assert.That(summary.GetProperty("status").GetString(), Is.EqualTo("Ended"));
        Assert.That(As(_fixture.Match.Bob).Summary(_fixture.Series.Id), Is.TypeOf<NotFoundResult>());
        Assert.That(_fixture.Match.Catalogue.Reads, Is.EqualTo(before));
    }

    [Test]
    public void SummaryNamesTheLinkedTrackersDefaultFirst() {
        _fixture.Match.Trackers.Link(_fixture.Alice, new CatalogueFake(ApiName.Kitsu));

        var result = (OkObjectResult)As(_fixture.Match.Alice).Summary(_fixture.Series.Id);

        Assert.That(JsonSerializer.SerializeToElement(result.Value).GetProperty("trackers").EnumerateArray()
            .Select(tracker => tracker.GetProperty("provider").GetString()), Is.EqualTo(new[] { "AniList", "Kitsu" }));
    }

    [Test]
    public async Task AskingForATrackerThatIsNotLinkedIsUnprocessable() {
        var controller = As(_fixture.Match.Alice);

        Assert.That((await controller.ReadSeries(_fixture.Series.Id, ApiName.Mal, CancellationToken.None)).Result, Is.TypeOf<UnprocessableEntityObjectResult>());
        Assert.That((await controller.ReadSeries(_fixture.Series.Id, ApiName.AniList, CancellationToken.None)).Result, Is.TypeOf<OkObjectResult>());
    }
}
