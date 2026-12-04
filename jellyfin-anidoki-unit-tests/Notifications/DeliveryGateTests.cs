using System;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Notifications;

[TestFixture]
public class DeliveryGateTests {
    [TestCase(SyncNotificationTrigger.Playback, true)]
    [TestCase(SyncNotificationTrigger.Playback, false)]
    [TestCase(SyncNotificationTrigger.LegacyManual, false)]
    [TestCase(SyncNotificationTrigger.ConfirmedManual, false)]
    public void AlwaysQueuesEveryResultAtOnce(SyncNotificationTrigger trigger, bool hasSession) =>
        Assert.That(DeliveryGate.AtEnqueue(false, trigger, hasSession), Is.EqualTo(new QueueDecision(true, false)));

    [Test]
    public void OnlyWhenUnseenWaitsForAPlaybackWithASession() =>
        Assert.That(DeliveryGate.AtEnqueue(true, SyncNotificationTrigger.Playback, true), Is.EqualTo(new QueueDecision(true, true)));

    [TestCase(SyncNotificationTrigger.Playback)]
    [TestCase(SyncNotificationTrigger.LegacyManual)]
    public void OnlyWhenUnseenSendsAResultWithoutASessionAtOnce(SyncNotificationTrigger trigger) =>
        Assert.That(DeliveryGate.AtEnqueue(true, trigger, false), Is.EqualTo(new QueueDecision(true, false)));

    [TestCase(true)]
    [TestCase(false)]
    public void OnlyWhenUnseenNeverSendsAManualCard(bool hasSession) =>
        Assert.That(DeliveryGate.AtEnqueue(true, SyncNotificationTrigger.ConfirmedManual, hasSession).Queue, Is.False);

    [TestCase(false, false, false, DeliveryChoice.Discord, TestName = "Switched to Always while waiting: Discord")]
    [TestCase(false, true, true, DeliveryChoice.Discord, TestName = "Always ignores what was seen")]
    [TestCase(true, true, true, DeliveryChoice.Skip, TestName = "Seen: nothing")]
    [TestCase(true, true, false, DeliveryChoice.Skip, TestName = "Seen without messages: nothing")]
    [TestCase(true, false, true, DeliveryChoice.Native, TestName = "Unseen, the app shows messages: Jellyfin's message")]
    [TestCase(true, false, false, DeliveryChoice.Discord, TestName = "Unseen, no messages: Discord")]
    public void ADueResultGoesWhereItCanBeSeen(bool onlyWhenUnseen, bool seen, bool canShowMessage, DeliveryChoice expected) =>
        Assert.That(DeliveryGate.AtDue(onlyWhenUnseen, seen, canShowMessage), Is.EqualTo(expected));

    private static ProviderWriteOutcome Write(ApiName provider, Status status, bool statusOnly = false) =>
        new(provider, "1", "Anime", OutcomeKind.Confirmed, statusOnly ? null : 4, status, statusOnly, "progress", true);

    private static SyncOperationSummary Summary(bool movie, params ProviderWriteOutcome[] outcomes) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "TRIGUN", movie ? null : 4, null, "Love & Peace", movie,
            DateTimeOffset.UtcNow, SyncNotificationTrigger.Playback, outcomes, "session");

    [Test]
    public void TheMessageNamesEveryTrackerItUpdated() {
        Assert.That(NativeMessageText.Text(Summary(false, Write(ApiName.AniList, Status.Watching))), Is.EqualTo("Logged to AniList: TRIGUN, episode 4"));
        Assert.That(NativeMessageText.Text(Summary(false, Write(ApiName.AniList, Status.Watching), Write(ApiName.Kitsu, Status.Watching),
            Write(ApiName.Mal, Status.Watching))), Is.EqualTo("Logged to AniList, Kitsu and MyAnimeList: TRIGUN, episode 4"));
    }

    [Test]
    public void TheMessageSaysCompletedAndStatusLikeTheToast() {
        Assert.That(NativeMessageText.Text(Summary(false, Write(ApiName.AniList, Status.Completed))), Is.EqualTo("Completed on AniList: TRIGUN, episode 4"));
        Assert.That(NativeMessageText.Text(Summary(false, Write(ApiName.Annict, Status.Watching, statusOnly: true))),
            Is.EqualTo("Status updated on Annict: TRIGUN, episode 4"));
    }

    [Test]
    public void AMovieHasNoEpisode() =>
        Assert.That(NativeMessageText.Text(Summary(true, Write(ApiName.AniList, Status.Completed))), Is.EqualTo("Completed on AniList: TRIGUN"));

    [Test]
    public void ALineThatChangedNothingIsNotNamed() {
        var unchanged = Write(ApiName.Kitsu, Status.Watching) with { Kind = OutcomeKind.NoChange, MeaningfulChange = false };
        Assert.That(NativeMessageText.Text(Summary(false, Write(ApiName.AniList, Status.Watching), unchanged)), Is.EqualTo("Logged to AniList: TRIGUN, episode 4"));
    }
}
