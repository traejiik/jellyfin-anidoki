using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Annict;
using jellyfin_anidoki_unit_tests.Trackers.Mal;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Notifications;

public class PlaybackOutcomeCollectorTests {
    private static Anime Target(string title = "Mapped season") => new() {
        Id = 10,
        Title = title,
        MyListStatus = new MyListStatus { NumEpisodesWatched = 0, Status = Status.Watching }
    };
    private static UpdateAnimeStatusResponse Receipt(int progress = 1, Status status = Status.Watching) =>
        new() { NumEpisodesWatched = progress, Status = status };

    [Test]
    public async Task ObserveWriteCallsDelegateOnceAndReturnsOriginalReceipt() {
        var collector = new PlaybackOutcomeCollector();
        int calls = 0;
        var receipt = Receipt();
        var result = await collector.ObserveWrite(ApiName.Mal, Target(), 1, Status.Watching, "progress", () => {
            calls++;
            return Task.FromResult<UpdateAnimeStatusResponse?>(receipt);
        });
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(result, Is.SameAs(receipt));
        Assert.That(collector.Outcomes[0].Kind, Is.EqualTo(OutcomeKind.Confirmed));
        Assert.That(collector.HasConfirmedChange, Is.True);
    }

    [Test]
    public async Task EarlierConfirmationSurvivesAnExceptionAndExceptionPropagates() {
        var collector = new PlaybackOutcomeCollector();
        await collector.ObserveWrite(ApiName.Mal, Target(), 1, Status.Watching, "progress", () => Task.FromResult<UpdateAnimeStatusResponse?>(Receipt()));
        var error = new InvalidOperationException("sensitive diagnostic");
        var thrown = Assert.ThrowsAsync<InvalidOperationException>(() => collector.ObserveWrite(ApiName.Mal, Target(), 1,
            Status.Watching, "rewatch-count", () => Task.FromException<UpdateAnimeStatusResponse?>(error)));
        Assert.That(thrown, Is.SameAs(error));
        Assert.That(collector.Outcomes, Has.Length.EqualTo(2));
        Assert.That(collector.Outcomes[1].Kind, Is.EqualTo(OutcomeKind.Unconfirmed));
        Assert.That(collector.HasConfirmedChange, Is.True);
    }

    [Test]
    public async Task AllMissingReceiptsAndNoChangeDoNotPublishSuccess() {
        var collector = new PlaybackOutcomeCollector();
        await collector.ObserveWrite(ApiName.Mal, Target(), 1, Status.Watching, "progress", () => Task.FromResult<UpdateAnimeStatusResponse?>(null));
        await collector.ObserveWrite(ApiName.Mal, Target(), 0, Status.Watching, "progress", () => Task.FromResult<UpdateAnimeStatusResponse?>(Receipt(0)), meaningfulChange: false);
        Assert.That(collector.HasConfirmedChange, Is.False);
        Assert.That(collector.Outcomes[1].Kind, Is.EqualTo(OutcomeKind.NoChange));
    }

    [Test]
    public async Task AnnictConfirmationContainsOnlyStatus() {
        var collector = new PlaybackOutcomeCollector();
        await collector.ObserveWrite(ApiName.Annict, Target(), 1, Status.Completed, "status", () => Task.FromResult<UpdateAnimeStatusResponse?>(Receipt(1, Status.Completed)));
        var outcome = collector.Outcomes[0];
        Assert.That(outcome.StatusOnly, Is.True);
        Assert.That(outcome.ConfirmedProgress, Is.Null);
        Assert.That(outcome.ConfirmedStatus, Is.EqualTo(Status.Completed));
    }

    [Test]
    public async Task AggregateRetainsBothProvidersAndMappedTargetsWithImmutableSnapshot() {
        var collector = new PlaybackOutcomeCollector();
        await collector.ObserveWrite(ApiName.Mal, Target("Season 1"), 13, Status.Watching, "progress", () => Task.FromResult<UpdateAnimeStatusResponse?>(Receipt(13)));
        await collector.ObserveWrite(ApiName.AniList, Target("Season 2"), 1, Status.Watching, "progress", () => Task.FromResult<UpdateAnimeStatusResponse?>(Receipt()));
        var snapshot = collector.Outcomes;
        snapshot[0] = snapshot[1];
        Assert.That(collector.Outcomes[0].TargetTitle, Is.EqualTo("Season 1"));
        Assert.That(collector.Outcomes[0].ConfirmedProgress, Is.EqualTo(13));
        Assert.That(collector.Outcomes[1].ConfirmedProgress, Is.EqualTo(1));
    }

    [Test]
    public void NoteRetriesMarksOnlyTheFailuresOfTheTrackersTheQueueTook() {
        var collector = new PlaybackOutcomeCollector();
        ProviderWriteOutcome Line(ApiName provider, OutcomeKind kind, string step) => new(provider, "1", "Show", kind, null, null, false, step, false);
        collector.Record(Line(ApiName.AniList, OutcomeKind.Failed, "transient"));
        collector.Record(Line(ApiName.AniList, OutcomeKind.Failed, "rejected"));
        collector.Record(Line(ApiName.AniList, OutcomeKind.NoChange, "progress"));
        collector.Record(Line(ApiName.Kitsu, OutcomeKind.Failed, "transient"));

        collector.NoteRetries(new HashSet<ApiName> { ApiName.AniList });

        Assert.That(collector.Outcomes.Select(o => o.Retrying), Is.EqualTo(new[] { true, true, false, false }));
    }

    [Test]
    public void TheToastSaysRetryingOnlyWhenItIs() {
        var retrying = new ProviderWriteOutcome(ApiName.AniList, "10", "Anime", OutcomeKind.Failed, null, null, false, "transient", false, Retrying: true);
        var item = new NotificationEvent(Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UtcNow, Guid.NewGuid(), "session", Guid.NewGuid(), "Anime", 5, false,
            [retrying, retrying with { Provider = ApiName.Kitsu, Retrying = false }]);

        JsonElement[] outcomes = JsonSerializer.SerializeToElement(PublicNotificationEvent.From(item)).GetProperty("outcomes").EnumerateArray().ToArray();

        Assert.That(outcomes[0].GetProperty("retrying").GetBoolean(), Is.True);
        Assert.That(outcomes[1].TryGetProperty("retrying", out _), Is.False, "a line that is not retried serialises as before");
    }
}
