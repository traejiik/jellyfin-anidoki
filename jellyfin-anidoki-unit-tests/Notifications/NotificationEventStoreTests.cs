using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Mal;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Notifications;

[TestFixture]
public class NotificationEventStoreTests {
    private DateTimeOffset _now;
    private NotificationEventStore _store = null!;
    private readonly Guid _user = Guid.NewGuid();
    [SetUp] public void Setup() { _now = DateTimeOffset.UtcNow; _store = new(() => _now); }
    private NotificationEvent Event(Guid? operation = null) => new(Guid.NewGuid(), operation ?? Guid.NewGuid(), 0, _now, _user, "session", Guid.NewGuid(), "Title", 3, false,
        [new(ApiName.AniList, "1", "Title", OutcomeKind.Confirmed, 3, Status.Watching, false, "progress", true)]);
    [Test]
    public void FirstReadStartsAtTailWithoutReplayingOldEvents() {
        _store.Publish(Event());
        var first = _store.Read(_user, "session", null);
        Assert.That(first.Events, Is.Empty);
        _store.Publish(Event());
        Assert.That(_store.Read(_user, "session", first.Cursor).Events, Has.Length.EqualTo(1));
    }
    [Test]
    public void ReadsAreNonDestructiveAndIsolatedByBothUserAndSession() {
        var cursor = _store.Read(_user, "session", null).Cursor;
        _store.Publish(Event());
        Assert.That(_store.Read(_user, "session", cursor).Events, Has.Length.EqualTo(1));
        Assert.That(_store.Read(_user, "session", cursor).Events, Has.Length.EqualTo(1));
        Assert.That(_store.Read(Guid.NewGuid(), "session", cursor).Events, Is.Empty);
        Assert.That(_store.Read(_user, "elsewhere", cursor).Events, Is.Empty);
    }
    [Test]
    public void DuplicateOperationPublishesExactlyOnce() {
        var cursor = _store.Read(_user, "session", null).Cursor;
        var item = Event();
        _store.Publish(item);
        _store.Publish(item with { EventId = Guid.NewGuid() });
        Assert.That(_store.Read(_user, "session", cursor).Events, Has.Length.EqualTo(1));
    }
    [Test]
    public void ExpiredEventsAreNotReplayed() {
        var cursor = _store.Read(_user, "session", null).Cursor;
        _store.Publish(Event());
        _now += TimeSpan.FromMinutes(2);
        Assert.That(_store.Read(_user, "session", cursor).Events, Is.Empty);
    }
    [Test]
    public void InvalidFutureAndRestartCursorsResetToTail() {
        _store.Publish(Event());
        foreach (var cursor in new[] { "bad", Guid.NewGuid() + ":1", _store.Read(_user, "session", null).Cursor.Split(':')[0] + ":99999" }) { var response = _store.Read(_user, "session", cursor); Assert.That(response.Reset, Is.True); Assert.That(response.Events, Is.Empty); }
    }
    [Test]
    public void SessionOverflowRetainsOnlyNewestHundredAndResetsTooOldCursor() {
        var cursor = _store.Read(_user, "session", null).Cursor;
        for (int i = 0; i < 110; i++)
            _store.Publish(Event());
        Assert.That(_store.Count, Is.EqualTo(100));
        Assert.That(_store.Read(_user, "session", cursor).Reset, Is.True);
    }
    [Test]
    public void GlobalAndPartitionLimitsHoldUnderConcurrentPublishing() {
        Parallel.For(0, 3000, i => _store.Publish(Event() with { SessionId = "session" + i % 300 }));
        Assert.That(_store.Count, Is.LessThanOrEqualTo(2048));
        Assert.That(_store.PartitionCount, Is.LessThanOrEqualTo(256));
    }
    [Test]
    public void LargeAggregateRetainsLateMeaningfulConfirmationAndUnconfirmedProvider() {
        var cursor = _store.Read(_user, "session", null).Cursor;
        var item = Event();
        var skips = Enumerable.Range(0, 30).Select(i => item.ProviderOutcomes[0] with { TargetId = i.ToString(), Kind = OutcomeKind.Skipped, Step = "rewatch-disabled", MeaningfulChange = false }).ToArray();
        var confirmation = item.ProviderOutcomes[0] with { TargetId = "confirmed-last" };
        var failed = confirmation with { Provider = ApiName.Mal, Kind = OutcomeKind.Unconfirmed, MeaningfulChange = false };
        _store.Publish(item with { ProviderOutcomes = [.. skips, confirmation, failed] });
        var result = _store.Read(_user, "session", cursor).Events.Single();
        Assert.That(result.Outcomes, Has.Length.LessThanOrEqualTo(24));
        Assert.That(result.Outcomes.Any(o => o.Kind == "Confirmed" && o.MeaningfulChange), Is.True);
        Assert.That(result.Outcomes.Any(o => o.Provider == "Mal" && o.Kind == "Unconfirmed"), Is.True);
        Assert.That(result.Summarized, Is.True);
    }
    [Test]
    public void PublicationCopiesAndBoundsPayloadAndDropsSilentResults() {
        var cursor = _store.Read(_user, "session", null).Cursor;
        var item = Event();
        var confirmed = item.ProviderOutcomes[0];
        _store.Publish(item with { ProviderOutcomes = [] });
        _store.Publish(item with { OperationId = Guid.NewGuid(), ProviderOutcomes = [confirmed with { Kind = OutcomeKind.NoChange, Step = "already-watched", MeaningfulChange = false }] });
        _store.Publish(item with { OperationId = Guid.NewGuid(), ProviderOutcomes = [confirmed with { Kind = OutcomeKind.Skipped, Step = "match-ignored", MeaningfulChange = false }] });
        Assert.That(_store.Count, Is.Zero);
        var outcomes = Enumerable.Repeat(item.ProviderOutcomes[0] with { TargetTitle = new string('x', 400) }, 40).ToArray();
        _store.Publish(item with { SourceTitle = new string('x', 400), ProviderOutcomes = outcomes });
        outcomes[0] = outcomes[0] with { Kind = OutcomeKind.Failed };
        var read = _store.Read(_user, "session", cursor).Events.Single();
        Assert.That(read.SourceTitle, Has.Length.EqualTo(256));
        Assert.That(read.Outcomes, Has.Length.LessThanOrEqualTo(24));
        Assert.That(read.Outcomes[0].Kind, Is.EqualTo("Confirmed"));
        Assert.That(read.Summarized, Is.True);
        Assert.That(read.Attention, Is.False);
        _store.Publish(item with { OperationId = Guid.NewGuid(), ProviderOutcomes = [confirmed with { Kind = OutcomeKind.Unresolved, Step = "resolve", MeaningfulChange = false }] });
        var attention = _store.Read(_user, "session", cursor).Events.Last();
        Assert.That(attention.Attention, Is.True);
        Assert.That(attention.Outcomes.Single().Kind, Is.EqualTo("Unresolved"));
    }
    [Test]
    public void AttentionEventKeepsOnlyShownOutcomes() {
        var cursor = _store.Read(_user, "session", null).Cursor;
        var item = Event();
        var noChange = item.ProviderOutcomes[0] with { Kind = OutcomeKind.NoChange, Step = "already-watched", MeaningfulChange = false };
        var unresolved = noChange with { Provider = ApiName.Kitsu, TargetId = "", Kind = OutcomeKind.Unresolved, Step = "resolve", Reason = "past-entry-end" };
        _store.Publish(item with { ProviderOutcomes = [noChange, unresolved] });
        var read = _store.Read(_user, "session", cursor).Events.Single();
        Assert.That(read.Attention, Is.True);
        Assert.That(read.Outcomes.Select(o => (o.Provider, o.Kind, o.Reason)), Is.EqualTo(new[] { ("Kitsu", "Unresolved", (string?)"past-entry-end") }));
    }
    [Test]
    public void AttentionOperationIsPublishedOnce() {
        var cursor = _store.Read(_user, "session", null).Cursor;
        var item = Event();
        item = item with { ProviderOutcomes = [item.ProviderOutcomes[0] with { Kind = OutcomeKind.Failed, Step = "transient", MeaningfulChange = false }] };
        _store.Publish(item);
        _store.Publish(item with { EventId = Guid.NewGuid() });
        Assert.That(_store.Read(_user, "session", cursor).Events, Has.Length.EqualTo(1));
    }
    [Test]
    public void ConfirmedEventJsonKeepsTheTwoPointTwoShape() {
        var json = JsonSerializer.SerializeToElement(PublicNotificationEvent.From(Event()));
        Assert.That(json.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] {
            "eventId", "operationId", "createdUtc", "sourceItemId", "sourceTitle", "sourceEpisode", "isMovie", "outcomes", "summarized" }));
        Assert.That(json.GetProperty("outcomes")[0].EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] {
            "provider", "targetId", "targetTitle", "kind", "progress", "status", "statusOnly", "step", "meaningfulChange" }));
    }
    [Test]
    public void AttentionEventJsonNamesItselfAndItsReason() {
        var item = Event();
        item = item with { Attention = true, ProviderOutcomes = [item.ProviderOutcomes[0] with { Kind = OutcomeKind.Unresolved, Reason = "not-found" }] };
        var json = JsonSerializer.SerializeToElement(PublicNotificationEvent.From(item));
        Assert.That(json.GetProperty("attention").GetBoolean(), Is.True);
        Assert.That(json.GetProperty("outcomes")[0].GetProperty("reason").GetString(), Is.EqualTo("not-found"));
    }
    [TestCase("no-cour-covers-episode", "no-cour-covers-episode")]
    [TestCase("Free text, with spaces", null)]
    [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null)]
    [TestCase("", null)]
    [TestCase("not-found\n", null)]
    [TestCase(null, null)]
    public void ReasonIsACodeOrNothing(string? reason, string? expected) {
        var item = Event();
        item = item with { ProviderOutcomes = [item.ProviderOutcomes[0] with { Reason = reason! }] };
        Assert.That(PublicNotificationEvent.ReasonCode(reason), Is.EqualTo(expected));
        Assert.That(PublicNotificationEvent.From(item).Outcomes.Single().Reason, Is.EqualTo(expected));
    }

    [Test]
    public void AReadByTheSessionThatPlayedMarksTheToastSeen() {
        var operation = Guid.NewGuid();
        var cursor = _store.Read(_user, "session", null).Cursor;
        _store.Publish(Event(operation));
        Assert.That(_store.WasSeen(_user, operation), Is.False, "published is not seen");

        _store.Read(_user, "session", cursor);

        Assert.That(_store.WasSeen(_user, operation), Is.True);
        Assert.That(_store.WasSeen(Guid.NewGuid(), operation), Is.False, "another user");
    }

    [Test]
    public void AReadByAnotherSessionOrWithToastsOffSeesNothing() {
        var operation = Guid.NewGuid();
        var cursor = _store.Read(_user, "session", null).Cursor;
        _store.Publish(Event(operation));

        _store.Read(_user, "elsewhere", cursor);
        _store.Read(_user, "session", cursor, enabled: false);

        Assert.That(_store.WasSeen(_user, operation), Is.False);
    }

    [Test]
    public void ASeenMarkLastsAsLongAsTheEvent() {
        var operation = Guid.NewGuid();
        var cursor = _store.Read(_user, "session", null).Cursor;
        _store.Publish(Event(operation));
        _store.Read(_user, "session", cursor);

        _now += NotificationEventStore.Lifetime - TimeSpan.FromSeconds(1);
        Assert.That(_store.WasSeen(_user, operation), Is.True);
        _now += TimeSpan.FromSeconds(1);
        Assert.That(_store.WasSeen(_user, operation), Is.False);
    }
}
