using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Logging;
using jellyfin_anidoki_unit_tests.Matching;
using jellyfin_anidoki_unit_tests.Operations;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Annict;
using jellyfin_anidoki_unit_tests.Trackers.Kitsu;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Matching.MatchTestSupport;

namespace jellyfin_anidoki_unit_tests.Progress;

public class EntryEditorTests {
    private ProgressFixture _fixture = null!;
    private WritableTracker _tracker = null!;
    private EntryEditor _editor = null!;
    private OperationStore _store = null!;
    private OperationRunner _runner = null!;
    private CapturedLogs _logs = null!;

    [SetUp]
    public void SetUp() {
        _logs = new CapturedLogs();
        _fixture = new ProgressFixture();
        _tracker = new WritableTracker(_fixture.Match.Catalogue);
        _fixture.Match.Trackers.Link(_fixture.Alice, _tracker);
        _fixture.Shared(_fixture.Match.Season, Range(1, 12, A), Range(13, 24, B), Range(25, 36, C), Range(37, 48, D));
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 8, false, 0, 70));
        _editor = new EntryEditor(_fixture.Items, _fixture.Reader, _fixture.Match.Trackers, _logs.For<EntryEditor>());
        (_store, _runner) = OperationTestSupport.Create(_fixture.Match.Directory);
    }

    [TearDown]
    public void TearDown() => _fixture.Dispose();

    private static ShownStateContract Shown(TrackerStatus? status = TrackerStatus.Watching, int? progress = 8, int? score = 70) => new(status, progress, score);

    private static EntryEditContract Edit(int entry = A, ShownStateContract? shown = null, TrackerStatus status = TrackerStatus.Watching, int progress = 9,
        int? score = null, bool clear = false, ApiName provider = ApiName.AniList) => new(provider, entry, null, shown ?? Shown(), status, progress, score, clear);

    private Task<EditCheck> Check(params EntryEditContract[] edits) => Check(_fixture.Series.Id, edits);

    private sealed class LocalDateClock : TimeProvider {
        public override DateTimeOffset GetUtcNow() => new(2025, 1, 1, 23, 30, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("Test East", TimeSpan.FromHours(2), "Test East", "Test East");
    }

    [Test]
    public async Task DateValidationUsesTheServersLocalDay() {
        var editor = new EntryEditor(_fixture.Items, _fixture.Reader, _fixture.Match.Trackers, NullLogger<EntryEditor>.Instance, new LocalDateClock());
        var today = Edit(shown: Shown() with { DatesKnown = true }) with { StartedOn = "2025-01-02" };
        var accepted = await editor.Check(_fixture.Alice, new EditRequest(_fixture.Series.Id, [today]), true, default);
        var refused = await editor.Check(_fixture.Alice, new EditRequest(_fixture.Series.Id, [today with { StartedOn = "2025-01-03" }]), true, default);

        Assert.That(accepted, Is.TypeOf<EditCheck.Ready>());
        Assert.That(refused, Is.EqualTo(new EditCheck.Invalid("Dates cannot be after today.")));
    }

    private Task<EditCheck> Check(Guid item, params EntryEditContract[] edits) =>
        _editor.Check(_fixture.Alice, new EditRequest(item, edits), true, CancellationToken.None);

    /// <summary>Checks and runs the edits as the controller does, and returns their results.</summary>
    private async Task<EditOutcomeContract> Save(params EntryEditContract[] edits) {
        var ready = (EditCheck.Ready)await Check(edits);
        OperationRunner.Handle handle = _runner.Enqueue(_fixture.Alice, OperationKind.Edit, ready.SeriesName, operation => _editor.Run(ready.Edits, operation))!;
        await handle.Completion;
        return EntryEditor.Results(_store.Read(handle.OperationId)!, _store.ReadActions(handle.OperationId));
    }

    [Test]
    public async Task AnEditThatStillMatchesTheTrackerIsSaved() {
        var outcome = await Save(Edit(progress: 10, score: 90));

        Assert.That(outcome.Finished, Is.True);
        Assert.That(outcome.Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
        Assert.That(_tracker.Writes.Single().Change, Is.EqualTo(new EntryChange(10, TrackerStatus.Watching, Score: 90)));
    }

    [Test]
    public async Task ASavedEditLogsWhatItChanged() {
        await Save(Edit(status: TrackerStatus.OnHold, progress: 3, score: 90));

        Assert.That(_logs.At(LogLevel.Information).Single(), Does.Match("^\\(AniList\\) Edited \".+\": episode 8 → 3, watching → on hold, score$"));
    }

    [TestCase("continue", 5, "episode 4 → 5")]
    [TestCase("stop", 4, "rewatch")]
    public async Task ASavedEditNamesTheRewatchOnlyWhenItChanged(string action, int progress, string expected) {
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Completed, 4, true, 1, 70));

        await Save(Edit(shown: Shown(TrackerStatus.Completed, 4) with { Rewatching = true, RewatchCount = 1 }, status: TrackerStatus.Completed, progress: progress)
            with { Rewatch = action });

        Assert.That(_logs.Entries.Where(entry => entry.Level >= LogLevel.Information).Select(entry => entry.Message).Single(), Does.EndWith("\": " + expected));
    }

    [Test]
    public async Task AStaleEditSaysWhereTheEntryChanged() {
        await Save(Edit(shown: Shown(progress: 9), progress: 11));

        Assert.That(_logs.At(LogLevel.Information).Single(), Does.Match("^\\(AniList\\) Did not edit \".+\": changed on AniList since the popup opened$"));
    }

    [Test]
    public async Task AnEntryThatStartedARewatchSinceItWasReadIsNotWritten() {
        var ready = (EditCheck.Ready)await Check(Edit(progress: 10));
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 8, true, 1, 70));

        OperationRunner.Handle handle = _runner.Enqueue(_fixture.Alice, OperationKind.Edit, ready.SeriesName, operation => _editor.Run(ready.Edits, operation))!;
        await handle.Completion;

        var outcome = EntryEditor.Results(_store.Read(handle.OperationId)!, _store.ReadActions(handle.OperationId));
        Assert.That(outcome.Results.Single().Result, Is.EqualTo(EditResultKind.Stale));
        Assert.That(_tracker.Writes, Is.Empty, "a plain write would have ended the rewatch");
    }

    [TestCase(TrackerStatus.Completed, 8, 70, TestName = "AChangedStatusIsStale")]
    [TestCase(TrackerStatus.Watching, 9, 70, TestName = "ChangedProgressIsStale")]
    [TestCase(TrackerStatus.Watching, 8, 60, TestName = "AChangedScoreIsStale")]
    public async Task AnEntryChangedOnTheTrackerIsNotWritten(TrackerStatus shownStatus, int shownProgress, int shownScore) {
        var outcome = await Save(Edit(shown: Shown(shownStatus, shownProgress, shownScore), progress: 11));

        EditResultContract result = outcome.Results.Single();
        Assert.That(result.Result, Is.EqualTo(EditResultKind.Stale));
        Assert.That(result.Current, Is.EqualTo(new ShownStateContract(TrackerStatus.Watching, 8, 70, DatesKnown: true, RewatchCount: 0)));
        Assert.That(_tracker.Writes, Is.Empty);
    }

    [TestCase("2024-02-29", null, false, true)]
    [TestCase("2023-02-29", null, false, false)]
    [TestCase("2024-05", null, false, false)]
    [TestCase("2025-01-02", null, false, false)]
    [TestCase("2024-05-09", "2024-05-09", false, true)]
    [TestCase("2024-05-09", "2024-04-30", false, false)]
    [TestCase("2024-05-09", null, true, false)]
    public void ValidatesExplicitCalendarDates(string? started, string? finished, bool clear, bool valid) {
        var edit = Edit(shown: Shown() with { DatesKnown = true }) with {
            StartedOn = started,
            FinishedOn = finished,
            ClearStartedOn = clear
        };
        var problem = EntryEditor.Problem(edit, null, ProviderCapabilities.For(ApiName.AniList), new DateOnly(2025, 1, 1));
        Assert.That(problem == null, Is.EqualTo(valid));
    }

    [TestCase("2024-04-30", false)]
    [TestCase("2024-05-09", true)]
    public void KeepsTheUnknownDayOfAnExistingPartialDate(string finish, bool valid) {
        var edit = Edit(shown: Shown() with { DatesKnown = true, StartedOn = "2024-05" }) with { FinishedOn = finish };
        var problem = EntryEditor.Problem(edit, null, ProviderCapabilities.For(ApiName.AniList), new DateOnly(2025, 1, 1));
        Assert.That(problem == null, Is.EqualTo(valid));
    }

    [Test]
    public async Task AChangeToPartialDatePrecisionMakesTheEditStale() {
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 8, false, 0, 70, new TrackerDate(2024, 5, 9)));
        var outcome = await Save(Edit(shown: Shown() with { DatesKnown = true, StartedOn = "2024-05" }) with { FinishedOn = "2024-06-07" });
        var result = outcome.Results.Single();
        Assert.That(result.Result, Is.EqualTo(EditResultKind.Stale));
        Assert.That(result.Current?.StartedOn, Is.EqualTo("2024-05-09"));
        Assert.That(_tracker.Writes, Is.Empty);
    }

    [Test]
    public async Task LoweringProgressIsWrittenBecauseTheUserAskedForIt() {
        var outcome = await Save(Edit(progress: 3));

        Assert.That(outcome.Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
        Assert.That(_fixture.Match.Catalogue.Entries[A].List!.Progress, Is.EqualTo(3));
    }

    [Test]
    public async Task ProgressPastAKnownTotalIsRefused() {
        Assert.That(await Check(Edit(progress: 13)), Is.TypeOf<EditCheck.Invalid>());
    }

    [Test]
    public async Task AnEntryBeingRewatchedIsNotEditedSoItsRewatchIsNotEnded() {
        _fixture.Match.Catalogue.Add(B, 12, new ListState(TrackerStatus.Completed, 1, true, 1));

        Assert.That(await Check(Edit(entry: B, shown: Shown(TrackerStatus.Completed, 1, null) with { Rewatching = true }, status: TrackerStatus.Completed, progress: 1, score: 85)),
            Is.TypeOf<EditCheck.Invalid>());
    }

    [TestCase("start", false, 1, RewatchTransition.Start, true, 0)]
    [TestCase("continue", true, 0, RewatchTransition.Continue, true, 0)]
    [TestCase("finish", true, 12, RewatchTransition.Finish, false, 1)]
    [TestCase("stop", true, 12, RewatchTransition.Stop, false, 0)]
    public async Task RewatchActionsReachTheTracker(string action, bool active, int progress, RewatchTransition transition, bool after, int count) {
        var request = RewatchEdit(action, active, progress);
        var saved = await Save(request);

        Assert.That(saved.Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
        Assert.That(_store.ReadActions(saved.OperationId).Single().ConfirmedStatus, Is.EqualTo(after ? Status.Rewatching : Status.Completed), "for Sync History");
        Assert.That(_tracker.Writes.Single().Change, Is.EqualTo(new EntryChange(progress, TrackerStatus.Completed, transition)));
        Assert.That(_fixture.Match.Catalogue.Entries[A].List, Is.EqualTo(new ListState(TrackerStatus.Completed, progress, after, count, 70)));
    }

    private EntryEditContract RewatchEdit(string action, bool active, int progress, int total = 12) {
        int saved = active ? 4 : total;
        _fixture.Match.Catalogue.Add(A, total, new ListState(TrackerStatus.Completed, saved, active, 0, 70));
        return Edit(shown: Shown(TrackerStatus.Completed, saved) with { Rewatching = active, RewatchCount = 0 },
            status: TrackerStatus.Completed, progress: progress) with { Rewatch = action };
    }

    [TestCase("start", false, -1, 12)]
    [TestCase("start", false, 13, 12)]
    [TestCase("start", true, 1, 12)]
    [TestCase("continue", false, 3, 12)]
    [TestCase("continue", true, -1, 12)]
    [TestCase("finish", true, 3, 12)]
    [TestCase("stop", true, 13, 12)]
    [TestCase("stop", false, 12, 12)]
    [TestCase("Finish", true, 12, 12)]
    public async Task IneligibleRewatchActionsAreRejected(string action, bool active, int progress, int total) {
        Assert.That(await Check(RewatchEdit(action, active, progress, total)), Is.TypeOf<EditCheck.Invalid>());
        Assert.That(_tracker.Writes, Is.Empty);
    }

    [Test]
    public async Task FinishingAcceptsAnExplicitCountAndOtherEdits() {
        var request = RewatchEdit("finish", true, 12);
        var edit = request with { RewatchCount = 0, Score = 50, StartedOn = "2024-01-01", Shown = request.Shown with { DatesKnown = true } };

        Assert.That((await Save(edit)).Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
        var change = _tracker.Writes.Single().Change;
        Assert.That(change.RewatchCount, Is.Zero);
        Assert.That(change.Score, Is.EqualTo(50));
        Assert.That(change.DateEdit?.StartedOn, Is.EqualTo(new DateOnly(2024, 1, 1)));
    }

    [Test]
    public async Task ACountCanChangeWithoutStartingARewatch() {
        var request = RewatchEdit("start", false, 12) with { Rewatch = null, RewatchCount = 2 };

        Assert.That((await Save(request)).Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
        Assert.That(_tracker.Writes.Single().Change.Rewatch, Is.EqualTo(RewatchTransition.None));
        Assert.That(_fixture.Match.Catalogue.Entries[A].List?.RewatchCount, Is.EqualTo(2));
    }

    [Test]
    public async Task ChoosingPausedLeavesTheRewatchWithoutCountingIt() {
        var request = RewatchEdit("stop", true, 4) with { Status = TrackerStatus.OnHold };

        Assert.That((await Save(request)).Results.Single().Result, Is.EqualTo(EditResultKind.Saved));
        Assert.That(_fixture.Match.Catalogue.Entries[A].List, Is.EqualTo(new ListState(TrackerStatus.OnHold, 4, false, 0, 70)));
    }

    [TestCase(ApiName.AniList, false)]
    [TestCase(ApiName.Kitsu, false)]
    [TestCase(ApiName.Mal, true)]
    public void RewatchCountMakesTheSnapshotStaleWhenTheTrackerReportsIt(ApiName provider, bool matches) {
        var edit = RewatchEdit("finish", true, 12);
        var state = _fixture.Match.Catalogue.Entries[A];
        var changed = state with { List = new ListState(TrackerStatus.Completed, 4, true, 1, 70) };
        Assert.That(EntryEditor.Matches(changed, edit.Shown, ProviderCapabilities.For(provider)), Is.EqualTo(matches));
    }

    [Test]
    public async Task TwoQueuedFinishesAgainstTheSameRewatchCountItOnce() {
        var request = RewatchEdit("finish", true, 12);
        var ready = (EditCheck.Ready)await Check(request);
        var first = _runner.Enqueue(_fixture.Alice, OperationKind.Edit, ready.SeriesName, operation => _editor.Run(ready.Edits, operation))!;
        var second = _runner.Enqueue(_fixture.Alice, OperationKind.Edit, ready.SeriesName, operation => _editor.Run(ready.Edits, operation))!;
        await Task.WhenAll(first.Completion, second.Completion);

        var stale = EntryEditor.Results(_store.Read(second.OperationId)!, _store.ReadActions(second.OperationId)).Results.Single();
        Assert.That(stale.Result, Is.EqualTo(EditResultKind.Stale));
        Assert.That(stale.Current, Is.EqualTo(new ShownStateContract(TrackerStatus.Completed, 12, 70, DatesKnown: true, RewatchCount: 1)));
        Assert.That(_tracker.Writes, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AnUnknownTotalAcceptsAnyProgress() {
        _fixture.Match.Catalogue.Add(B, 0, new ListState(TrackerStatus.Watching, 2, false, 0));

        Assert.That(await Check(Edit(entry: B, shown: Shown(progress: 2, score: null), progress: 500)), Is.TypeOf<EditCheck.Ready>());
    }

    [Test]
    public async Task AnEntryOutsideTheUsersMatchesIsForbidden() {
        _fixture.Match.Catalogue.Add(999, 12, new ListState(TrackerStatus.Watching, 1, false, 0));

        Assert.That(await Check(Edit(entry: 999)), Is.TypeOf<EditCheck.Forbidden>());
    }

    [Test]
    public async Task ASeriesTheUserCannotSeeIsNotFound() {
        var hidden = _fixture.Items.Add(_fixture.Series with { Id = Guid.NewGuid() }, _fixture.Match.Bob.Id);

        Assert.That(await Check(hidden.Id, Edit()), Is.TypeOf<EditCheck.NotFound>());
    }

    [Test]
    public async Task AnUnlinkedTrackerIsRefused() {
        Assert.That(await Check(Edit(provider: ApiName.Kitsu)), Is.TypeOf<EditCheck.Invalid>());
    }

    [TestCase(0, false, TestName = "AScoreBelowTheScaleIsRefused")]
    [TestCase(101, false, TestName = "AScoreAboveTheScaleIsRefused")]
    [TestCase(50, true, TestName = "SettingAndClearingAScoreTogetherIsRefused")]
    public async Task ABadScoreIsRefused(int score, bool clear) {
        Assert.That(await Check(Edit(score: score, clear: clear)), Is.TypeOf<EditCheck.Invalid>());
    }

    [Test]
    public async Task ATrackerWithoutScoresSendsNoScore() {
        var annict = new CatalogueFake(ApiName.Annict);
        var writable = new WritableTracker(annict);
        _fixture.Match.Trackers.Link(_fixture.Alice, writable);
        var entry = new EntryRef(ApiName.Annict, 55, null);
        _fixture.Match.Automatic.Answer = new(new jellyfin_anidoki.Matching.Match(new jellyfin_anidoki.Matching.MatchScope(ApiName.Annict, _fixture.Match.Key),
            [new jellyfin_anidoki.Matching.MatchRange(1, 48, new jellyfin_anidoki.Matching.MatchTarget(entry, "Annict entry"), 1)], []), null);
        annict.Add(55, 48, new ListState(TrackerStatus.Watching, 1, false, null));

        var ready = (EditCheck.Ready)await Check(Edit(entry: 55, provider: ApiName.Annict, shown: Shown(progress: 1, score: 999), progress: 2, score: 80));
        await _editor.Edit(ready.Edits.Single(), NewOperation());

        Assert.That(writable.Writes.Single().Change.Score, Is.Null);
    }

    [TestCase(TrackerFailureKind.Unauthorized, "unauthorized")]
    [TestCase(TrackerFailureKind.RateLimited, "rate-limited")]
    [TestCase(TrackerFailureKind.Rejected, "rejected")]
    public async Task AFailedWriteSaysWhy(TrackerFailureKind kind, string failure) {
        _tracker.WriteFailure = kind;

        EditResultContract result = (await Save(Edit())).Results.Single();

        Assert.That(result.Result, Is.EqualTo(EditResultKind.Failed));
        Assert.That(result.Failure, Is.EqualTo(failure));
    }

    [Test]
    public async Task AWriteTheTrackerDidNotConfirmSaysSo() {
        _tracker.Unconfirmed = true;

        Assert.That((await Save(Edit())).Results.Single().Result, Is.EqualTo(EditResultKind.Unconfirmed));
    }

    [Test]
    public async Task EditsAppearInHistory() {
        await Save(Edit());

        var history = new HistoryReader(new jellyfin_anidoki.Storage.AniDokiDatabase(System.IO.Path.Combine(_fixture.Match.Directory, "anidoki.db")), TimeProvider.System);
        var entry = history.Read(_fixture.Alice, 0, 10).Entries.Single();
        Assert.That(entry.Trigger, Is.EqualTo("Edit"));
        Assert.That(entry.Title, Is.EqualTo("Long Show"));
        Assert.That(entry.Results.Single().Result, Is.EqualTo("Updated"));
    }

    private OperationContext NewOperation() {
        OperationContext? captured = null;
        _runner.Enqueue(_fixture.Alice, OperationKind.Edit, "x", operation => {
            captured = operation;
            return Task.CompletedTask;
        })!.Completion.GetAwaiter().GetResult();
        return captured!;
    }
}
