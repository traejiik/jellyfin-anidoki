using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Auth;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Settings;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Trackers.Mal;

/// <remarks>
/// A 200 reply without its data still throws where it is read, as it always has: the pipeline then treats the read as
/// failed. Returning null there would read as "not on the list" and could lead to a write.
/// </remarks>
public class MalApiCalls {
    private readonly ILogger<MalApiCalls> _logger;
    private readonly AuthApiCall _authApiCall;
    private readonly IAsyncDelayer _delayer;
    private readonly string _apiBaseUrl = "https://api.myanimelist.net/";
    private readonly int _apiVersion = 2;

    private string ApiUrl => _apiBaseUrl + "v" + _apiVersion;

    public MalApiCalls(IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory, IServerApplicationHost serverApplicationHost, IHttpContextAccessor httpContextAccessor, IMemoryCache memoryCache, IAsyncDelayer delayer, UserConfig? userConfig = null) {
        _logger = loggerFactory.CreateLogger<MalApiCalls>();
        _delayer = delayer;
        _authApiCall = new AuthApiCall(httpClientFactory, serverApplicationHost, httpContextAccessor, loggerFactory, memoryCache, delayer, userConfig: userConfig);
    }

    public class User {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("location")] public string? Location { get; set; }
        [JsonPropertyName("joined_at")] public DateTime JoinedAt { get; set; }
        [JsonPropertyName("picture")] public string? Picture { get; set; }
    }

    /// <summary>
    /// Get a users information.
    /// </summary>
    public async Task<User?> GetUserInformation() {
        UrlBuilder url = new UrlBuilder {
            Base = $"{ApiUrl}/users/@me"
        };
        var apiCall = await _authApiCall.AuthenticatedApiCall(ApiName.Mal, AuthApiCall.CallType.GET, url.Build());
        if (apiCall != null) {
            StreamReader streamReader = new StreamReader(await apiCall.Content.ReadAsStreamAsync());
            string streamText = await streamReader.ReadToEndAsync();

            return JsonSerializer.Deserialize<User>(streamText);
        } else {
            return null;
        }
    }

    /// <summary>
    /// Search the MAL database for anime.
    /// </summary>
    /// <param name="query">Search by title.</param>
    /// <param name="fields">The fields you would like returned.</param>
    /// <returns>List of anime.</returns>
    public async Task<List<Anime>?> SearchAnime(string? query, string[]? fields, bool updateNsfw = false) {
        UrlBuilder url = new UrlBuilder {
            Base = $"{ApiUrl}/anime"
        };
        if (query != null) {
            // must truncate query to 64 characters. MAL API returns an error otherwise
            query = StringFormatter.RemoveSpaces(query);
            if (query.Length > 64) {
                query = query.Substring(0, 64);
            }

            url.Parameters.Add(new KeyValuePair<string, string>("q", query));
            if (updateNsfw) {
                url.Parameters.Add(new KeyValuePair<string, string>("nsfw", "true"));
            }
        }

        if (fields != null) {
            url.Parameters.Add(new KeyValuePair<string, string>("fields", String.Join(",", fields)));
        }

        string builtUrl = url.Build();
        _logger.LogDebug("({Provider}) Searching for anime (GET {Url})", ApiName.Mal, builtUrl);
        var apiCall = await _authApiCall.AuthenticatedApiCall(ApiName.Mal, AuthApiCall.CallType.GET, builtUrl);
        if (apiCall != null) {
            StreamReader streamReader = new StreamReader(await apiCall.Content.ReadAsStreamAsync());
            var animeList = JsonSerializer.Deserialize<SearchAnimeResponse>(await streamReader.ReadToEndAsync());

            _logger.LogDebug("({Provider}) Search finished", ApiName.Mal);
            return animeList!.Data!.Select(list => list.Anime!).ToList();
        } else {
            return null;
        }
    }

    /// <summary>
    /// Get an anime from the MAL database.
    /// </summary>
    /// <returns></returns>
    public async Task<Anime?> GetAnime(int animeId, string[]? fields = null) {
        UrlBuilder url = new UrlBuilder {
            Base = $"{ApiUrl}/anime/{animeId}"
        };

        if (fields != null) {
            url.Parameters.Add(new KeyValuePair<string, string>("fields", String.Join(",", fields)));
        }

        string builtUrl = url.Build();
        _logger.LogDebug("({Provider}) Reading anime {AnimeId} (GET {Url})", ApiName.Mal, animeId, builtUrl);
        try {
            var apiCall = await _authApiCall.AuthenticatedApiCall(ApiName.Mal, AuthApiCall.CallType.GET, builtUrl);
            if (apiCall != null) {
                StreamReader streamReader = new StreamReader(await apiCall.Content.ReadAsStreamAsync());
                var options = new JsonSerializerOptions();
                options.Converters.Add(new JsonStringEnumConverter());
                var anime = JsonSerializer.Deserialize<Anime>(await streamReader.ReadToEndAsync(), options);
                _logger.LogDebug("({Provider}) Read anime {AnimeId}", ApiName.Mal, animeId);
                return anime;
            } else {
                return null;
            }
        } catch (Exception e) {
            _logger.LogError(e, "({Provider}) Could not read anime {AnimeId}", ApiName.Mal, animeId);
            return null;
        }
    }

    public enum Sort {
        List_score,
        List_updated_at,
        Anime_title,
        Anime_start_date,
        Anime_id
    }

    private const int ListPageSize = 1000;

    public async Task<List<UserAnimeListData>?> GetUserAnimeList(Status? status = null, Sort? sort = null, int? idSearch = null, bool wholeList = false) {
        UrlBuilder url = new UrlBuilder {
            Base = $"{ApiUrl}/users/@me/animelist"
        };

        // MAL pages 10 entries at a time unless asked; 1000 is its maximum, so most lists take one request.
        url.Parameters.Add(new KeyValuePair<string, string>("limit", ListPageSize.ToString()));
        url.Parameters.Add(new KeyValuePair<string, string>("fields", wholeList ? "list_status,num_episodes,status" : "list_status,num_episodes"));

        if (status != null) {
            url.Parameters.Add(new KeyValuePair<string, string>("status", status.Value.ToString().ToLower()));
        }

        if (sort != null) {
            url.Parameters.Add(new KeyValuePair<string, string>("sort", sort.Value.ToString().ToLower()));
        }

        string? builtUrl = url.Build();
        long started = Stopwatch.GetTimestamp();
        List<UserAnimeListData> entries = new List<UserAnimeListData>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var endpoint = new Uri(url.Base);
        while (builtUrl != null) {
            if (wholeList && (!Uri.TryCreate(builtUrl, UriKind.Absolute, out var pageUri)
                || pageUri.GetLeftPart(UriPartial.Path) != endpoint.GetLeftPart(UriPartial.Path) || !visited.Add(builtUrl)))
                return null;
            _logger.LogDebug("({Provider}) Reading the user's anime list (GET {Url})", ApiName.Mal, builtUrl);
            var apiCall = await _authApiCall.AuthenticatedApiCall(ApiName.Mal, AuthApiCall.CallType.GET, builtUrl);
            if (apiCall != null) {
                StreamReader streamReader = new StreamReader(await apiCall.Content.ReadAsStreamAsync());
                var options = new JsonSerializerOptions();
                options.Converters.Add(new JsonStringEnumConverter());
                UserAnimeList? userAnimeListPage = JsonSerializer.Deserialize<UserAnimeList>(await streamReader.ReadToEndAsync(), options);

                if (wholeList && (userAnimeListPage?.Data == null
                    || userAnimeListPage.Data.Count == 0 && userAnimeListPage.Paging?.Next != null))
                    return null;
                if (userAnimeListPage?.Data != null && userAnimeListPage.Data.Count > 0) {
                    if (idSearch != null) {
                        var foundAnime = userAnimeListPage.Data.FirstOrDefault(anime => anime.Anime!.Id == idSearch);
                        if (foundAnime != null) {
                            return new List<UserAnimeListData> { foundAnime };
                        }
                    } else {
                        entries = entries.Concat(userAnimeListPage.Data).ToList();
                    }

                    if (userAnimeListPage.Paging?.Next != null) {
                        builtUrl = userAnimeListPage.Paging.Next;
                        _logger.LogDebug("({Provider}) More list pages to read; waiting 2 seconds", ApiName.Mal);
                        await _delayer.Delay(TimeSpan.FromSeconds(2));
                    } else {
                        builtUrl = null;
                    }
                } else {
                    builtUrl = null;
                }
            } else {
                return null;
            }
        }

        _logger.LogDebug("({Provider}) Read {Count} anime list entries in {ElapsedMs} ms", ApiName.Mal, entries.Count, LogText.ElapsedMs(started));
        return entries.ToList();
    }

    /// <param name="score">The list score, 0–10 (0 clears it); null sends no score.</param>
    public async Task<UpdateAnimeStatusResponse?> UpdateAnimeStatus(int animeId, int numberOfWatchedEpisodes, Status? status = null,
        bool? isRewatching = null, int? numberOfTimesRewatched = null, DateTime? startDate = null, DateTime? endDate = null, int? score = null, TrackerDateEdit? dateEdit = null) {
        UrlBuilder url = new UrlBuilder {
            Base = $"{ApiUrl}/anime/{animeId}/my_list_status"
        };

        List<KeyValuePair<string, string>> body = new List<KeyValuePair<string, string>> {
            new("num_watched_episodes", numberOfWatchedEpisodes.ToString())
        };

        if (status != null) {
            body.Add(new KeyValuePair<string, string>("status", status.Value.ToString().ToLower()));
        }

        if (isRewatching != null && isRewatching.Value) {
            body.Add(new KeyValuePair<string, string>("is_rewatching", true.ToString()));
        } else {
            body.Add(new KeyValuePair<string, string>("is_rewatching", false.ToString().ToLower()));
        }

        if (numberOfTimesRewatched != null) {
            body.Add(new KeyValuePair<string, string>("num_times_rewatched", numberOfTimesRewatched.Value.ToString()));
        }

        if (dateEdit?.ClearStartedOn == true)
            body.Add(new("start_date", ""));
        else if (dateEdit?.StartedOn is { } startedOn)
            body.Add(new("start_date", startedOn.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        else if (startDate != null)
            body.Add(new("start_date", startDate.Value.ToString("yyyy-MM-dd")));

        if (dateEdit?.ClearFinishedOn == true)
            body.Add(new("finish_date", ""));
        else if (dateEdit?.FinishedOn is { } finishedOn)
            body.Add(new("finish_date", finishedOn.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        else if (endDate != null)
            body.Add(new("finish_date", endDate.Value.ToString("yyyy-MM-dd")));

        if (score != null) {
            body.Add(new KeyValuePair<string, string>("score", score.Value.ToString()));
        }

        var builtUrl = url.Build();

        UpdateAnimeStatusResponse? updateResponse;
        try {
            var apiCall = await _authApiCall.AuthenticatedApiCall(ApiName.Mal, AuthApiCall.CallType.PUT, builtUrl, new FormUrlEncodedContent(body.ToArray()));

            if (await MutationAcknowledgement.Validate(apiCall, root =>
                MutationAcknowledgement.Number(root, "num_episodes_watched", out var progress) && progress >= 0 &&
                root.TryGetProperty("status", out var statusField) && statusField.ValueKind == JsonValueKind.String &&
                Enum.TryParse<Status>(statusField.GetString(), true, out var returnedStatus) && Enum.IsDefined(returnedStatus))) {
                // Validate accepted the reply, so there is one.
                StreamReader streamReader = new StreamReader(await apiCall!.Content.ReadAsStreamAsync());
                var options = new JsonSerializerOptions();
                options.Converters.Add(new JsonStringEnumConverter());
                _logger.LogDebug("({Provider}) Reading the update response for anime {AnimeId} (PUT {Url})", ApiName.Mal, animeId, builtUrl);
                var responseBody = await streamReader.ReadToEndAsync();
                updateResponse = JsonSerializer.Deserialize<UpdateAnimeStatusResponse>(responseBody, options);
                if (updateResponse != null) {
                    using var document = JsonDocument.Parse(responseBody);
                    var root = document.RootElement;
                    updateResponse.UsesAcknowledgementFields = true;
                    updateResponse.AcknowledgedProgress = updateResponse.NumEpisodesWatched;
                    updateResponse.AcknowledgedStatus = updateResponse.Status;
                    if (root.TryGetProperty("is_rewatching", out var rewatching) && rewatching.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        updateResponse.AcknowledgedRewatching = rewatching.GetBoolean();
                    if (MutationAcknowledgement.Number(root, "num_times_rewatched", out var rewatchCount))
                        updateResponse.AcknowledgedRewatchCount = rewatchCount;
                    if (score != null && MutationAcknowledgement.Number(root, "score", out var returnedScore) && returnedScore is >= 0 and <= 10)
                        updateResponse.AcknowledgedScoreRaw = returnedScore * 10;
                }
                _logger.LogDebug("({Provider}) The update of anime {AnimeId} was acknowledged", ApiName.Mal, animeId);
            } else {
                updateResponse = null;
            }
        } catch (Exception e) {
            _logger.LogError(e, "({Provider}) Could not update anime {AnimeId}", ApiName.Mal, animeId);
            updateResponse = null;
        }

        return updateResponse;
    }
}
