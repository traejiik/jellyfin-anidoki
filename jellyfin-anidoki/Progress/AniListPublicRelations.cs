using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.AniList;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Progress;

/// <summary>
/// Reads an AniList entry's relations without signing in, for a row no linked tracker resolves. Answers are kept for an hour.
/// </summary>
public sealed class AniListPublicRelations(IHttpClientFactory clients, IMemoryCache cache, ILogger<AniListPublicRelations> logger) {
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    private sealed record Response([property: JsonPropertyName("data")] JsonElement Data,
        [property: JsonPropertyName("errors")] JsonElement Errors);

    private const string Query = """
        query ($id: Int!) {
          Media(id: $id, type: ANIME) {
            id
            relations {
              edges {
                relationType
                node {
                  id
                  idMal
                  type
                  coverImage { medium }
                  title {
                    romaji
                    english
                    native
                    userPreferred
                  }
                }
              }
            }
          }
        }
        """;

    internal async Task<IReadOnlyList<EntryRelation>> Read(int id, CancellationToken cancellationToken) {
        var key = (nameof(AniListPublicRelations), id);
        if (cache.TryGetValue(key, out IReadOnlyList<EntryRelation>? cached) && cached != null)
            return cached;

        cancellationToken.ThrowIfCancellationRequested();
        using var client = clients.CreateClient(NamedClient.Default);
        var response = await GraphQlHelper.DeserializeRequest<Response>(client, logger, ApiName.AniList, cache, new Delayer(), Query,
            new Dictionary<string, object> { ["id"] = id }, cancellationToken);
        if (response?.Data.ValueKind != JsonValueKind.Object || response.Errors.ValueKind == JsonValueKind.Array && response.Errors.GetArrayLength() > 0
            || !response.Data.TryGetProperty("Media", out var value) || value.ValueKind != JsonValueKind.Object)
            throw new JsonException("AniList did not return related entries");

        var media = value.Deserialize<AniListSearch.Media>() ?? throw new JsonException("AniList did not return related entries");
        var relations = TrackerProvider.Relations(ApiName.AniList, ClassConversions.ConvertAniListAnime(media));
        cache.Set(key, relations, CacheFor);
        return relations;
    }
}
