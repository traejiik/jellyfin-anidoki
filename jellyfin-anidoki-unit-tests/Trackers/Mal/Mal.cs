using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using jellyfin_anidoki.Auth;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Simkl;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Trackers.Mal;

public class Mal {
    private MalApiCalls _malApiCalls = null!;
    private ILoggerFactory _loggerFactory = null!;
    private Mock<IServerApplicationHost> _serverApplicationHost = null!;
    private Mock<IHttpContextAccessor> _httpContextAccessor = null!;
    private IHttpClientFactory _httpClientFactory = null!;

    private void Setup(List<Helpers.HttpCall> httpCalls) {
        _loggerFactory = new NullLoggerFactory();
        _serverApplicationHost = new Mock<IServerApplicationHost>();
        _httpContextAccessor = new Mock<IHttpContextAccessor>();
        Helpers.MockHttpCalls(httpCalls, ref _httpClientFactory);
        MemoryCache memoryCache = new MemoryCache(new MemoryCacheOptions());
        Mock<IAsyncDelayer> mockDelayer = new Mock<IAsyncDelayer>();
        _malApiCalls = new MalApiCalls(_httpClientFactory, _loggerFactory, _serverApplicationHost.Object, _httpContextAccessor.Object, memoryCache, mockDelayer.Object, new UserConfig {
            UserApiAuth = new[] {
                new UserApiAuth {
                    AccessToken = "accessToken",
                    Name = ApiName.Mal,
                    RefreshToken = "refreshToken"
                }
            }
        });
    }

    [Test]
    public async Task TestGenericGetUserInformation() {
        Setup(new List<Helpers.HttpCall> {
            new()  {
                RequestMethod = HttpMethod.Get,
                RequestUrlMatch = url => url.EndsWith("/users/@me"),
                ResponseCode = HttpStatusCode.OK,
                ResponseContent = JsonSerializer.Serialize(new MalApiCalls.User {
                    Id = 1,
                    Name = "name",
                    Location = "location",
                    JoinedAt = DateTime.UtcNow,
                    Picture = "picture"
                })
            }
        });
        var result = await _malApiCalls.GetUserInformation();
        Assert.IsNotNull(result!.Id);
    }

    [Test]
    public async Task TestGenericSearchAnime() {
        Setup(new List<Helpers.HttpCall> {
            new()  {
                RequestMethod = HttpMethod.Get,
                RequestUrlMatch = url => url.EndsWith("/anime"),
                ResponseCode = HttpStatusCode.OK,
                ResponseContent = JsonSerializer.Serialize(new SearchAnimeResponse {
                    Data = new List<AnimeList> {
                        new()  {
                            Anime = new Anime {
                                Id = 1
                            }
                        }
                    }
                })
            }
        });

        var result = await _malApiCalls.SearchAnime(String.Empty, new[] { String.Empty });
        Assert.IsTrue(result is { Count: > 0 });
    }

    [Test]
    public async Task TestGenericGetAnime() {
        int animeId = 1;
        Setup(new List<Helpers.HttpCall> {
            new()  {
                RequestMethod = HttpMethod.Get,
                RequestUrlMatch = url => url.EndsWith($"/anime/{animeId}"),
                ResponseCode = HttpStatusCode.OK,
                ResponseContent = JsonSerializer.Serialize(new Anime {
                    Id = animeId
                })
            }
        });

        var result = await _malApiCalls.GetAnime(animeId);
        Assert.IsNotNull(result);
    }

    [Test]
    public async Task TestUpdateAnimeStatus() {
        Setup(new List<Helpers.HttpCall> {
            new()  {
                RequestMethod = HttpMethod.Put,
                RequestUrlMatch = url => url.EndsWith("my_list_status"),
                ResponseCode = HttpStatusCode.OK,
                ResponseContent = "{\"status\":\"completed\",\"num_episodes_watched\":1,\"num_times_rewatched\":1}"
            }
        });

        var makeChange = await _malApiCalls.UpdateAnimeStatus(339,
            1,
            Status.Completed,
            isRewatching: true,
            numberOfTimesRewatched: 1,
            startDate: DateTime.UtcNow - TimeSpan.FromHours(1),
            endDate: DateTime.UtcNow);
        Assert.IsNotNull(makeChange);
    }

    /*[Test]
    [TestCase("The Melancholy of Haruhi Suzumiya", "TheMelancholyofHaruhiSuzumiya")]
    [TestCase("Kono Subarashii Sekai ni Shukufuku wo! 2: Kono Subarashii Geijutsu ni Shukufuku wo! ", "KonoSubarashiiSekainiShukufukuwo!2:KonoSubarashiiGeijutsuniShuku")]
    public void TruncateStringAndRemoveSpaces(string input, string expected) =>
        Assert.IsTrue(MalHelper.TruncateQuery(input) == expected);*/

    [TestCase("")]
    [TestCase("{")]
    [TestCase("{}")]
    [TestCase("{\"error\":\"rejected\"}")]
    [TestCase("{\"status\":\"watching\",\"num_episodes_watched\":1}", HttpStatusCode.BadRequest)]
    public async Task UpdateRejectsMissingOrErrorAcknowledgement(string body, HttpStatusCode responseCode = HttpStatusCode.OK) {
        Setup(new List<Helpers.HttpCall> {
            new() { RequestMethod = HttpMethod.Put, ResponseCode = responseCode, ResponseContent = body }
        });
        Assert.That(await _malApiCalls.UpdateAnimeStatus(1, 1, Status.Watching), Is.Null);
    }

    private static MalApiCalls SignedInApi(IHttpClientFactory factory) =>
        new(factory, new NullLoggerFactory(), new Mock<IServerApplicationHost>().Object, new Mock<IHttpContextAccessor>().Object,
            new MemoryCache(new MemoryCacheOptions()), new Mock<IAsyncDelayer>().Object, new UserConfig {
                UserApiAuth = [new UserApiAuth { AccessToken = "accessToken", Name = ApiName.Mal, RefreshToken = "refreshToken" }]
            });

    private const string EntryWithScore = "{\"id\":500,\"title\":\"Fixture Show\",\"num_episodes\":12,\"my_list_status\":{\"status\":\"watching\",\"score\":SCORE,\"num_episodes_watched\":3,\"is_rewatching\":false,\"updated_at\":\"2026-01-01T00:00:00Z\"}}";

    [TestCase("2024-05-09", "2024-06-07", "2024-05-09", "2024-06-07")]
    [TestCase(null, "2024-02-30", null, null)]
    public async Task ReadEntryUsesMyListDatesRatherThanAiringDates(string? start, string? finish, string? expectedStart, string? expectedFinish) {
        string payload = $$$"""
            {"id":500,"title":"Fixture Show","num_episodes":12,"start_date":"2013-01-02","end_date":"2013-03-04",
             "my_list_status":{"status":"watching","num_episodes_watched":3,"start_date":{{{JsonSerializer.Serialize(start)}}},"finish_date":{{{JsonSerializer.Serialize(finish)}}}}}
            """;
        var requests = new List<Helpers.SentRequest>();
        var client = new MalTrackerClient(SignedInApi(Helpers.RecordedSequence(requests, (HttpStatusCode.OK, payload))));
        var provider = new TrackerProvider(ApiName.Mal, client, TimeProvider.System);

        var entry = await provider.ReadEntry(new EntryRef(ApiName.Mal, 500, null), default);

        Assert.That(entry?.List?.Progress, Is.EqualTo(3));
        Assert.That(entry?.List?.StartedOn?.ToIsoString(), Is.EqualTo(expectedStart));
        Assert.That(entry?.List?.FinishedOn?.ToIsoString(), Is.EqualTo(expectedFinish));
        Assert.That(requests.Single().Uri?.Query, Does.Contain("my_list_status"));
    }

    private const string SavedStatus = "{\"status\":\"watching\",\"score\":SCORE,\"num_episodes_watched\":5,\"is_rewatching\":false,\"updated_at\":\"2026-01-01T00:00:00Z\"}";

    [TestCase("7", 70)]
    [TestCase("0", null)]
    public async Task TheScoreIsReadAsTenPoint(string score, int? raw) {
        var client = new jellyfin_anidoki.Trackers.Mal.MalTrackerClient(SignedInApi(Helpers.Sequence((HttpStatusCode.OK, EntryWithScore.Replace("SCORE", score)))));

        var anime = await client.GetAnime(500);

        Assert.That(anime!.MyListStatus!.ScoreRaw, Is.EqualTo(raw));
    }

    [TestCase(true)]
    [TestCase(false)]
    [SetCulture("th-TH")]
    public async Task DateEditSendsOnlyTheSelectedFormField(bool start) {
        var requests = new List<Helpers.SentRequest>();
        var client = new MalTrackerClient(SignedInApi(Helpers.RecordedSequence(requests, (HttpStatusCode.OK, SavedStatus.Replace("SCORE", "7")))));
        var date = new DateOnly(2024, 5, 9);
        await client.UpdateAnime(500, 5, Status.Watching, dateEdit: start ? new(StartedOn: date) : new(FinishedOn: date));
        var set = requests.Single().Body;
        Assert.That(set, Does.Contain(start ? "start_date=2024-05-09" : "finish_date=2024-05-09"));
        Assert.That(set, Does.Not.Contain(start ? "finish_date=" : "start_date="));
        requests.Clear();

        await client.UpdateAnime(500, 5, Status.Watching, dateEdit: new(ClearStartedOn: start, ClearFinishedOn: !start));
        Assert.That(requests.Single().Body!.Split('&'), Does.Contain(start ? "start_date=" : "finish_date="));
        Assert.That(requests.Single().Body, Does.Not.Contain(start ? "finish_date=" : "start_date="));
    }

    [TestCase(HttpStatusCode.OK, "2024-05-09", true)]
    [TestCase(HttpStatusCode.OK, "2024-05-08", false)]
    [TestCase(HttpStatusCode.BadGateway, null, false)]
    public async Task DateEditRequiresAFreshTrackerRead(HttpStatusCode readCode, string? reported, bool confirmed) {
        string read = $$$"""
            {"id":500,"title":"Fixture Show","num_episodes":12,"my_list_status":{"status":"watching",
             "num_episodes_watched":5,"start_date":{{{JsonSerializer.Serialize(reported)}}}}}
            """;
        var requests = new List<Helpers.SentRequest>();
        var client = new MalTrackerClient(SignedInApi(Helpers.RecordedSequence(requests,
            (HttpStatusCode.OK, SavedStatus.Replace("SCORE", "0")), (readCode, read))));
        var provider = new TrackerProvider(ApiName.Mal, client, TimeProvider.System);
        var entry = new EntryState(new EntryRef(ApiName.Mal, 500, null), 12, new ListState(TrackerStatus.Watching, 5, false, null), DateTimeOffset.UtcNow);

        var receipt = await provider.Apply(entry, new EntryChange(5, TrackerStatus.Watching, DateEdit: new(StartedOn: new DateOnly(2024, 5, 9))), default);

        Assert.That(receipt?.Complete, Is.EqualTo(confirmed));
        Assert.That(requests.Count(request => request.Method == HttpMethod.Put), Is.EqualTo(1));
        Assert.That(requests.Last().Method, Is.EqualTo(HttpMethod.Get));
    }

    [TestCase(RewatchTransition.Start, 1, true)]
    [TestCase(RewatchTransition.Continue, 3, true)]
    [TestCase(RewatchTransition.Stop, 12, false)]
    public async Task MalRewatchWritesSendTheFlagWithoutChangingTheCount(RewatchTransition action, int progress, bool active) {
        var requests = new List<Helpers.SentRequest>();
        var client = new MalTrackerClient(SignedInApi(Helpers.RecordedSequence(requests, (HttpStatusCode.OK, MalRewatchReceipt(2)))));
        var provider = new TrackerProvider(ApiName.Mal, client, TimeProvider.System);
        var entry = new EntryState(new EntryRef(ApiName.Mal, 500, null), 12,
            new ListState(TrackerStatus.Completed, 4, action != RewatchTransition.Start, null), DateTimeOffset.UtcNow);

        var receipt = await provider.Apply(entry, new EntryChange(progress, TrackerStatus.Completed, action), default);

        Assert.That(receipt?.Complete, Is.True);
        Assert.That(requests.Single().Body, Does.Contain("status=completed").And.Contain($"num_watched_episodes={progress}")
            .And.Contain($"is_rewatching={active}").IgnoreCase.And.Not.Contain("num_times_rewatched")
            .And.Not.Contain("start_date").And.Not.Contain("finish_date").And.Not.Contain("score"));
    }

    [TestCase(3, true)]
    [TestCase(2, false)]
    [TestCase(null, false)]
    public async Task MalFinishIncrementsTheCountFromTheFirstWrite(int? acknowledgedCount, bool confirmed) {
        var requests = new List<Helpers.SentRequest>();
        var client = new MalTrackerClient(SignedInApi(Helpers.RecordedSequence(requests, (HttpStatusCode.OK, MalRewatchReceipt(2)),
            (HttpStatusCode.OK, acknowledgedCount is int count ? MalRewatchReceipt(count) : "{}"))));
        var provider = new TrackerProvider(ApiName.Mal, client, TimeProvider.System);
        var entry = new EntryState(new EntryRef(ApiName.Mal, 500, null), 12,
            new ListState(TrackerStatus.Completed, 4, true, null), DateTimeOffset.UtcNow);

        var receipt = await provider.Apply(entry, new EntryChange(12, TrackerStatus.Completed, RewatchTransition.Finish), default);

        Assert.That(receipt?.Complete, Is.EqualTo(confirmed));
        Assert.That(requests, Has.Count.EqualTo(2));
        Assert.That(requests[0].Body, Does.Contain("is_rewatching=false").And.Not.Contain("num_times_rewatched"));
        Assert.That(requests[1].Body, Does.Contain("num_times_rewatched=3"));
    }

    private static string MalRewatchReceipt(int count) =>
        $$$"""{"status":"completed","num_episodes_watched":12,"is_rewatching":false,"num_times_rewatched":{{{count}}}}""";

    [Test]
    public void MalClearIsRefusedUntilVerified() {
        var requests = new List<Helpers.SentRequest>();
        var client = new MalTrackerClient(SignedInApi(Helpers.RecordedSequence(requests, (HttpStatusCode.OK, SavedStatus.Replace("SCORE", "0")))));
        var provider = new TrackerProvider(ApiName.Mal, client, TimeProvider.System);
        var entry = new EntryState(new EntryRef(ApiName.Mal, 500, null), 12, null, DateTimeOffset.UtcNow);

        Assert.ThrowsAsync<ArgumentException>(() => provider.Apply(entry,
            new EntryChange(5, TrackerStatus.Watching, DateEdit: new(ClearStartedOn: true)), default));
        Assert.That(requests, Is.Empty);
    }

    [Test]
    public async Task AScoreIsSentAsAnInteger() {
        var sent = new List<Helpers.SentRequest>();
        var client = new jellyfin_anidoki.Trackers.Mal.MalTrackerClient(SignedInApi(Helpers.RecordedSequence(sent, (HttpStatusCode.OK, SavedStatus.Replace("SCORE", "9")))));

        var response = await client.UpdateAnime(500, 5, Status.Watching, scoreRaw: 85);

        Assert.That(sent.Single().Body, Does.Contain("score=9"));
        Assert.That(response!.AcknowledgedScoreRaw, Is.EqualTo(90));
    }

    [Test]
    public async Task ClearingSendsZero() {
        var sent = new List<Helpers.SentRequest>();
        var client = new jellyfin_anidoki.Trackers.Mal.MalTrackerClient(SignedInApi(Helpers.RecordedSequence(sent, (HttpStatusCode.OK, SavedStatus.Replace("SCORE", "0")))));

        var response = await client.UpdateAnime(500, 5, Status.Watching, clearScore: true);

        Assert.That(sent.Single().Body, Does.Contain("score=0"));
        Assert.That(response!.AcknowledgedScoreRaw, Is.EqualTo(0));
    }

    [Test]
    public async Task AWriteWithoutAScoreHasNoScoreField() {
        var sent = new List<Helpers.SentRequest>();
        var client = new jellyfin_anidoki.Trackers.Mal.MalTrackerClient(SignedInApi(Helpers.RecordedSequence(sent, (HttpStatusCode.OK, SavedStatus.Replace("SCORE", "7")))));

        var response = await client.UpdateAnime(500, 5, Status.Watching);

        Assert.That(sent.Single().Body, Does.Not.Contain("score"));
        Assert.That(response!.AcknowledgedScoreRaw, Is.Null);
    }
}
