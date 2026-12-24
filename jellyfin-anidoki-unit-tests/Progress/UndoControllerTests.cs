using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using jellyfin_anidoki;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Matching;
using jellyfin_anidoki_unit_tests.Operations;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Progress;

public class UndoControllerTests {
    private const string Source = "Long Show · episode 5";
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private MatchApiFixture _match = null!;
    private MutableTime _clock = null!;
    private OperationStore _store = null!;
    private OperationRunner _runner = null!;
    private CatalogueFake _kitsuCatalogue = null!;
    private WritableTracker _anilist = null!;
    private WritableTracker _kitsu = null!;
    private EntryEditor _editor = null!;
    private ProgressUndo _undo = null!;

    [SetUp]
    public void SetUp() {
        _match = new MatchApiFixture();
        _clock = new MutableTime(Now);
        (_store, _runner) = OperationTestSupport.Create(_match.Directory, _clock);
        _kitsuCatalogue = new CatalogueFake(ApiName.Kitsu);
        _anilist = new WritableTracker(_match.Catalogue);
        _kitsu = new WritableTracker(_kitsuCatalogue);
        _match.Trackers.Link(Alice, _anilist);
        _match.Trackers.Link(Alice, _kitsu);
        _editor = new EntryEditor(null!, null!, _match.Trackers, NullLogger<EntryEditor>.Instance);
        _undo = new ProgressUndo(_store, _match.Trackers, _clock);
    }

    [TearDown]
    public void TearDown() {
        _runner.Dispose();
        _match.Dispose();
    }

    private Guid Alice => _match.Alice.Id;

    private UndoController As(User user) => new(_undo, _editor, _runner, _store, _match.Users.Object) {
        ControllerContext = new ControllerContext {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimValues.UserId, user.Id.ToString())])) }
        }
    };

    /// <summary>
    /// Records a finished operation that moved each entry from <paramref name="before"/> to <paramref name="after"/>, and puts the
    /// entry on its tracker as the write left it.
    /// </summary>
    private Guid Wrote(OperationKind kind, ListState before, ListState after, params (CatalogueFake Catalogue, int Entry)[] writes) {
        Guid id = Guid.NewGuid();
        _store.Create(id, Alice, kind, Source);
        _store.MarkRunning(id);
        int seq = 0;
        foreach (var (catalogue, entry) in writes) {
            var against = new EntryState(new EntryRef(catalogue.Name, entry, null), 12, before, Now);
            catalogue.Add(entry, 12, after);
            var outcome = new ProviderWriteOutcome(catalogue.Name, entry.ToString(), $"Entry {entry}", OutcomeKind.Confirmed, after.Progress,
                after.Status == TrackerStatus.Completed ? Status.Completed : Status.Watching, false, "progress", true);
            _store.AddAction(id, ++seq, outcome, new OutcomeDetail(null, after.Progress, after.Progress, null, null,
                new EntryChange(after.Progress, after.Status), against));
        }
        _store.Finish(id, OperationState.Succeeded, null);
        return id;
    }

    private Guid WroteEpisodeFive(params (CatalogueFake Catalogue, int Entry)[] writes) =>
        Wrote(OperationKind.Playback, new ListState(TrackerStatus.Watching, 4, false, 0, 70), new ListState(TrackerStatus.Watching, 5, false, 0, 70), writes);

    private static UndoRequest Request(Guid operation, params (ApiName Provider, int Entry)[] targets) =>
        new(operation, targets.Select(target => new UndoTargetRef(target.Provider, target.Entry.ToString())).ToList());

    private async Task<(UndoStarted Started, EditOutcomeContract Outcome)> Undo(UndoRequest request) {
        var result = As(_match.Alice).Undo(request);
        var started = (UndoStarted)((AcceptedResult)result.Result!).Value!;
        await OperationTestSupport.WaitUntil(() => _store.Read(started.OperationId) is { } view && OperationStates.IsFinished(view.State));
        var outcome = (EditOutcomeContract)((OkObjectResult)As(_match.Alice).Read(started.OperationId).Result!).Value!;
        return (started, outcome);
    }

    private static string Refusal(ActionResult<UndoStarted> result) => ((UndoRefused)((ConflictObjectResult)result.Result!).Value!).Reason;

    [Test]
    public async Task UndoRestoresTheEntryAsItWasBeforeTheWrite() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101));

        var (started, outcome) = await Undo(Request(played, (ApiName.AniList, 101)));

        Assert.That(outcome.Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
        Assert.That(_anilist.Writes.Single().Change, Is.EqualTo(new EntryChange(4, TrackerStatus.Watching)), "scores and rewatching are left alone");
        Assert.That(_match.Catalogue.Entries[101].List, Is.EqualTo(new ListState(TrackerStatus.Watching, 4, false, 0, 70)));
        Assert.That(started.Restored.Single(), Is.EqualTo(new UndoTarget(ApiName.AniList, "101", TrackerStatus.Watching, 4)));
        var edit = _store.Read(started.OperationId)!;
        Assert.That((edit.Kind, edit.Source), Is.EqualTo((OperationKind.Edit, Source)), "History lists it as an edit of the same episode");
    }

    [Test]
    public async Task UndoOfACompletedWriteGoesBackToWatchingAndLowersProgress() {
        Guid played = Wrote(OperationKind.Playback, new ListState(TrackerStatus.Watching, 11, false, 0),
            new ListState(TrackerStatus.Completed, 12, false, 0), (_match.Catalogue, 101));

        var (_, outcome) = await Undo(Request(played, (ApiName.AniList, 101)));

        Assert.That(outcome.Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
        Assert.That(_match.Catalogue.Entries[101].List, Is.EqualTo(new ListState(TrackerStatus.Watching, 11, false, 0)));
    }

    [Test]
    public async Task TwoTrackersAreUndoneInOneEditOperation() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101), (_kitsuCatalogue, 7));

        var (_, outcome) = await Undo(Request(played, (ApiName.AniList, 101), (ApiName.Kitsu, 7)));

        Assert.That(outcome.Results.Select(result => (result.Provider, result.Result)),
            Is.EqualTo(new[] { (ApiName.AniList, EditResultKind.Saved), (ApiName.Kitsu, EditResultKind.Saved) }));
        Assert.That(_store.ReadForUser(Alice).Count(view => view.Kind == OperationKind.Edit), Is.EqualTo(1));
    }

    [Test]
    public async Task AnEntryChangedOnTheTrackerSinceIsNotWritten() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101));
        _match.Catalogue.Add(101, 12, new ListState(TrackerStatus.Watching, 6, false, 0, 70));

        var (_, outcome) = await Undo(Request(played, (ApiName.AniList, 101)));

        Assert.That(outcome.Results.Single().Result, Is.EqualTo(EditResultKind.Stale));
        Assert.That(_anilist.Writes, Is.Empty);
        Assert.That(_match.Catalogue.Entries[101].List!.Progress, Is.EqualTo(6), "the newer progress stays");
    }

    [Test]
    public async Task ASecondUndoOfTheSameUpdateWritesNothing() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101));
        await Undo(Request(played, (ApiName.AniList, 101)));

        var (_, again) = await Undo(Request(played, (ApiName.AniList, 101)));

        Assert.That(again.Results.Single().Result, Is.EqualTo(EditResultKind.Stale));
        Assert.That(_anilist.Writes, Has.Count.EqualTo(1));
    }

    [Test]
    public void AnotherUsersUpdateIsForbidden() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101));

        Assert.That(As(_match.Bob).Undo(Request(played, (ApiName.AniList, 101))).Result, Is.TypeOf<ForbidResult>());
        Assert.That(_anilist.Writes, Is.Empty);
    }

    [Test]
    public void AnUnknownOperationOrEntryIsNotFound() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101));

        Assert.That(As(_match.Alice).Undo(Request(Guid.NewGuid(), (ApiName.AniList, 101))).Result, Is.TypeOf<NotFoundResult>());
        Assert.That(As(_match.Alice).Undo(Request(played, (ApiName.AniList, 999))).Result, Is.TypeOf<NotFoundResult>());
    }

    [Test]
    public void AnEditIsNotUndoneHere() {
        Guid edit = Wrote(OperationKind.Edit, new ListState(TrackerStatus.Watching, 4, false, 0), new ListState(TrackerStatus.Watching, 5, false, 0),
            (_match.Catalogue, 101));

        Assert.That(Refusal(As(_match.Alice).Undo(Request(edit, (ApiName.AniList, 101)))), Is.EqualTo("not-undoable"));
        Assert.That(_anilist.Writes, Is.Empty);
    }

    [Test]
    public void AnUpdateADayOldIsNotUndone() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101));
        _clock.Now = Now + UndoEligibility.Window;

        Assert.That(Refusal(As(_match.Alice).Undo(Request(played, (ApiName.AniList, 101)))), Is.EqualTo("too-old"));
        Assert.That(_anilist.Writes, Is.Empty);
    }

    [Test]
    public void AnUpdateStillRunningIsNotUndone() {
        Guid running = Guid.NewGuid();
        _store.Create(running, Alice, OperationKind.Playback, Source);
        _store.MarkRunning(running);

        Assert.That(Refusal(As(_match.Alice).Undo(Request(running, (ApiName.AniList, 101)))), Is.EqualTo("not-finished"));
    }

    [Test]
    public void AnUnlinkedTrackerIsNotUndone() {
        Guid played = WroteEpisodeFive((_kitsuCatalogue, 7));
        _match.Trackers.Linked.Remove((Alice, ApiName.Kitsu));

        Assert.That(Refusal(As(_match.Alice).Undo(Request(played, (ApiName.Kitsu, 7)))), Is.EqualTo("not-linked"));
        Assert.That(_kitsu.Writes, Is.Empty);
    }

    [Test]
    public async Task AnUnlinkedTrackerDoesNotStopTheOthersFromBeingUndone() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101), (_kitsuCatalogue, 7));
        _match.Trackers.Linked.Remove((Alice, ApiName.Kitsu));

        var (started, outcome) = await Undo(Request(played, (ApiName.AniList, 101), (ApiName.Kitsu, 7)));

        Assert.That(started.Restored.Select(target => target.Provider), Is.EqualTo(new[] { ApiName.AniList }), "Kitsu is left out");
        Assert.That(outcome.Results.Select(result => (result.Provider, result.Result)), Is.EqualTo(new[] { (ApiName.AniList, EditResultKind.Saved) }));
        Assert.That(_kitsu.Writes, Is.Empty);
    }

    [Test]
    public void ARequestWithoutTargetsOrWithARepeatIsRefused() {
        Guid played = WroteEpisodeFive((_match.Catalogue, 101));

        Assert.That(As(_match.Alice).Undo(new UndoRequest(played, [])).Result, Is.TypeOf<UnprocessableEntityObjectResult>());
        Assert.That(As(_match.Alice).Undo(Request(played, (ApiName.AniList, 101), (ApiName.AniList, 101))).Result,
            Is.TypeOf<UnprocessableEntityObjectResult>());
    }

    [Test]
    public async Task UndoWorksWithUserPagesOff() {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(item => item.PluginsPath).Returns(_match.Directory);
        paths.SetupGet(item => item.PluginConfigurationsPath).Returns(_match.Directory);
        paths.SetupGet(item => item.DataPath).Returns(_match.Directory);
        var xml = new Mock<IXmlSerializer>();
        xml.Setup(serializer => serializer.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>())).Returns(new PluginConfiguration());
        var plugin = new Plugin(paths.Object, new Mock<IServerConfigurationManager>().Object, xml.Object, NullLogger<Plugin>.Instance);
        plugin.Configuration.enableUserPages = false;
        Guid played = WroteEpisodeFive((_match.Catalogue, 101));

        var (_, outcome) = await Undo(Request(played, (ApiName.AniList, 101)));

        Assert.That(outcome.Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
    }
}
