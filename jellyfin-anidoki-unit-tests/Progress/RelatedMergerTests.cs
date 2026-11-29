using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Trackers;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Progress;

[TestFixture]
public class RelatedMergerTests {
    private static readonly RelatedLibraryItem SeasonTwo = new(Guid.Parse("00000000-0000-0000-0000-000000000002"), 2);

    private static RelatedCandidate Candidate(ApiName provider, int id, int? malId = null, params RelatedLibraryItem[] hits) =>
        new(new RelatedEntry(provider, RelationKind.Sequel, id, null, $"{provider} {id}", hits, null), malId);

    private static ProviderRelations List(ApiName provider, params RelatedCandidate[] relations) => new(provider, relations);

    private static (RelatedMerger Merger, List<Helpers.SentRequest> Sent) Merger(params (HttpStatusCode Code, string Body)[] arm) {
        var sent = new List<Helpers.SentRequest>();
        var client = new ArmClient(Helpers.RecordedSequence(sent, arm.Length == 0 ? [(HttpStatusCode.OK, "null")] : arm),
            NullLogger<ArmClient>.Instance, () => null);
        return (new RelatedMerger(client, NullLogger<RelatedMerger>.Instance), sent);
    }

    private static IEnumerable<(ApiName, int)> Keys(IEnumerable<RelatedEntry> entries) => entries.Select(entry => (entry.Provider, entry.EntryId));

    [Test]
    public async Task TheFirstTrackerIsKeptWholeAndLaterOnesAddOnlyNewEntries() {
        var (merger, sent) = Merger();

        var merged = await merger.Merge([
            List(ApiName.AniList, Candidate(ApiName.AniList, 21, 1), Candidate(ApiName.AniList, 22, 2)),
            List(ApiName.Mal, Candidate(ApiName.Mal, 2, 2), Candidate(ApiName.Mal, 3, 3))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.AniList, 21), (ApiName.AniList, 22), (ApiName.Mal, 3) }));
        Assert.That(merged[2].Provider, Is.EqualTo(ApiName.Mal));
        Assert.That(sent, Is.Empty, "MAL IDs came with the reads, so ARM is not asked");
    }

    [Test]
    public async Task AniListsEntryTakesTheSameAnimesPlaceSoTheLinkGoesToAniList() {
        var (merger, _) = Merger();

        var merged = await merger.Merge([
            List(ApiName.Mal, Candidate(ApiName.Mal, 1, 1, SeasonTwo), Candidate(ApiName.Mal, 2, 2)),
            List(ApiName.AniList, Candidate(ApiName.AniList, 22, 2), Candidate(ApiName.AniList, 21, 1), Candidate(ApiName.AniList, 23, 3))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.AniList, 21), (ApiName.AniList, 22), (ApiName.AniList, 23) }),
            "MAL's order is kept, AniList's links replace MAL's, and AniList's own entry is added");
        Assert.That(merged[0].LibraryMatches, Is.EqualTo(new[] { SeasonTwo }), "the library hit MAL found is kept");
    }

    [Test]
    public async Task OnlyAniListReplacesAnEarlierEntry() {
        var (merger, _) = Merger();

        var merged = await merger.Merge([
            List(ApiName.AniList, Candidate(ApiName.AniList, 21, 1)),
            List(ApiName.Mal, Candidate(ApiName.Mal, 1, 1))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.AniList, 21) }));
    }

    [Test]
    public async Task KitsuRelationsAreMatchedThroughArm() {
        var (merger, sent) = Merger((HttpStatusCode.OK, """{"anilist":21,"kitsu":7}"""));

        var merged = await merger.Merge([
            List(ApiName.AniList, Candidate(ApiName.AniList, 21, 1)),
            List(ApiName.Kitsu, Candidate(ApiName.Kitsu, 7))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.AniList, 21) }));
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(sent.Single().Uri!.Query, Does.Contain("source=kitsu&id=7"));
    }

    [Test]
    public async Task ADifferentIdIsKeptEvenWhenItHitsTheSameSeason() {
        // Split season: AniList lists Part 1 only and Kitsu lists Part 2; both are library Season 2.
        var (merger, _) = Merger((HttpStatusCode.OK, """{"myanimelist":9}"""));

        var merged = await merger.Merge([
            List(ApiName.AniList, Candidate(ApiName.AniList, 21, 1, SeasonTwo)),
            List(ApiName.Kitsu, Candidate(ApiName.Kitsu, 7, null, SeasonTwo))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.AniList, 21), (ApiName.Kitsu, 7) }));
    }

    [Test]
    public async Task MissingIdsNeverMatchEachOther() {
        var (merger, _) = Merger();

        var merged = await merger.Merge([
            List(ApiName.Shikimori, Candidate(ApiName.Shikimori, -1)),
            List(ApiName.Annict, Candidate(ApiName.Annict, -1))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.Shikimori, -1), (ApiName.Annict, -1) }));
    }

    [Test]
    public async Task LibraryHitsDecideOnlyWhenIdsAreMissing() {
        var (merger, _) = Merger();

        var merged = await merger.Merge([
            List(ApiName.Shikimori, Candidate(ApiName.Shikimori, -1, null, SeasonTwo)),
            List(ApiName.Annict, Candidate(ApiName.Annict, -1, null, SeasonTwo))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.Shikimori, -1) }));
    }

    [Test]
    public async Task AnArmFailureKeepsTheRelation() {
        var (merger, sent) = Merger((HttpStatusCode.BadGateway, "bad gateway"));

        var merged = await merger.Merge([
            List(ApiName.AniList, Candidate(ApiName.AniList, 21, 1)),
            List(ApiName.Kitsu, Candidate(ApiName.Kitsu, 7))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.AniList, 21), (ApiName.Kitsu, 7) }));
        Assert.That(sent, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task OneListNeedsNoArm() {
        var (merger, sent) = Merger((HttpStatusCode.OK, """{"anilist":21,"kitsu":7}"""));

        var merged = await merger.Merge([
            List(ApiName.AniList),
            List(ApiName.Kitsu, Candidate(ApiName.Kitsu, 7), Candidate(ApiName.Kitsu, 8), Candidate(ApiName.Kitsu, 9))
        ], CancellationToken.None);

        Assert.That(Keys(merged), Is.EqualTo(new[] { (ApiName.Kitsu, 7), (ApiName.Kitsu, 8), (ApiName.Kitsu, 9) }));
        Assert.That(sent, Is.Empty);
    }
}
