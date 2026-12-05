using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Trackers;
using NUnit.Framework;
using static jellyfin_anidoki.Notifications.OutcomeKind;
using static jellyfin_anidoki.Trackers.ApiName;

namespace jellyfin_anidoki_unit_tests.Notifications;

[TestFixture]
public class ToastWorthinessTests {
    private static ProviderWriteOutcome O(ApiName provider, OutcomeKind kind, string step = "progress", string target = "1", bool meaningful = false, bool earlier = false) =>
        new(provider, target, "Title", kind, null, null, false, step, meaningful, EarlierPart: earlier);

    [Test]
    public void EmptyIsSilent() {
        var verdict = ToastWorthiness.Classify([]);
        Assert.Multiple(() => {
            Assert.That(verdict.Kind, Is.EqualTo(ToastKind.Silent));
            Assert.That(verdict.Shown, Is.Empty);
        });
    }

    [Test]
    public void ConfirmedShowsOnlyWorthwhileLines() {
        var confirmed = O(AniList, Confirmed, target: "11", meaningful: true);
        var skipped = O(Kitsu, Skipped, "rewatch-disabled");
        var verdict = ToastWorthiness.Classify([
            confirmed, skipped, O(Mal, NoChange), O(AniList, Skipped, "rewatch-disabled", "10", earlier: true), O(Simkl, Skipped, "match-ignored")
        ]);
        Assert.Multiple(() => {
            Assert.That(verdict.Kind, Is.EqualTo(ToastKind.Confirmed));
            Assert.That(verdict.Shown, Is.EqualTo(new[] { confirmed, skipped }));
        });
    }

    [Test]
    public void ConfirmedWithoutMeaningfulChangeIsSilent() =>
        Assert.That(ToastWorthiness.Classify([O(AniList, Confirmed)]).Kind, Is.EqualTo(ToastKind.Silent));

    [Test]
    public void AlreadyWatchedIsSilent() =>
        Assert.That(ToastWorthiness.Classify([O(AniList, NoChange, "already-watched")]).Kind, Is.EqualTo(ToastKind.Silent));

    [TestCase(Failed, "transient")]
    [TestCase(Unconfirmed, "progress")]
    [TestCase(Unresolved, "resolve")]
    [TestCase(Skipped, "rewatch-disabled")]
    public void NotUpdatedAloneIsAttention(OutcomeKind kind, string step) {
        var outcome = O(AniList, kind, step);
        var verdict = ToastWorthiness.Classify([outcome]);
        Assert.Multiple(() => {
            Assert.That(verdict.Kind, Is.EqualTo(ToastKind.Attention));
            Assert.That(verdict.Shown, Is.EqualTo(new[] { outcome }));
        });
    }

    [Test]
    public void MatchIgnoredIsSilent() =>
        Assert.That(ToastWorthiness.Classify([O(AniList, Skipped, "match-ignored", "")]).Kind, Is.EqualTo(ToastKind.Silent));

    [Test]
    public void EarlierPartSkipIsSilent() {
        var earlier = O(AniList, Skipped, "rewatch-disabled", "10", earlier: true);
        Assert.Multiple(() => {
            Assert.That(ToastWorthiness.Classify([earlier, O(AniList, NoChange, target: "11")]).Kind, Is.EqualTo(ToastKind.Silent));
            Assert.That(ToastWorthiness.Classify([earlier]).Kind, Is.EqualTo(ToastKind.Silent));
        });
    }

    [Test]
    public void PlayedSkipAfterAnUpToDateEarlierPartIsShown() {
        var played = O(AniList, Skipped, "plan-to-watch-only", "11");
        var verdict = ToastWorthiness.Classify([O(AniList, NoChange, target: "10", earlier: true), played]);
        Assert.Multiple(() => {
            Assert.That(verdict.Kind, Is.EqualTo(ToastKind.Attention));
            Assert.That(verdict.Shown, Is.EqualTo(new[] { played }));
        });
    }

    [Test]
    public void SkipIsShownWhenOnlyAnotherTrackerWasFine() {
        var skip = O(Kitsu, Skipped, "plan-to-watch-only", "2");
        var verdict = ToastWorthiness.Classify([O(AniList, NoChange, "already-watched", "1"), skip]);
        Assert.Multiple(() => {
            Assert.That(verdict.Kind, Is.EqualTo(ToastKind.Attention));
            Assert.That(verdict.Shown, Is.EqualTo(new[] { skip }));
        });
    }

    [Test]
    public void AttentionShowsOnlyNotUpdatedOutcomes() {
        var unresolved = O(Kitsu, Unresolved, "resolve", "");
        var failed = O(Mal, Failed, "unauthorized");
        var verdict = ToastWorthiness.Classify([O(AniList, NoChange), unresolved, failed]);
        Assert.Multiple(() => {
            Assert.That(verdict.Kind, Is.EqualTo(ToastKind.Attention));
            Assert.That(verdict.Shown, Is.EqualTo(new[] { unresolved, failed }));
        });
    }

    [Test]
    public void SkipOfTheSameEntryTwiceIsStillShown() {
        var first = O(AniList, Skipped, "rewatch-disabled", "10");
        var second = O(AniList, Skipped, "plan-to-watch-only", "10");
        var verdict = ToastWorthiness.Classify([first, second]);
        Assert.Multiple(() => {
            Assert.That(verdict.Kind, Is.EqualTo(ToastKind.Attention));
            Assert.That(verdict.Shown, Is.EqualTo(new[] { first, second }));
        });
    }
}
