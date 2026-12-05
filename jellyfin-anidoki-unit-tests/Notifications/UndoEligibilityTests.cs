using System;
using System.Linq;
using System.Text.Json;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Notifications;

[TestFixture]
public class UndoEligibilityTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static EntryState Before(TrackerStatus status = TrackerStatus.Watching, int progress = 4, bool rewatching = false,
        ApiName provider = ApiName.AniList) =>
        new(new EntryRef(provider, 10, null), 12, new ListState(status, progress, rewatching, 0), Now);

    private static EntryChange Change(RewatchTransition rewatch = RewatchTransition.None) => new(5, TrackerStatus.Watching, rewatch);

    private static bool Allows(OperationKind kind = OperationKind.Playback, OutcomeKind outcome = OutcomeKind.Confirmed, bool meaningful = true,
        Status? confirmed = Status.Watching, EntryChange? change = null, EntryState? against = null, bool noChange = false, bool noAgainst = false) =>
        UndoEligibility.Allows(kind, outcome, meaningful, confirmed, noChange ? null : change ?? Change(), noAgainst ? null : against ?? Before());

    [TestCase(OperationKind.Playback)]
    [TestCase(OperationKind.WatchedToggle)]
    [TestCase(OperationKind.ConfirmedManual)]
    [TestCase(OperationKind.Retry)]
    public void AConfirmedWriteOverAListedEntryCanBeUndone(OperationKind kind) =>
        Assert.That(Allows(kind), Is.True);

    [TestCase(OperationKind.Edit)]
    [TestCase(OperationKind.SyncToTrackers)]
    [TestCase(OperationKind.SyncFromTrackers)]
    [TestCase(OperationKind.PreviewToTrackers)]
    public void OtherOperationsCannotBeUndone(OperationKind kind) =>
        Assert.That(Allows(kind), Is.False);

    [TestCase(OutcomeKind.NoChange)]
    [TestCase(OutcomeKind.Skipped)]
    [TestCase(OutcomeKind.Unresolved)]
    [TestCase(OutcomeKind.Failed)]
    [TestCase(OutcomeKind.Unconfirmed)]
    public void OnlyAConfirmedWriteCanBeUndone(OutcomeKind outcome) =>
        Assert.That(Allows(outcome: outcome), Is.False);

    [Test]
    public void AWriteThatChangedNothingCannotBeUndone() =>
        Assert.That(Allows(meaningful: false), Is.False);

    [Test]
    public void WithoutTheEntryAsReadThereIsNothingToRestore() =>
        Assert.That(Allows(noAgainst: true), Is.False);

    [Test]
    public void WithoutThePlannedChangeThereIsNothingToCompare() =>
        Assert.That(Allows(noChange: true), Is.False);

    [Test]
    public void AnEntryAddedByTheWriteIsNeverDeleted() {
        var notListed = new EntryState(new EntryRef(ApiName.AniList, 10, null), 12, null, Now);
        Assert.That(Allows(against: notListed), Is.False);
    }

    [Test]
    public void AnEntryBeingRewatchedIsLeftAlone() =>
        Assert.That(Allows(against: Before(TrackerStatus.Completed, 12, rewatching: true)), Is.False);

    [TestCase(RewatchTransition.Start)]
    [TestCase(RewatchTransition.Continue)]
    [TestCase(RewatchTransition.Finish)]
    public void AWriteThatChangedRewatchingCannotBeUndone(RewatchTransition rewatch) =>
        Assert.That(Allows(change: Change(rewatch)), Is.False);

    [Test]
    public void AWriteTheTrackerAcknowledgedAsARewatchCannotBeUndone() =>
        Assert.That(Allows(confirmed: Status.Rewatching), Is.False);

    [Test]
    public void AKitsuRewatchIsNotOfferedEitherWay() {
        Assert.That(Allows(against: Before(TrackerStatus.Completed, 12, rewatching: true, provider: ApiName.Kitsu)), Is.False);
        Assert.That(Allows(change: Change(RewatchTransition.Continue), against: Before(TrackerStatus.Completed, 12, provider: ApiName.Kitsu)), Is.False);
    }

    [Test]
    public void AWriteCanBeUndoneForADayAfterItsOperationFinished() {
        Assert.That(UndoEligibility.Within(Now - TimeSpan.FromHours(23) - TimeSpan.FromMinutes(59), Now), Is.True);
        Assert.That(UndoEligibility.Within(Now - TimeSpan.FromHours(24), Now), Is.False);
        Assert.That(UndoEligibility.Within(null, Now), Is.False, "an unfinished operation is not undone");
    }

    [Test]
    public void TheCollectorMarksAnUndoableWriteForTheToastAndKeepsHistoryAsRecorded() {
        ProviderWriteOutcome? stored = null;
        var collector = new PlaybackOutcomeCollector((outcome, _) => stored = outcome, OperationKind.Playback);
        var write = new ProviderWriteOutcome(ApiName.AniList, "10", "Anime", OutcomeKind.Confirmed, 5, Status.Watching, false, "progress", true);

        collector.Record(write, new OutcomeDetail(null, 5, 5, null, null, Change(), Before()));

        Assert.That(collector.Outcomes.Single().Undoable, Is.True);
        Assert.That(stored, Is.EqualTo(write), "history gets the outcome as recorded");
    }

    [Test]
    public void ACollectorWithoutAnOperationKindMarksNothing() {
        var collector = new PlaybackOutcomeCollector();
        collector.Record(new ProviderWriteOutcome(ApiName.AniList, "10", "Anime", OutcomeKind.Confirmed, 5, Status.Watching, false, "progress", true),
            new OutcomeDetail(null, 5, 5, null, null, Change(), Before()));
        Assert.That(collector.Outcomes.Single().Undoable, Is.False);
    }

    [Test]
    public void TheToastSaysUndoableOnlyWhenItIs() {
        var undoable = new ProviderWriteOutcome(ApiName.AniList, "10", "Anime", OutcomeKind.Confirmed, 5, Status.Watching, false, "progress", true, Undoable: true);
        var plain = undoable with { Provider = ApiName.Kitsu, TargetId = "20", Undoable = false };
        var item = new NotificationEvent(Guid.NewGuid(), Guid.NewGuid(), 1, Now, Guid.NewGuid(), "session", Guid.NewGuid(), "Anime", 5, false, [undoable, plain]);

        JsonElement[] outcomes = JsonSerializer.SerializeToElement(PublicNotificationEvent.From(item)).GetProperty("outcomes").EnumerateArray().ToArray();

        Assert.That(outcomes[0].GetProperty("undoable").GetBoolean(), Is.True);
        Assert.That(outcomes[1].TryGetProperty("undoable", out _), Is.False, "a line that cannot be undone serialises as before");
    }
}
