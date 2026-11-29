using jellyfin_anidoki.Auth;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Trackers;

public class TrackerOrderTests {
    private static UserConfig Linked(ApiName? chosen, params ApiName[] providers) =>
        new() { DefaultTracker = chosen, UserApiAuth = System.Array.ConvertAll(providers, provider => new UserApiAuth { Name = provider }) };

    [Test]
    public void WithoutADefaultTheTrackersKeepTheOrderTheyWereLinkedIn() {
        Assert.That(TrackerOrder.For(Linked(null, ApiName.AniList, ApiName.Mal, ApiName.AniList)), Is.EqualTo(new[] { ApiName.AniList, ApiName.Mal }));
    }

    [Test]
    public void TheDefaultComesFirstAndTheRestKeepTheirOrder() {
        Assert.That(TrackerOrder.For(Linked(ApiName.Kitsu, ApiName.AniList, ApiName.Mal, ApiName.Kitsu)),
            Is.EqualTo(new[] { ApiName.Kitsu, ApiName.AniList, ApiName.Mal }));
    }

    [Test]
    public void ADefaultThatIsNotLinkedIsIgnored() {
        Assert.That(TrackerOrder.For(Linked(ApiName.Simkl, ApiName.Mal, ApiName.AniList)), Is.EqualTo(new[] { ApiName.Mal, ApiName.AniList }));
        Assert.That(TrackerOrder.For(null), Is.Empty);
    }

    [Test]
    public void SortPutsUnorderedProvidersLastInNameOrder() {
        Assert.That(TrackerOrder.Sort([ApiName.Simkl, ApiName.Mal, ApiName.AniList, ApiName.Kitsu], [ApiName.AniList]),
            Is.EqualTo(new[] { ApiName.AniList, ApiName.Mal, ApiName.Kitsu, ApiName.Simkl }));
    }
}
