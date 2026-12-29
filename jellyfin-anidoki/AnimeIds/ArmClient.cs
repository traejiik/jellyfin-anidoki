using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.AnimeIds;

/// <summary>
/// Looks up an anime's IDs on other trackers through an ARM server: the admin's, else the public one. A failed or unreadable
/// lookup is null, never an empty set of IDs. A successful answer is kept for <see cref="CacheFor"/>, so the same lookup in a
/// preview, its apply and the syncs after it asks ARM once; a failed or empty answer is never kept. An answer for another
/// anime counts as failed.
/// </summary>
/// <param name="configuration">The plugin settings, read on every lookup so a changed ARM server applies to the next one.</param>
/// <param name="clock">What expiry is measured with; the system clock unless a test passes its own.</param>
/// <param name="maxEntries">How many answers the cache holds at most.</param>
public sealed class ArmClient(IHttpClientFactory httpClientFactory, ILogger<ArmClient> logger, Func<PluginConfiguration?> configuration,
    TimeProvider? clock = null, int maxEntries = 10_000) {
    /// <summary>How long a successful answer is reused.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string BaseUrl, Source Source, int Id), (OfflineDatabaseResponse Ids, DateTimeOffset Expires)> _cache = new();

    internal int CachedCount => _cache.Count;

    public async Task<OfflineDatabaseResponse?> GetIds(int metadataId, Source source, bool cachedOnly = false) {
        // See https://arm.haglund.dev/docs. POST, because the public server's cache has answered every GET with the same anime.
        string baseUrl = "https://arm.haglund.dev"; // fallback value, the public API
        string? customArmServerBaseUrl = configuration()?.armServerBaseUrl;
        if (!string.IsNullOrEmpty(customArmServerBaseUrl)) {
            if (Uri.TryCreate(customArmServerBaseUrl, UriKind.Absolute, out Uri? baseUri) && (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps)) {
                baseUrl = baseUri.AbsoluteUri.TrimEnd('/');
            } else {
                logger.LogWarning("The ARM server address \"{Url}\" is not valid, using the public server", customArmServerBaseUrl);
            }
        }

        var key = (baseUrl, source, metadataId);
        if (_cache.TryGetValue(key, out var cached) && _clock.GetUtcNow() < cached.Expires)
            return Copy(cached.Ids);

        if (cachedOnly)
            return null;

        HttpClient httpClient = httpClientFactory.CreateClient(NamedClient.Default);
        HttpResponseMessage response;
        long started = Stopwatch.GetTimestamp();
        try {
            response = await httpClient.PostAsJsonAsync($"{baseUrl}/api/v2/ids", new Dictionary<string, int> { [FieldOf(source)] = metadataId });
        } catch (Exception e) {
            logger.LogWarning("Could not reach ARM for {Source} {MetadataId}: {ErrorMessage}", NameOf(source), metadataId, e.Message);
            return null;
        }
        string streamText;
        using (response)
        using (var streamReader = new StreamReader(await response.Content.ReadAsStreamAsync())) {
            streamText = await streamReader.ReadToEndAsync();
        }

        long elapsedMs = LogText.ElapsedMs(started);
        // A payload that deserialises is not necessarily a usable result. ARM returns literal `null` for an unknown ID and
        // a partially-populated object when the offline database has the entry but not yet the cross-references. Those are
        // very different situations, so each is reported separately below.
        if (!response.IsSuccessStatusCode) {
            logger.LogWarning("Could not look up {Source} {MetadataId}: ARM answered {StatusCode}", NameOf(source), metadataId, (int)response.StatusCode);
            return null;
        }

        OfflineDatabaseResponse? deserializedResponse;
        try {
            deserializedResponse = JsonSerializer.Deserialize<OfflineDatabaseResponse>(streamText);
        } catch (JsonException e) {
            logger.LogWarning("Could not read ARM's answer for {Source} {MetadataId}: {ErrorMessage}", NameOf(source), metadataId, e.Message);
            return null;
        }

        if (deserializedResponse == null) {
            logger.LogDebug("ARM does not know {Source} {MetadataId}", NameOf(source), metadataId);
            return null;
        }

        int? answeredId = IdOf(deserializedResponse, source);
        if (answeredId != metadataId) {
            logger.LogWarning("Did not use ARM's answer for {Source} {MetadataId}: it is for {AnsweredId}", NameOf(source), metadataId,
                answeredId is > 0 ? $"{NameOf(source)} {answeredId}" : "an unnamed anime");
            return null;
        }

        logger.LogDebug("Looked up {Source} {MetadataId} in {ElapsedMs} ms: {FoundIds}", NameOf(source), metadataId, elapsedMs, Found(deserializedResponse, source));

        Store(key, deserializedResponse);
        return deserializedResponse;
    }

    /// <summary>Keeps a successful answer. A full cache first drops expired answers, then empties if it is still full.</summary>
    private void Store((string BaseUrl, Source Source, int Id) key, OfflineDatabaseResponse ids) {
        DateTimeOffset now = _clock.GetUtcNow();
        if (_cache.Count >= maxEntries) {
            foreach (var entry in _cache) {
                if (entry.Value.Expires <= now)
                    _cache.TryRemove(entry.Key, out _);
            }
            if (_cache.Count >= maxEntries)
                _cache.Clear();
        }
        _cache[key] = (Copy(ids), now + CacheFor);
    }

    private static OfflineDatabaseResponse Copy(OfflineDatabaseResponse ids) =>
        new() { Anilist = ids.Anilist, AniDb = ids.AniDb, MyAnimeList = ids.MyAnimeList, Kitsu = ids.Kitsu };

    private static string Found(OfflineDatabaseResponse ids, Source asked) {
        string[] found = new[] { (Source.Anidb, ids.AniDb), (Source.Anilist, ids.Anilist), (Source.Myanimelist, ids.MyAnimeList), (Source.Kitsu, ids.Kitsu) }
            .Where(id => id.Item1 != asked && id.Item2 is > 0).Select(id => $"{NameOf(id.Item1)} {id.Item2}").ToArray();
        return found.Length == 0 ? "no other IDs" : string.Join(", ", found);
    }

    private static int? IdOf(OfflineDatabaseResponse ids, Source source) => source switch {
        Source.Anidb => ids.AniDb,
        Source.Anilist => ids.Anilist,
        Source.Myanimelist => ids.MyAnimeList,
        _ => ids.Kitsu
    };

    /// <summary>ARM's own name for <paramref name="source"/>, in a question and in its answer.</summary>
    private static string FieldOf(Source source) => source.ToString().ToLowerInvariant();

    private static string NameOf(Source source) => source switch {
        Source.Anidb => "AniDB",
        Source.Anilist => "AniList",
        Source.Myanimelist => "MyAnimeList",
        _ => "Kitsu"
    };

    public class OfflineDatabaseResponse {
        [JsonPropertyName("anilist")] public int? Anilist { get; set; }
        [JsonPropertyName("anidb")] public int? AniDb { get; set; }
        [JsonPropertyName("myanimelist")] public int? MyAnimeList { get; set; }
        [JsonPropertyName("kitsu")] public int? Kitsu { get; set; }
    }

    public enum Source {
        Anidb,
        Anilist,
        Myanimelist,
        Kitsu
    }

    public static Source MapFromApiName(ApiName apiName) {
        switch (apiName) {
            case ApiName.Mal:
                return Source.Myanimelist;
            case ApiName.AniList:
                return Source.Anilist;
            case ApiName.Kitsu:
                return Source.Kitsu;
            default:
                throw new ArgumentOutOfRangeException(nameof(apiName), apiName, null);
        }
    }
}
