using System;
using System.IO;
using System.Linq;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Kitsu;
using jellyfin_anidoki_unit_tests.Trackers.Simkl;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Operations;

/// <summary>D7: a user's recent updates, with each retry folded into the update it followed, and each tracker's last update.</summary>
[TestFixture]
public class HistoryReaderTests {
    private static readonly DateTimeOffset Start = new(2026, 11, 22, 20, 0, 0, TimeSpan.Zero);
    private string _directory = null!;
    private MutableTime _clock = null!;
    private AniDokiDatabase _database = null!;
    private OperationStore _store = null!;
    private HistoryReader _history = null!;
    private readonly Guid _user = Guid.NewGuid();

    [SetUp]
    public void SetUp() {
        _directory = NewDirectory();
        _clock = new MutableTime(Start);
        _database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        _store = new OperationStore(_database, _clock);
        _history = new HistoryReader(_database, _clock);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    private static ProviderWriteOutcome Result(OutcomeKind kind, string step = "progress", ApiName provider = ApiName.AniList, bool meaningful = true) =>
        new(provider, "500", "Fixture Show", kind, null, null, false, step, kind == OutcomeKind.Confirmed && meaningful);

    /// <summary>Records one finished operation, ten minutes after the last, and returns its ID.</summary>
    private Guid Ran(OperationKind kind, params ProviderWriteOutcome[] results) =>
        Ran(kind, "Fixture Show · episode 5", null, null, results);

    private Guid Ran(OperationKind kind, string source, int? attempt, Guid? retryOf, params ProviderWriteOutcome[] results) =>
        Recorded(kind, source, attempt, retryOf, results.Select(result => (result, (OutcomeDetail?)null)).ToArray());

    private Guid Recorded(OperationKind kind, int? attempt, Guid? retryOf, params (ProviderWriteOutcome Outcome, OutcomeDetail? Detail)[] actions) =>
        Recorded(kind, "Fixture Show · episode 5", attempt, retryOf, actions);

    private Guid Recorded(OperationKind kind, string source, int? attempt, Guid? retryOf, params (ProviderWriteOutcome Outcome, OutcomeDetail? Detail)[] actions) {
        _clock.Now += TimeSpan.FromMinutes(10);
        Guid id = Guid.NewGuid();
        _store.Create(id, _user, kind, source, retryAttempt: attempt, retryOf: retryOf);
        for (int index = 0; index < actions.Length; index++)
            _store.AddAction(id, index + 1, actions[index].Outcome, actions[index].Detail);
        _store.Finish(id, OperationStates.FromOutcomes(actions.Select(action => action.Outcome).ToArray()), null);
        return id;
    }

    /// <summary>A confirmed, meaningful write to <paramref name="target"/> over a listed entry, recorded as the planner records it.</summary>
    private static (ProviderWriteOutcome, OutcomeDetail?) Write(string target, ApiName provider = ApiName.AniList, bool rewatching = false) {
        var before = new EntryState(new EntryRef(provider, int.Parse(target, System.Globalization.CultureInfo.InvariantCulture), null), 12,
            new ListState(TrackerStatus.Watching, 4, rewatching, 0), Start);
        return (new ProviderWriteOutcome(provider, target, "Fixture Show", OutcomeKind.Confirmed, 5, Status.Watching, false, "progress", true),
            new OutcomeDetail(null, 5, 5, null, null, new EntryChange(5, TrackerStatus.Watching), before));
    }

    private Guid Retried(Guid previous, int attempt, params ProviderWriteOutcome[] results) =>
        Ran(OperationKind.Retry, "Fixture Show · episode 5", attempt, previous, results);

    /// <summary>Queues a retry for <paramref name="provider"/> after <paramref name="lastOperation"/>, and returns the row's ID.</summary>
    private Guid Pending(ApiName provider, Guid lastOperation) {
        Guid id = Guid.NewGuid();
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO retries (id, user_id, provider, source_item, series_key, trigger, attempt, due_utc, last_operation_id, last_step)
            VALUES ($id, $user, $provider, $item, 'season', 'Playback', 1, 'later', $operation, 'rate-limited')
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$user", _user.ToString("D"));
        command.Parameters.AddWithValue("$provider", provider.ToString());
        command.Parameters.AddWithValue("$item", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$operation", lastOperation.ToString("D"));
        command.ExecuteNonQuery();
        return id;
    }

    private HistoryEntry Only() => _history.Read(_user, 0, 10).Entries.Single();

    private static string Line(HistoryEntry entry, ApiName provider = ApiName.AniList) =>
        entry.Results.Single(result => result.Provider == provider.ToString()).Result;

    // What is listed

    [Test]
    public void TheAdminsHistoryListsEveryUsersUpdatesWithTheirUser() {
        Guid mine = Ran(OperationKind.Playback, Result(OutcomeKind.Confirmed));
        _clock.Now += TimeSpan.FromMinutes(10);
        Guid other = Guid.NewGuid(), theirs = Guid.NewGuid();
        _store.Create(theirs, other, OperationKind.Playback, "Other Show · episode 2");
        _store.AddAction(theirs, 1, Result(OutcomeKind.Confirmed));
        _store.Finish(theirs, OperationStates.FromOutcomes([Result(OutcomeKind.Confirmed)]), null);

        var everyone = _history.Read(null, 0, 10).Entries;
        Assert.That(everyone.Select(entry => (entry.OperationId, entry.UserId, entry.Title)),
            Is.EqualTo(new[] { (theirs, other, "Other Show"), (mine, _user, "Fixture Show") }), "newest first, each with its user");
        Assert.That(_history.Read(_user, 0, 10).Entries.Select(entry => entry.OperationId), Is.EqualTo(new[] { mine }), "one user's stays theirs");
        Assert.That(_history.Read(null, 0, 1), Has.Property(nameof(HistoryPage.Total)).EqualTo(2).And.Property(nameof(HistoryPage.More)).True, "the total counts every page");
    }

    [Test]
    public void NothingRecordedIsAnEmptyPage() {
        var page = _history.Read(_user, 0, 10);

        Assert.That(page.Entries, Is.Empty);
        Assert.That(page.More, Is.False);
    }

    [Test]
    public void PlaybackWatchedMarksConfirmedMarksAndEditsAreListedButManualSyncsAndPreviewsAreNot() {
        Ran(OperationKind.Playback, Result(OutcomeKind.Confirmed));
        Ran(OperationKind.WatchedToggle, Result(OutcomeKind.Confirmed));
        Ran(OperationKind.ConfirmedManual, Result(OutcomeKind.Confirmed));
        Ran(OperationKind.SyncToTrackers, Result(OutcomeKind.Confirmed));
        Ran(OperationKind.SyncFromTrackers, Result(OutcomeKind.Confirmed));
        Ran(OperationKind.PreviewToTrackers);
        Ran(OperationKind.ResolutionCheck);
        Ran(OperationKind.Edit, Result(OutcomeKind.Confirmed));

        Assert.That(_history.Read(_user, 0, 10).Entries.Select(entry => entry.Trigger),
            Is.EqualTo(new[] { "Edit", "ConfirmedManual", "WatchedToggle", "Playback" }));
    }

    [Test]
    public void AnUpdateStillRunningIsNotListed() {
        _store.Create(Guid.NewGuid(), _user, OperationKind.Playback, "Fixture Show · episode 6");

        Assert.That(_history.Read(_user, 0, 10).Entries, Is.Empty);
    }

    [Test]
    public void AnotherUsersUpdatesNeverAppear() {
        _store.Create(Guid.NewGuid(), Guid.NewGuid(), OperationKind.Playback, "Someone Else · episode 1");

        Assert.That(_history.Read(_user, 0, 10).Entries, Is.Empty);
    }

    [Test]
    public void UpdatesOlderThanRetentionAreNotListed() {
        Ran(OperationKind.Playback, Result(OutcomeKind.Confirmed));
        _clock.Now += OperationRunner.Retention + TimeSpan.FromMinutes(1);

        Assert.That(_history.Read(_user, 0, 10).Entries, Is.Empty);
    }

    [Test]
    public void PagesRunNewestFirstUpToFifty() {
        for (int episode = 1; episode <= 55; episode++)
            Ran(OperationKind.Playback, $"Fixture Show · episode {episode}", null, null, Result(OutcomeKind.Confirmed));

        var first = _history.Read(_user, 0, 10);
        var last = _history.Read(_user, 40, 10);

        Assert.That(first.Entries.Select(entry => entry.Episode), Is.EqualTo(Enumerable.Range(46, 10).Reverse().Cast<int?>()));
        Assert.That(first.More, Is.True);
        Assert.That(last.Entries.Select(entry => entry.Episode), Is.EqualTo(Enumerable.Range(6, 10).Reverse().Cast<int?>()));
        Assert.That(last.More, Is.False);
    }

    [Test]
    public void TitleAndEpisodeComeFromTheSourceLabel() {
        Ran(OperationKind.Playback, "Frieren · episode 12", null, null, Result(OutcomeKind.Confirmed));
        Ran(OperationKind.Playback, "Your Name", null, null, Result(OutcomeKind.Confirmed));

        var entries = _history.Read(_user, 0, 10).Entries;

        Assert.That((entries[1].Title, entries[1].Episode), Is.EqualTo(("Frieren", (int?)12)));
        Assert.That((entries[0].Title, entries[0].Episode), Is.EqualTo(("Your Name", (int?)null)));
    }

    // Each tracker's line

    [Test]
    public void AnUpdateThatChangedNothingHasNoLines() {
        Ran(OperationKind.Playback, Result(OutcomeKind.NoChange, "already-watched"), Result(OutcomeKind.Confirmed, provider: ApiName.Kitsu, meaningful: false));

        Assert.That(Only().Results, Is.Empty);
    }

    [TestCase(OutcomeKind.Confirmed, "progress", "Updated")]
    [TestCase(OutcomeKind.Skipped, "plan-to-watch-only", "Skipped")]
    [TestCase(OutcomeKind.Unresolved, "resolve", "Unresolved")]
    [TestCase(OutcomeKind.Unconfirmed, "verify", "Unconfirmed")]
    [TestCase(OutcomeKind.Failed, "unauthorized", "NeedsSignIn")]
    [TestCase(OutcomeKind.Failed, "rejected", "Failed")]
    public void EachResultHasItsLine(OutcomeKind kind, string step, string expected) {
        Ran(OperationKind.Playback, Result(kind, step));

        Assert.That(Line(Only()), Is.EqualTo(expected));
    }

    [Test]
    public void ASkipKeepsThePlannersReason() {
        Ran(OperationKind.Playback, Result(OutcomeKind.Skipped, "plan-to-watch-only"));

        Assert.That(Only().Results.Single().Step, Is.EqualTo("plan-to-watch-only"));
    }

    [Test]
    public void LinesFollowTheTrackerOrder() {
        Ran(OperationKind.Playback, Result(OutcomeKind.Confirmed, provider: ApiName.Simkl), Result(OutcomeKind.Confirmed, provider: ApiName.AniList),
            Result(OutcomeKind.Confirmed, provider: ApiName.Kitsu));

        Assert.That(Only().Results.Select(result => result.Provider), Is.EqualTo(new[] { "AniList", "Kitsu", "Simkl" }));
    }

    [Test]
    public void OneTrackerWithSeveralEntriesShowsItsMostPressingResult() {
        Ran(OperationKind.Playback, Result(OutcomeKind.Confirmed), Result(OutcomeKind.Failed, "unauthorized"));

        Assert.That(Line(Only()), Is.EqualTo("NeedsSignIn"));
    }

    // Retries

    [Test]
    public void AFailureWithAPendingRetryIsRetrying() {
        Guid original = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "rate-limited"));
        Pending(ApiName.AniList, original);

        Assert.That(Line(Only()), Is.EqualTo("Retrying"));
    }

    // Undo (Phase 8 D10)

    [Test]
    public void AnUpdatedLineCarriesItsOperationAndTargets() {
        Guid update = Recorded(OperationKind.Playback, null, null, Write("500"));

        Assert.That(Only().Results.Single().Undo, Is.EqualTo(new HistoryUndo(update, ["500"])).Using<HistoryUndo>(SameUndo));
    }

    [Test]
    public void AnUpdateFromARetryIsUndoneThroughTheRetry() {
        Guid original = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "transient"));
        Guid retry = Recorded(OperationKind.Retry, 1, original, Write("500"));

        var line = Only().Results.Single();

        Assert.That(line.Result, Is.EqualTo("Updated"));
        Assert.That(line.Undo?.OperationId, Is.EqualTo(retry));
    }

    [Test]
    public void OnlyUndoableWritesAreTargeted() {
        Recorded(OperationKind.Playback, null, null, Write("500", rewatching: true), Write("501"));

        Assert.That(Only().Results.Single().Undo?.Targets, Is.EqualTo(new[] { "501" }));
    }

    [Test]
    public void NoUndoAfterADay() {
        Recorded(OperationKind.Playback, null, null, Write("500"));

        _clock.Now += UndoEligibility.Window - TimeSpan.FromMinutes(1);
        Assert.That(Only().Results.Single().Undo, Is.Not.Null);
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.That(Only().Results.Single().Undo, Is.Null);
    }

    [Test]
    public void NoUndoOnEditsSkipsFailuresOrRetryingLines() {
        Recorded(OperationKind.Edit, null, null, Write("500"));
        Ran(OperationKind.Playback, Result(OutcomeKind.Skipped, "plan-to-watch-only"));
        Guid failed = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "transient"));
        Pending(ApiName.AniList, failed);

        var lines = _history.Read(_user, 0, 10).Entries.SelectMany(entry => entry.Results).ToList();

        Assert.That(lines.Select(line => line.Result), Is.EquivalentTo(new[] { "Updated", "Skipped", "Retrying" }));
        Assert.That(lines.Select(line => line.Undo), Is.All.Null);
    }

    [Test]
    public void NoUndoWhenTheLineHasMoreThanTheRouteTakes() {
        Recorded(OperationKind.Playback, null, null, Enumerable.Range(500, ProgressUndo.MaxTargets + 1).Select(id => Write(id.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray());

        Assert.That(Only().Results.Single().Undo, Is.Null);
    }

    [TestCase("planned_change")]
    [TestCase("planned_against")]
    public void AnUnreadableStoredWriteGetsNoUndoInsteadOfBreakingHistory(string column) {
        Guid update = Recorded(OperationKind.Playback, null, null, Write("500"));
        using (var connection = _database.Open()) {
            using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE operation_actions SET {column} = '{{\"Progress\": \"not a number\"' WHERE operation_id = $id";
            command.Parameters.AddWithValue("$id", update.ToString("D"));
            command.ExecuteNonQuery();
        }

        var line = Only().Results.Single();

        Assert.That(line.Result, Is.EqualTo("Updated"));
        Assert.That(line.Undo, Is.Null);
    }

    private static bool SameUndo(HistoryUndo left, HistoryUndo right) => left.OperationId == right.OperationId && left.Targets.SequenceEqual(right.Targets);

    [Test]
    public void ARetryingLineCarriesItsRetryId() {
        Guid original = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "rate-limited"));
        Guid retry = Pending(ApiName.AniList, original);

        Assert.That(Only().Results.Single().RetryId, Is.EqualTo(retry));
    }

    [Test]
    public void ARetryStillRunningCarriesTheSameRetryId() {
        Guid original = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "rate-limited"));
        Guid running = Guid.NewGuid();
        _store.Create(running, _user, OperationKind.Retry, "Fixture Show · episode 5", retryAttempt: 1, retryOf: original);
        Guid retry = Pending(ApiName.AniList, running);

        Assert.That(Only().Results.Single().RetryId, Is.EqualTo(retry));
    }

    [Test]
    public void LinesThatAreNotRetryingHaveNoRetryId() {
        Guid original = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "transient"), Result(OutcomeKind.Confirmed, provider: ApiName.Kitsu),
            Result(OutcomeKind.Failed, "transient", ApiName.Mal));
        Guid previous = original;
        for (int attempt = 1; attempt <= RetryQueue.MaxAttempts; attempt++)
            previous = Retried(previous, attempt, Result(OutcomeKind.Failed, "transient"));
        Pending(ApiName.Simkl, original);

        var entry = Only();

        Assert.That(entry.Results.Select(result => (result.Provider, result.Result, result.RetryId)),
            Is.EqualTo(new[] { ("Mal", "Failed", (Guid?)null), ("AniList", "GaveUp", (Guid?)null), ("Kitsu", "Updated", (Guid?)null) }));
    }

    [Test]
    public void ARetryIsFoldedIntoTheUpdateItFollowedAndCountsItsTry() {
        Guid original = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "transient"), Result(OutcomeKind.Confirmed, provider: ApiName.Kitsu));
        Retried(original, 1, Result(OutcomeKind.Confirmed));

        var entry = Only();

        Assert.That(entry.OperationId, Is.EqualTo(original));
        Assert.That(entry.Trigger, Is.EqualTo("Playback"));
        Assert.That(entry.Results.Select(result => (result.Provider, result.Result, result.Try)),
            Is.EqualTo(new[] { ("AniList", "Updated", (int?)2), ("Kitsu", "Updated", (int?)null) }));
    }

    [Test]
    public void ARetryStillRunningKeepsTheLineRetrying() {
        Guid original = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "rate-limited"));
        Guid running = Guid.NewGuid();
        _store.Create(running, _user, OperationKind.Retry, "Fixture Show · episode 5", retryAttempt: 1, retryOf: original);
        Pending(ApiName.AniList, running);

        Assert.That(Line(Only()), Is.EqualTo("Retrying"));
    }

    [Test]
    public void TheFourthFailedRetryGivesUp() {
        Guid previous = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "rate-limited"));
        for (int attempt = 1; attempt <= RetryQueue.MaxAttempts; attempt++)
            previous = Retried(previous, attempt, Result(OutcomeKind.Failed, "rate-limited"));

        Assert.That(Line(Only()), Is.EqualTo("GaveUp"));
    }

    [Test]
    public void ARetryThatFoundNothingToChangeClearsTheLine() {
        Guid original = Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "transient"));
        Retried(original, 1, Result(OutcomeKind.NoChange, "already-watched"));

        Assert.That(Only().Results, Is.Empty);
    }

    [Test]
    public void AFailureWhoseRetryWasReplacedReadsFailed() {
        Ran(OperationKind.Playback, Result(OutcomeKind.Failed, "rate-limited"));
        Guid newer = Ran(OperationKind.Playback, "Fixture Show · episode 6", null, null, Result(OutcomeKind.Failed, "rate-limited"));
        Pending(ApiName.AniList, newer);

        var entries = _history.Read(_user, 0, 10).Entries;

        Assert.That(entries.Select(entry => Line(entry)), Is.EqualTo(new[] { "Retrying", "Failed" }));
    }

    [Test]
    public void ARetryWhoseUpdateIsGoneShowsAsARetry() {
        Retried(Guid.NewGuid(), 2, Result(OutcomeKind.Confirmed));

        var entry = Only();

        Assert.That(entry.Trigger, Is.EqualTo("Retry"));
        Assert.That(entry.Results.Single().Try, Is.EqualTo(3));
    }

    // Last update

    [Test]
    public void LastUpdateIsTheNewestChangeEachTrackerConfirmed() {
        Ran(OperationKind.Playback, Result(OutcomeKind.Confirmed));
        DateTimeOffset aniList = _clock.Now;
        Ran(OperationKind.SyncToTrackers, Result(OutcomeKind.Confirmed, provider: ApiName.Kitsu));
        DateTimeOffset kitsu = _clock.Now;
        Ran(OperationKind.Playback, Result(OutcomeKind.NoChange, "already-watched"), Result(OutcomeKind.Failed, "transient", ApiName.Kitsu));

        var activity = _history.Activity(_user, []).Single();

        Assert.That(activity.LastUpdateUtc, Is.EqualTo(kitsu));
        Assert.That(activity.Trackers.Select(tracker => (tracker.Provider, tracker.LastUpdateUtc)),
            Is.EqualTo(new[] { ("AniList", (DateTimeOffset?)aniList), ("Kitsu", (DateTimeOffset?)kitsu) }));
    }

    [Test]
    public void AUserWithNothingRecordedHasNoLastUpdate() {
        var activity = _history.Activity(_user, []).Single();

        Assert.That(activity.LastUpdateUtc, Is.Null);
        Assert.That(activity.Trackers, Is.Empty);
    }

    [Test]
    public void AttentionIsReportedWithTheTracker() {
        var attention = new Attention(_user, ApiName.Kitsu, AttentionKind.SignInRejected, Start, "unauthorized");

        var tracker = _history.Activity(_user, [attention]).Single().Trackers.Single();

        Assert.That(tracker.Provider, Is.EqualTo("Kitsu"));
        Assert.That(tracker.LastUpdateUtc, Is.Null);
        Assert.That(tracker.Attention, Is.EqualTo(new AttentionView("SignInRejected", Start, "unauthorized")));
    }

    [Test]
    public void EveryonesActivityListsEachUser() {
        Ran(OperationKind.Playback, Result(OutcomeKind.Confirmed));
        Guid other = Guid.NewGuid();
        _store.Create(Guid.NewGuid(), other, OperationKind.Playback, "x");

        Assert.That(_history.Activity(null, []).Select(activity => activity.UserId), Is.EqualTo(new[] { _user }));
    }
}
