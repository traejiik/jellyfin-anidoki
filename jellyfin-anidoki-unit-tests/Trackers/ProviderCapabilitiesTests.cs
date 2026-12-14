using jellyfin_anidoki.Trackers;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Annict;
using jellyfin_anidoki_unit_tests.Trackers.Kitsu;
using jellyfin_anidoki_unit_tests.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Trackers.Shikimori;
using jellyfin_anidoki_unit_tests.Trackers.Simkl;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Trackers;

[TestFixture]
public class ProviderCapabilitiesTests {
    // Values come from what each client does today: which fields its conversion fills and which arguments its
    // update call sends.
    [TestCase(ApiName.Mal, true, true, false, true, false, true)]
    [TestCase(ApiName.AniList, true, true, true, true, false, true, true, true)]
    [TestCase(ApiName.Kitsu, true, true, true, true, false, true, true, true)]
    [TestCase(ApiName.Annict, false, false, false, false, true, false)]
    [TestCase(ApiName.Shikimori, true, true, true, false, true, true)]
    [TestCase(ApiName.Simkl, true, false, false, false, true, true)]
    public void CapabilitiesMatchTheClients(ApiName provider, bool tracksProgress, bool supportsRewatch,
        bool reportsRewatchCount, bool supportsDates, bool resolvesByCrossIds, bool supportsScore, bool canClearStartedOn = false, bool canClearFinishedOn = false) {
        Assert.That(ProviderCapabilities.For(provider),
            Is.EqualTo(new ProviderCapabilities(tracksProgress, supportsRewatch, reportsRewatchCount, supportsDates, resolvesByCrossIds, supportsScore,
                canClearStartedOn, canClearFinishedOn)));
    }
}
