using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki_unit_tests.Characterization;
using jellyfin_anidoki_unit_tests.Logging;
using jellyfin_anidoki_unit_tests.Matching;
using jellyfin_anidoki_unit_tests.Operations;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Mal;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Progress;

public class ProgressExtrasTests {
    [Test]
    public async Task AiringWorksWithoutALinkAndRefreshesAfterTheEpisodeOrTheCacheExpires() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var clock = new MutableTime(DateTimeOffset.UnixEpoch);
        var sent = new List<Helpers.SentRequest>();
        var http = Helpers.RecordedSequence(sent,
            (HttpStatusCode.OK, """{"data":{"Media":{"nextAiringEpisode":{"episode":5,"airingAt":20}}}}"""),
            (HttpStatusCode.OK, """{"data":{"Media":{"nextAiringEpisode":null}}}"""),
            (HttpStatusCode.BadGateway, "{}"),
            (HttpStatusCode.OK, """{"data":{"Media":{"nextAiringEpisode":{"episode":6,"airingAt":7200}}}}"""));
        var airing = new AniListAiring(http, memory, clock, NullLogger<AniListAiring>.Instance);
        var details = Details(fixture, memory, airing);
        var movie = new LibraryFixture().Movie("Film", new Dictionary<string, string> { ["AniList"] = "123" });
        var source = MatchApiFixture.Source(movie, [1]);

        Assert.That((await details.Airing(source, fixture.Match.Bob.Id, null, true, CancellationToken.None))?.Airing?.Episode, Is.EqualTo(5));
        Assert.That((await airing.Read(123, CancellationToken.None))?.Episode, Is.EqualTo(5));
        Assert.That(sent, Has.Count.EqualTo(1));

        clock.Now = DateTimeOffset.FromUnixTimeSeconds(21);
        Assert.That(await airing.Read(123, CancellationToken.None), Is.Null);
        Assert.That(await airing.Read(123, CancellationToken.None), Is.Null);
        Assert.That(sent, Has.Count.EqualTo(2));

        clock.Now = clock.Now.AddHours(1);
        Assert.That((await details.Airing(source, fixture.Match.Bob.Id, null, true, CancellationToken.None))?.Airing, Is.Null);
        Assert.That((await airing.Read(123, CancellationToken.None))?.Episode, Is.EqualTo(6));
        Assert.That(sent.All(request => !request.Headers.ContainsKey("Authorization")), Is.True);
    }

    [Test]
    public async Task RelationsValidateTheCourAndUseTheVisiblePersonalMatch() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var tracker = new Mock<ITrackerProvider>(MockBehavior.Strict);
        tracker.SetupGet(provider => provider.Name).Returns(ApiName.AniList);
        fixture.Match.Trackers.Link(fixture.Alice, tracker.Object);
        var first = new EntryRef(ApiName.AniList, 101, null);
        var second = new EntryRef(ApiName.AniList, 102, null);
        var related = new EntryRef(ApiName.AniList, 103, null);
        fixture.Shared(fixture.Match.Season, Range(1, 12, first), Range(13, 48, second));
        fixture.Shared(fixture.SeasonTwo, Range(1, 12, first));
        fixture.Personal(fixture.SeasonTwo, [Range(1, 12, related)]);
        fixture.Shared(fixture.Match.Hidden, Range(1, 12, related));
        var target = AddItem(fixture, fixture.SeasonTwo, false);
        AddItem(fixture, fixture.Match.Hidden, false);
        tracker.Setup(provider => provider.GetRelations(second, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EntryRelation(RelationKind.Sequel, related, "The Sequel", "https://example.test/cover.jpg")]);

        var details = Details(fixture, memory);
        Assert.That(details.Select(fixture.Series.Id, fixture.Alice, null), Is.EqualTo(fixture.Match.Season));
        Assert.That(details.Select(fixture.Series.Id, fixture.Alice, fixture.SeasonTwo.Info.SourceKey), Is.EqualTo(fixture.SeasonTwo));
        Assert.That(details.Select(fixture.Series.Id, fixture.Alice, fixture.Match.Hidden.Info.SourceKey), Is.Null);
        Assert.That(await details.Related(fixture.Match.Season, fixture.Alice, [new RelatedRequest(ApiName.AniList, 999)], true, CancellationToken.None), Is.Null);
        var result = await details.Related(fixture.Match.Season, fixture.Alice, [new RelatedRequest(ApiName.AniList, second.Id)], true, CancellationToken.None);
        Assert.That(result?.Relations.Single().Title, Is.EqualTo("The Sequel"));
        Assert.That(result?.Relations.Single().CoverUrl, Is.EqualTo("https://example.test/cover.jpg"));
        Assert.That(result?.Relations.Single().LibraryMatches, Is.EqualTo(new[] { new RelatedLibraryItem(target.Id, 2) }));
        tracker.Verify(provider => provider.GetRelations(second, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task TheFirstVisibleMappingHonorsEpisodeExceptionsForRelationsAndAiring() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var first = new EntryRef(ApiName.AniList, 101, null);
        var replacement = new EntryRef(ApiName.AniList, 102, null);
        var source = MatchApiFixture.Source(new LibraryFixture().Movie("Film"), [1]);
        fixture.Personal(source, [Range(1, 1, first)], [new TargetException(1, new MatchTarget(replacement, "Film"), 1)]);
        var tracker = new Mock<ITrackerProvider>(MockBehavior.Strict);
        tracker.SetupGet(provider => provider.Name).Returns(ApiName.AniList);
        tracker.Setup(provider => provider.GetRelations(replacement, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        fixture.Match.Trackers.Link(fixture.Alice, tracker.Object);
        var sent = new List<Helpers.SentRequest>();
        var http = Helpers.RecordedSequence(sent, (HttpStatusCode.OK, """{"data":{"Media":{"nextAiringEpisode":null}}}"""));
        var airing = new AniListAiring(http, memory, TimeProvider.System, NullLogger<AniListAiring>.Instance);
        var details = Details(fixture, memory, airing);
        Assert.That(await details.Related(source, fixture.Alice, [new RelatedRequest(ApiName.AniList, first.Id)], true, CancellationToken.None), Is.Null);
        Assert.That((await details.Related(source, fixture.Alice, [new RelatedRequest(ApiName.AniList, replacement.Id)], true, CancellationToken.None))?.Relations,
            Is.Empty);
        Assert.That(await details.Airing(source, fixture.Alice, first.Id, true, CancellationToken.None), Is.Null);
        Assert.That(await details.Airing(source, fixture.Alice, null, true, CancellationToken.None), Is.Not.Null);
        using var body = System.Text.Json.JsonDocument.Parse(sent.Single().Body ?? throw new AssertionException("No GraphQL body"));
        Assert.That(body.RootElement.GetProperty("variables").GetProperty("id").GetInt32(), Is.EqualTo(replacement.Id));
    }

    [Test]
    public async Task LibraryJoinsMoviesAndFirstSegmentsAndCountsOnlyConfirmedAbsences() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var tracker = new Mock<ITrackerProvider>(MockBehavior.Strict);
        var list = tracker.As<ITrackerLibraryList>();
        tracker.SetupGet(provider => provider.Name).Returns(ApiName.AniList);
        fixture.Match.Trackers.Link(fixture.Alice, tracker.Object);
        var entry = new EntryRef(ApiName.AniList, 101, null);
        var second = new EntryRef(ApiName.AniList, 102, null);
        fixture.Shared(fixture.Match.Season, new MatchRange(1, 12, new MatchTarget(entry, "Entry 101"), 7), Range(13, 48, second));
        var matched = AddItem(fixture, fixture.Match.Season, false);
        var movie = new LibraryFixture().Movie("Film", new Dictionary<string, string> { ["AniList"] = "333" });
        var movieItem = AddItem(fixture, fixture.Match.Library.Add(MatchApiFixture.Source(movie, [1])), true);
        var unmatched = AddItem(fixture, fixture.SeasonTwo, false);
        AddItem(fixture, fixture.Match.Hidden, false);
        for (int index = 0; index < 100; index++) {
            var extra = new LibraryFixture().Movie($"Unknown {index}");
            AddItem(fixture, fixture.Match.Library.Add(MatchApiFixture.Source(extra, [1])), true);
        }
        fixture.Match.WatchState.ByUser[fixture.Alice] = [1, 2];
        list.Setup(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>())).ReturnsAsync([
            new TrackerLibraryEntry(entry, new ListState(TrackerStatus.Watching, 8, false, 0, 80), 18, true, DateTimeOffset.UtcNow.AddDays(1))
        ]);
        var reader = new LibraryProgress(Sources(fixture), fixture.Match.Trackers, new TrackerLibraryCache(memory, TimeProvider.System),
            TimeProvider.System, NullLogger<LibraryProgress>.Instance);
        var result = await reader.Read(fixture.Alice, null, false, true, CancellationToken.None);
        Assert.That(result?.Rows, Has.Count.EqualTo(103));
        var rows = result?.Rows.ToDictionary(row => row.ItemId);
        Assert.That(rows?[matched.Id].EntryId, Is.EqualTo(entry.Id));
        Assert.That(rows?[matched.Id].Score, Is.EqualTo(80));
        Assert.That(rows?[matched.Id].EpisodeCount, Is.EqualTo(12));
        Assert.That(rows?[matched.Id].Progress, Is.EqualTo(8));
        Assert.That(rows?[matched.Id].UnloggedLibraryCount, Is.EqualTo(10));
        Assert.That(rows?[movieItem.Id].EpisodeCount, Is.EqualTo(1));
        Assert.That(rows?[movieItem.Id].PlayedCount, Is.EqualTo(1));
        Assert.That(rows?[movieItem.Id].MatchState, Is.EqualTo(LibraryMatchState.NotOnList));
        Assert.That(rows?[movieItem.Id].UnloggedLibraryCount, Is.Null);
        Assert.That(rows?[unmatched.Id].MatchState, Is.EqualTo(LibraryMatchState.Unresolved));
        Assert.That(rows?[unmatched.Id].UnloggedLibraryCount, Is.Null);
        Assert.That(result?.NotOnListCount, Is.EqualTo(1));
        Assert.That((await reader.Read(fixture.Match.Bob.Id, null, false, true, CancellationToken.None))?.Rows, Is.Empty);
        list.Verify(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task LibraryOpensOnTheUsersDefaultTrackerAndListsItFirst() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var aniList = new Mock<ITrackerProvider>(MockBehavior.Strict);
        aniList.SetupGet(provider => provider.Name).Returns(ApiName.AniList);
        aniList.As<ITrackerLibraryList>().Setup(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var mal = new Mock<ITrackerProvider>(MockBehavior.Strict);
        mal.SetupGet(provider => provider.Name).Returns(ApiName.Mal);
        fixture.Match.Trackers.Link(fixture.Alice, mal.Object);
        fixture.Match.Trackers.Link(fixture.Alice, aniList.Object);
        fixture.Match.Trackers.Orders[fixture.Alice] = [ApiName.AniList, ApiName.Mal];
        var reader = new LibraryProgress(Sources(fixture), fixture.Match.Trackers, new TrackerLibraryCache(memory, TimeProvider.System),
            TimeProvider.System, NullLogger<LibraryProgress>.Instance);

        var result = await reader.Read(fixture.Alice, null, false, true, CancellationToken.None);

        // MyAnimeList sorts first by name; the user's default comes first instead, and nothing asked for opens on it.
        Assert.That(result?.SelectedProvider, Is.EqualTo(ApiName.AniList));
        Assert.That(result?.Providers.Select(provider => provider.Provider), Is.EqualTo(new[] { ApiName.AniList, ApiName.Mal }));
    }

    [Test]
    public async Task LibraryKeepsTheAutomaticCrossIdEpisodeOffset() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var sent = new List<Helpers.SentRequest>();
        var http = Helpers.RecordedSequence(sent, (HttpStatusCode.OK, """{"anidb":200,"anilist":101}"""));
        var arm = new ArmClient(http, NullLogger<ArmClient>.Instance, () => null);
        await arm.GetIds(200, ArmClient.Source.Anidb);
        string directory = System.IO.Path.Combine(fixture.Match.Directory, "anidoki");
        System.IO.Directory.CreateDirectory(directory);
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(directory, "anime-list-full.xml"), """
            <anime-list>
              <anime anidbid="200" tvdbid="5" defaulttvdbseason="1" episodeoffset="12" />
            </anime-list>
            """);
        var episode = new LibraryFixture().Episode("Split cour", 1, 18, new Dictionary<string, string> { ["Tvdb"] = "5" });
        var source = fixture.Match.Library.Add(MatchApiFixture.Source(episode, [13, 15, 18]));
        var item = AddItem(fixture, source, false);
        var tracker = new Mock<ITrackerProvider>(MockBehavior.Strict);
        var list = tracker.As<ITrackerLibraryList>();
        tracker.SetupGet(provider => provider.Name).Returns(ApiName.AniList);
        fixture.Match.Trackers.Link(fixture.Alice, tracker.Object);
        list.Setup(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>())).ReturnsAsync([
            new TrackerLibraryEntry(new EntryRef(ApiName.AniList, 101, null),
                new ListState(TrackerStatus.Watching, 3, false, null), 6, null, null)
        ]);
        var reader = new LibraryProgress(Sources(fixture, arm), fixture.Match.Trackers, new TrackerLibraryCache(memory, TimeProvider.System),
            TimeProvider.System, NullLogger<LibraryProgress>.Instance);

        var row = (await reader.Read(fixture.Alice, null, false, true, CancellationToken.None))?.Rows.Single(row => row.ItemId == item.Id);

        Assert.That(row?.MatchState, Is.EqualTo(LibraryMatchState.OnList));
        Assert.That(row?.EpisodeCount, Is.EqualTo(3));
        Assert.That(row?.UnloggedLibraryCount, Is.EqualTo(1));
        Assert.That(sent, Has.Count.EqualTo(1), "The library uses the cached ID lookup");
    }

    [Test]
    public async Task LibraryLooksUpATitleArmNoLongerHasCachedOnce() {
        // After a restart, or an hour after the last lookup, ARM's answers are gone from memory.
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var sent = new List<Helpers.SentRequest>();
        var arm = new ArmClient(Helpers.RecordedSequence(sent, (HttpStatusCode.OK, """{"anidb":200,"anilist":101}""")),
            NullLogger<ArmClient>.Instance, () => null);
        var logs = new CapturedLogs();
        // Before the split cour: each LibraryFixture takes over the library lookups.
        AddItem(fixture, fixture.Match.Library.Add(MatchApiFixture.Source(new LibraryFixture().Movie("Unknown film"), [1])), true);
        var (item, reader) = await SplitCourLibrary(fixture, memory, arm, logs);

        var row = (await reader.Read(fixture.Alice, null, false, true, CancellationToken.None))?.Rows.Single(row => row.ItemId == item.Id);
        Assert.That(logs.Entries.Select(entry => entry.Message), Is.EqualTo(new[] {
            "No match for \"Unknown film\" on AniList", logs.Entries[^1].Message
        }), "one line per title without a match, then the summary");
        Assert.That(logs.Entries[^1].Message, Does.Match("^Checked 2 titles against AniList in .+: 1 matched, 1 not$"));
        Assert.That(logs.Entries.Select(entry => entry.Scope["LogLabel"]), Is.All.EqualTo("Your anime"));
        await reader.Read(fixture.Alice, null, false, true, CancellationToken.None);

        Assert.That(row?.MatchState, Is.EqualTo(LibraryMatchState.OnList));
        Assert.That(row?.EntryId, Is.EqualTo(101));
        Assert.That(row?.UnloggedLibraryCount, Is.EqualTo(1));
        Assert.That(sent, Has.Count.EqualTo(1), "one ARM lookup, then the cached answer");
    }

    [Test]
    public async Task LibraryRemembersATitleArmDoesNotKnowUntilARefresh() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var sent = new List<Helpers.SentRequest>();
        var arm = new ArmClient(Helpers.RecordedSequence(sent, (HttpStatusCode.OK, "null")), NullLogger<ArmClient>.Instance, () => null);
        var (item, reader) = await SplitCourLibrary(fixture, memory, arm);

        var row = (await reader.Read(fixture.Alice, null, false, true, CancellationToken.None))?.Rows.Single(row => row.ItemId == item.Id);
        await reader.Read(fixture.Alice, null, false, true, CancellationToken.None);
        Assert.That(row?.MatchState, Is.EqualTo(LibraryMatchState.Unresolved));
        Assert.That(sent, Has.Count.EqualTo(1), "a miss is not asked again on the next read");

        await reader.Read(fixture.Alice, null, true, true, CancellationToken.None);
        Assert.That(sent, Has.Count.EqualTo(2), "Refresh asks again");
    }

    /// <summary>A split cour that only ARM and the anime list map to AniList 101, which the account lists at episode 3.</summary>
    private static async Task<(SeriesItem Item, LibraryProgress Reader)> SplitCourLibrary(ProgressFixture fixture, MemoryCache memory, ArmClient arm,
        CapturedLogs? logs = null) {
        string directory = System.IO.Path.Combine(fixture.Match.Directory, "anidoki");
        System.IO.Directory.CreateDirectory(directory);
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(directory, "anime-list-full.xml"), """
            <anime-list>
              <anime anidbid="200" tvdbid="5" defaulttvdbseason="1" episodeoffset="12" />
            </anime-list>
            """);
        var episode = new LibraryFixture().Episode("Split cour", 1, 18, new Dictionary<string, string> { ["Tvdb"] = "5" });
        var item = AddItem(fixture, fixture.Match.Library.Add(MatchApiFixture.Source(episode, [13, 15, 18])), false);
        var tracker = new Mock<ITrackerProvider>(MockBehavior.Strict);
        var list = tracker.As<ITrackerLibraryList>();
        tracker.SetupGet(provider => provider.Name).Returns(ApiName.AniList);
        fixture.Match.Trackers.Link(fixture.Alice, tracker.Object);
        list.Setup(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>())).ReturnsAsync([
            new TrackerLibraryEntry(new EntryRef(ApiName.AniList, 101, null), new ListState(TrackerStatus.Watching, 3, false, null), 6, null, null)
        ]);
        return (item, new LibraryProgress(Sources(fixture, arm), fixture.Match.Trackers, new TrackerLibraryCache(memory, TimeProvider.System),
            TimeProvider.System, (logs ?? new CapturedLogs()).For<LibraryProgress>()));
    }

    [Test]
    public async Task OverlappingRefreshesShareAReadAndCacheIsolatedByLinkExpires() {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var clock = new MutableTime(DateTimeOffset.UnixEpoch);
        var cache = new TrackerLibraryCache(memory, clock);
        var first = new TaskCompletionSource<IReadOnlyList<TrackerLibraryEntry>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tracker = new Mock<ITrackerLibraryList>(MockBehavior.Strict);
        tracker.SetupSequence(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>()))
            .Returns(first.Task).ReturnsAsync((IReadOnlyList<TrackerLibraryEntry>?)null).ReturnsAsync([]).ReturnsAsync([]);
        var user = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var request = cache.Read(user, ApiName.Mal, generation, tracker.Object, true, CancellationToken.None);
        var concurrent = cache.Read(user, ApiName.Mal, generation, tracker.Object, true, CancellationToken.None);
        first.SetResult([]);
        await Task.WhenAll(request, concurrent);
        Assert.That(await cache.Read(user, ApiName.Mal, generation, tracker.Object, false, CancellationToken.None), Is.Empty);

        clock.Now = clock.Now.AddMinutes(10);
        Assert.That(await cache.Read(user, ApiName.Mal, generation, tracker.Object, false, CancellationToken.None), Is.Null);
        Assert.That(await cache.Read(user, ApiName.Mal, generation, tracker.Object, false, CancellationToken.None), Is.Empty);
        Assert.That(await cache.Read(user, ApiName.Mal, Guid.NewGuid(), tracker.Object, false, CancellationToken.None), Is.Empty);
        tracker.Verify(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    [Test]
    public async Task PostChangeRefreshDoesNotReuseAnInFlightListFromBeforeTheWrite() {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new TrackerLibraryCache(memory, TimeProvider.System);
        var tracker = new Mock<ITrackerLibraryList>(MockBehavior.Strict);
        var beforeWrite = new TaskCompletionSource<IReadOnlyList<TrackerLibraryEntry>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new EntryRef(ApiName.AniList, 101, null);
        var fresh = new TrackerLibraryEntry(entry, new ListState(TrackerStatus.Watching, 4, false, null), 12, null, null);
        tracker.SetupSequence(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>()))
            .Returns(beforeWrite.Task).ReturnsAsync([fresh]);
        var user = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var oldRead = cache.Read(user, ApiName.AniList, generation, tracker.Object, true, CancellationToken.None);
        var updated = cache.Read(user, ApiName.AniList, generation, tracker.Object, true, CancellationToken.None, afterChange: true);
        Assert.That(updated.IsCompleted, Is.False);
        beforeWrite.SetResult([]);
        Assert.That(await oldRead, Is.Empty);
        Assert.That(await updated, Is.EqualTo(new[] { fresh }));
        tracker.Verify(provider => provider.ReadLibraryList(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Test]
    public async Task MergedRelationsReadEveryEntryOnceAndDropDuplicates() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var (aniList, kitsu) = TwoTrackers(fixture);
        aniList.Setup(provider => provider.GetRelations(AniListEntry, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EntryRelation(RelationKind.Sequel, new EntryRef(ApiName.AniList, 21, null), "A", MalId: 1)]);
        kitsu.Setup(provider => provider.GetRelations(KitsuEntry, It.IsAny<CancellationToken>())).ReturnsAsync([
            new EntryRelation(RelationKind.Sequel, new EntryRef(ApiName.Kitsu, 7, null), "k"),
            new EntryRelation(RelationKind.SideStory, new EntryRef(ApiName.Kitsu, 8, null), "l")
        ]);
        IHttpClientFactory armHttp = null!;
        Helpers.MockHttpCalls([
            new Helpers.HttpCall { RequestUriMatch = uri => uri.Query.Contains("source=kitsu&id=7"), ResponseCode = HttpStatusCode.OK,
                ResponseContent = """{"anilist":21,"kitsu":7}""" },
            new Helpers.HttpCall { ResponseCode = HttpStatusCode.OK, ResponseContent = "null" }
        ], ref armHttp);
        var details = Details(fixture, memory, arm: new ArmClient(armHttp, NullLogger<ArmClient>.Instance, () => null));

        var result = await details.Related(fixture.Match.Season, fixture.Alice,
            [new RelatedRequest(ApiName.AniList, AniListEntry.Id), new RelatedRequest(ApiName.Kitsu, KitsuEntry.Id)], true, CancellationToken.None);

        Assert.That(result?.Relations.Select(relation => (relation.Provider, relation.EntryId, relation.Title)),
            Is.EqualTo(new[] { (ApiName.AniList, 21, "A"), (ApiName.Kitsu, 8, "l") }));
        aniList.Verify(provider => provider.GetRelations(AniListEntry, It.IsAny<CancellationToken>()), Times.Once);
        kitsu.Verify(provider => provider.GetRelations(KitsuEntry, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task MergedRelationsSurviveAFailedTracker() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var (aniList, kitsu) = TwoTrackers(fixture);
        aniList.Setup(provider => provider.GetRelations(AniListEntry, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EntryRelation(RelationKind.Sequel, new EntryRef(ApiName.AniList, 21, null), "A", MalId: 1)]);
        kitsu.Setup(provider => provider.GetRelations(KitsuEntry, It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
        var details = Details(fixture, memory);
        RelatedRequest[] both = [new(ApiName.AniList, AniListEntry.Id), new(ApiName.Kitsu, KitsuEntry.Id)];

        var oneFailed = await details.Related(fixture.Match.Season, fixture.Alice, both, true, CancellationToken.None);
        aniList.Setup(provider => provider.GetRelations(AniListEntry, It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
        var bothFailed = await details.Related(fixture.Match.Season, fixture.Alice, both, true, CancellationToken.None);

        Assert.That(oneFailed?.Relations.Select(relation => (relation.Provider, relation.EntryId)), Is.EqualTo(new[] { (ApiName.AniList, 21) }));
        Assert.That(bothFailed?.Relations, Is.Empty);
    }

    [Test]
    public async Task AnEntryOfAnotherTrackerIsRejectedBeforeAnyRead() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var (aniList, kitsu) = TwoTrackers(fixture);
        aniList.Setup(provider => provider.GetRelations(It.IsAny<EntryRef>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        kitsu.Setup(provider => provider.GetRelations(It.IsAny<EntryRef>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var details = Details(fixture, memory);

        var result = await details.Related(fixture.Match.Season, fixture.Alice,
            [new RelatedRequest(ApiName.AniList, AniListEntry.Id), new RelatedRequest(ApiName.Kitsu, 999)], true, CancellationToken.None);

        Assert.That(result, Is.Null);
        aniList.Verify(provider => provider.GetRelations(It.IsAny<EntryRef>(), It.IsAny<CancellationToken>()), Times.Never);
        kitsu.Verify(provider => provider.GetRelations(It.IsAny<EntryRef>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task NoEntriesFallBackToAniListWithoutALink() {
        using var fixture = new ProgressFixture();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var sent = new List<Helpers.SentRequest>();
        var http = Helpers.RecordedSequence(sent, (HttpStatusCode.OK,
            """{"data":{"Media":{"id":123,"relations":{"edges":[{"relationType":"SEQUEL","node":{"id":124,"idMal":55,"type":"ANIME","title":{"english":"Next"},"coverImage":{"medium":"https://example.test/next.jpg"}}},{"relationType":"ADAPTATION","node":{"id":125,"type":"MANGA","title":{"english":"Book"}}}]}}}}"""));
        var details = Details(fixture, memory, http: http);
        var movie = new LibraryFixture().Movie("Film", new Dictionary<string, string> { ["AniList"] = "123" });
        var source = MatchApiFixture.Source(movie, [1]);

        var result = await details.Related(source, fixture.Match.Bob.Id, [], true, CancellationToken.None);
        var again = await details.Related(source, fixture.Match.Bob.Id, [], true, CancellationToken.None);

        var relation = result?.Relations.Single();
        Assert.That(relation?.Provider, Is.EqualTo(ApiName.AniList));
        Assert.That(relation?.EntryId, Is.EqualTo(124));
        Assert.That(relation?.CoverUrl, Is.EqualTo("https://example.test/next.jpg"));
        Assert.That(again?.Relations.Single().EntryId, Is.EqualTo(124));
        Assert.That(sent, Has.Count.EqualTo(1), "the second read within the hour is cached");
        Assert.That(sent.Single().Headers.ContainsKey("Authorization"), Is.False);
        using var body = System.Text.Json.JsonDocument.Parse(sent.Single().Body ?? throw new AssertionException("No GraphQL body"));
        Assert.That(body.RootElement.GetProperty("variables").GetProperty("id").GetInt32(), Is.EqualTo(123));
        Assert.That(body.RootElement.GetProperty("query").GetString(), Does.Contain("idMal"));
    }

    private static readonly EntryRef AniListEntry = new(ApiName.AniList, 101, null);
    private static readonly EntryRef KitsuEntry = new(ApiName.Kitsu, 501, null);

    /// <summary>Links strict AniList and Kitsu trackers for Alice, each with a shared match of the first season.</summary>
    private static (Mock<ITrackerProvider> AniList, Mock<ITrackerProvider> Kitsu) TwoTrackers(ProgressFixture fixture) {
        var aniList = new Mock<ITrackerProvider>(MockBehavior.Strict);
        aniList.SetupGet(provider => provider.Name).Returns(ApiName.AniList);
        var kitsu = new Mock<ITrackerProvider>(MockBehavior.Strict);
        kitsu.SetupGet(provider => provider.Name).Returns(ApiName.Kitsu);
        fixture.Match.Trackers.Link(fixture.Alice, aniList.Object);
        fixture.Match.Trackers.Link(fixture.Alice, kitsu.Object);
        fixture.Shared(fixture.Match.Season, Range(1, 48, AniListEntry));
        fixture.Match.Store.Save(fixture.Match.Season.Info, new jellyfin_anidoki.Matching.Match(
            new MatchScope(ApiName.Kitsu, fixture.Match.Season.Info.SourceKey), [Range(1, 48, KitsuEntry)], []), 0, "admin");
        return (aniList, kitsu);
    }

    private static SeriesDetails Details(ProgressFixture fixture, IMemoryCache memory, AniListAiring? airing = null, IHttpClientFactory? http = null,
        ArmClient? arm = null) {
        var client = http ?? new Mock<IHttpClientFactory>(MockBehavior.Strict).Object;
        return new SeriesDetails(fixture.Items, Sources(fixture), fixture.Reader, fixture.Match.Trackers,
            airing ?? new AniListAiring(client, memory, TimeProvider.System, NullLogger<AniListAiring>.Instance),
            new AniListPublicRelations(client, memory, NullLogger<AniListPublicRelations>.Instance),
            new RelatedMerger(arm ?? new ArmClient(new Mock<IHttpClientFactory>(MockBehavior.Strict).Object, NullLogger<ArmClient>.Instance, () => null),
                NullLogger<RelatedMerger>.Instance), NullLogger<SeriesDetails>.Instance);
    }

    private static MatchRange Range(int first, int last, EntryRef entry) => new(first, last, new MatchTarget(entry, $"Entry {entry.Id}"), 1);

    private static SeriesItem AddItem(ProgressFixture fixture, LibrarySource source, bool movie) {
        var key = source.Info.SourceKey;
        var parsed = SourceKeys.Parse(key) ?? throw new InvalidOperationException("Invalid fixture source");
        return fixture.Items.Add(new SeriesItem(parsed.ItemId, source.Info.Title, movie, 2026, null, null, null, null, [], [key], null));
    }

    private static ProgressSources Sources(ProgressFixture fixture, ArmClient? armClient = null) {
        var http = new Mock<IHttpClientFactory>(MockBehavior.Strict).Object;
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(path => path.CachePath).Returns(fixture.Match.Directory);
        var arm = armClient ?? new ArmClient(http, NullLogger<ArmClient>.Instance, () => null);
        var animeList = new AnimeListSource(http, paths.Object, NullLogger<AnimeListSource>.Instance, () => null);
        return new ProgressSources(fixture.Match.Library, fixture.Items, fixture.Match.WatchState, fixture.Match.Store, arm, animeList, TimeProvider.System);
    }
}
