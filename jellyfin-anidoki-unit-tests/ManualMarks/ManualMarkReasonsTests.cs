using jellyfin_anidoki.ManualMarks;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Trackers;
using NUnit.Framework;
using static jellyfin_anidoki.Notifications.OutcomeKind;

namespace jellyfin_anidoki_unit_tests.ManualMarks;

[TestFixture]
public class ManualMarkReasonsTests {
    private static ProviderWriteOutcome O(ApiName provider, OutcomeKind kind, string step = "progress") =>
        new(provider, "1", "Title", kind, null, null, false, step, false);

    [TestCase("rate-limited", "Will retry automatically.")]
    [TestCase("transient", "Will retry automatically.")]
    [TestCase("unauthorized", "Sign in to MyAnimeList again.")]
    [TestCase("rejected", "Not retried automatically.")]
    public void AFailureSaysWhetherItIsRetried(string step, string expected) =>
        Assert.That(ManualMarkReasons.For(ManualMarkState.Failed, [O(ApiName.Mal, Failed, step)]), Is.EqualTo(expected));

    [Test]
    public void DifferentFailuresNameTheirTrackers() =>
        Assert.That(ManualMarkReasons.For(ManualMarkState.Failed, [
            O(ApiName.AniList, Failed, "transient"), O(ApiName.Kitsu, Failed, "unauthorized"), O(ApiName.Mal, Failed, "rejected"), O(ApiName.Simkl, NoChange)
        ]), Is.EqualTo("AniList: Will retry automatically. Sign in to Kitsu again. MyAnimeList: Not retried automatically."));

    [Test]
    public void TheSameFailureOnTwoTrackersIsSaidOnce() =>
        Assert.That(ManualMarkReasons.For(ManualMarkState.Failed, [O(ApiName.AniList, Failed, "transient"), O(ApiName.Kitsu, Failed, "rate-limited")]),
            Is.EqualTo("Will retry automatically."));

    [TestCase(new[] { ApiName.Mal }, "MyAnimeList")]
    [TestCase(new[] { ApiName.AniList, ApiName.Kitsu }, "AniList and Kitsu")]
    [TestCase(new[] { ApiName.AniList, ApiName.Kitsu, ApiName.Simkl, ApiName.AniList }, "AniList, Kitsu and Simkl")]
    public void AnUnconfirmedUpdateNamesWhereToCheck(ApiName[] trackers, string names) =>
        Assert.That(ManualMarkReasons.For(ManualMarkState.Unconfirmed, [.. System.Linq.Enumerable.Select(trackers, tracker => O(tracker, Unconfirmed)), O(ApiName.Annict, Failed)]),
            Is.EqualTo($"The update may have taken effect. Check {names} before retrying."));

    [Test]
    public void APartialUpdateSaysWhatHappensToItsFailure() =>
        Assert.That(ManualMarkReasons.For(ManualMarkState.Partial, [O(ApiName.AniList, Confirmed), O(ApiName.Kitsu, Failed, "unauthorized")]),
            Is.EqualTo("Some trackers updated. Sign in to Kitsu again."));

    [TestCase(ManualMarkState.Confirmed, "Trackers updated.")]
    [TestCase(ManualMarkState.Partial, "Some trackers updated. Other results need attention.")]
    [TestCase(ManualMarkState.NoChange, "No tracker changes were needed.")]
    [TestCase(ManualMarkState.Skipped, "Skipped by your tracking settings.")]
    [TestCase(ManualMarkState.Unresolved, "Check linking and tracking settings.")]
    public void OtherStatesKeepTheirSentence(ManualMarkState state, string expected) =>
        Assert.That(ManualMarkReasons.For(state, []), Is.EqualTo(expected));
}
