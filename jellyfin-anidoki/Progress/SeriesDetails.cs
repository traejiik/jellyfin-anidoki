using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Trackers;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Progress;

public sealed record AiringSchedule(
    [property: JsonPropertyName("episode")] int Episode,
    [property: JsonPropertyName("airsAtUtc")] DateTimeOffset AirsAtUtc);
public sealed record AiringView([property: JsonPropertyName("airing"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] AiringSchedule? Airing);
public sealed record RelatedLibraryItem(
    [property: JsonPropertyName("itemId")] Guid ItemId,
    [property: JsonPropertyName("season")] int? Season);
public sealed record RelatedEntry(
    [property: JsonPropertyName("provider"), JsonConverter(typeof(JsonStringEnumConverter))] ApiName Provider,
    [property: JsonPropertyName("kind"), JsonConverter(typeof(JsonStringEnumConverter))] RelationKind Kind,
    [property: JsonPropertyName("entryId")] int EntryId,
    [property: JsonPropertyName("alternativeId")] string? AlternativeId,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("libraryMatches")] IReadOnlyList<RelatedLibraryItem> LibraryMatches,
    [property: JsonPropertyName("coverUrl")] string? CoverUrl);
public sealed record RelatedView([property: JsonPropertyName("relations")] IReadOnlyList<RelatedEntry> Relations);

/// <summary>One tracker entry whose relations the Related section reads.</summary>
internal sealed record RelatedRequest(ApiName Provider, int EntryId);

public sealed class SeriesDetails(ISeriesItems items, ProgressSources sources, SeriesProgressReader reader, IMatchTrackers trackers,
    AniListAiring airing, AniListPublicRelations publicRelations, RelatedMerger merger, ILogger<SeriesDetails> logger) {
    internal LibrarySource? Select(Guid itemId, Guid userId, string? sourceKey) {
        if (items.Find(itemId, userId) is not { } item)
            return null;
        var eligible = sources.Sources(item, userId);
        return sourceKey == null ? sources.Default(item, eligible, userId)?.Source : eligible.FirstOrDefault(source => source.Info.SourceKey == sourceKey);
    }

    internal bool Linked(Guid userId, ApiName provider) => trackers.ForOwner(userId, provider) != null;

    /// <summary>
    /// The relations of every named entry, merged in the order given, or AniList's when no entry is named. Null when a named
    /// entry's tracker is not linked or the entry is not one of that tracker's mapped entries for <paramref name="source"/>;
    /// every entry is checked before any relation is read. A tracker whose read fails adds nothing.
    /// </summary>
    internal async Task<RelatedView?> Related(LibrarySource source, Guid userId, IReadOnlyList<RelatedRequest> entries, bool applySaved,
        CancellationToken cancellationToken) {
        if (entries.Count == 0)
            return await PublicRelated(source, userId, applySaved, cancellationToken);

        var reads = new List<(ITrackerProvider Tracker, EntryRef? Entry)>(entries.Count);
        foreach (var request in entries) {
            if (trackers.ForOwner(userId, request.Provider) is not { } tracker)
                return null;
            try {
                var match = await reader.ResolveMatch(source, userId, tracker, applySaved, cancellationToken);
                var entry = match.Match == null ? null : ProgressSources.MappedEntries(source, match.Match)
                    .FirstOrDefault(entry => entry.Id == request.EntryId);
                if (entry == null)
                    return null;
                reads.Add((tracker, entry));
            } catch (Exception error) when (ProgressSources.IsUpstreamFailure(error, cancellationToken)) {
                logger.LogDebug("({Provider}) Could not read the related entries of \"{SeriesName}\": {ErrorMessage}", request.Provider, source.Info.Title, error.Message);
                reads.Add((tracker, null));
            }
        }

        var related = await Task.WhenAll(reads.Select(read => ReadRelations(read.Tracker, read.Entry, source.Info.Title, cancellationToken)));
        var lists = new List<ProviderRelations>(reads.Count);
        for (int index = 0; index < reads.Count; index++) {
            var provider = reads[index].Tracker.Name;
            var relations = related[index];
            // Library hits are found one tracker at a time: they share the ID cache and its lookups.
            var hits = await LibraryHits(userId, provider, relations, applySaved, cancellationToken);
            lists.Add(new ProviderRelations(provider, relations.Select((relation, number) =>
                new RelatedCandidate(Entry(provider, relation, hits[number]), relation.MalId)).ToList()));
        }
        return new RelatedView(await merger.Merge(lists, cancellationToken));
    }

    private async Task<IReadOnlyList<EntryRelation>> ReadRelations(ITrackerProvider tracker, EntryRef? entry, string title, CancellationToken cancellationToken) {
        if (entry == null)
            return [];
        try {
            return await tracker.GetRelations(entry, cancellationToken) ?? [];
        } catch (Exception error) when (ProgressSources.IsUpstreamFailure(error, cancellationToken)) {
            logger.LogDebug("({Provider}) Could not read the related entries of \"{SeriesName}\": {ErrorMessage}", tracker.Name, title, error.Message);
            return [];
        }
    }

    /// <summary>AniList's relations for a row no tracker resolves, read without signing in.</summary>
    private async Task<RelatedView> PublicRelated(LibrarySource source, Guid userId, bool applySaved, CancellationToken cancellationToken) {
        try {
            if (await AniListEntry(source, userId, applySaved, cancellationToken) is not { } entryId || entryId <= 0)
                return new RelatedView([]);
            var related = await publicRelations.Read(entryId, cancellationToken);
            var hits = await LibraryHits(userId, ApiName.AniList, related, applySaved && Linked(userId, ApiName.AniList), cancellationToken);
            return new RelatedView(related.Select((relation, index) => Entry(ApiName.AniList, relation, hits[index])).ToList());
        } catch (Exception error) when (ProgressSources.IsUpstreamFailure(error, cancellationToken)) {
            logger.LogDebug("({Provider}) Could not read the related entries of \"{SeriesName}\": {ErrorMessage}", ApiName.AniList, source.Info.Title, error.Message);
            return new RelatedView([]);
        }
    }

    private static RelatedEntry Entry(ApiName provider, EntryRelation relation, IReadOnlyList<RelatedLibraryItem> hits) =>
        new(provider, relation.Kind, relation.Entry.Id, relation.Entry.AlternativeId, relation.Title, hits,
            Uri.TryCreate(relation.CoverUrl, UriKind.Absolute, out Uri? cover) && cover.Scheme == Uri.UriSchemeHttps ? cover.AbsoluteUri : null);

    /// <summary>The library items each of <paramref name="related"/> maps to, by <paramref name="provider"/>'s saved or known matches.</summary>
    private async Task<List<RelatedLibraryItem>[]> LibraryHits(Guid userId, ApiName provider, IReadOnlyList<EntryRelation> related, bool applySaved,
        CancellationToken cancellationToken) {
        var hits = related.Select(_ => new List<RelatedLibraryItem>()).ToArray();
        if (related.Count == 0)
            return hits;
        var candidates = sources.Items(userId)
            .SelectMany(item => sources.Sources(item, userId).Select(candidate => (Item: item, Source: candidate,
                Saved: sources.Saved(candidate, userId, provider, applySaved))))
            .ToList();
        await sources.WarmUp(candidates.Where(candidate => candidate.Saved == null).Select(candidate => candidate.Source), provider, false,
            cancellationToken);
        var localTargets = sources.LocalTargets();
        foreach (var (item, candidate, saved) in candidates) {
            cancellationToken.ThrowIfCancellationRequested();
            var unseen = Enumerable.Range(0, related.Count).ToHashSet();
            foreach (int number in candidate.Episodes) {
                cancellationToken.ThrowIfCancellationRequested();
                var target = saved == null ? (await localTargets(candidate, provider, number))?.Entry
                    : (RangeResolver.Map(saved, number) as MappedEpisode)?.Target.Entry;
                if (target == null)
                    continue;
                foreach (int index in unseen.Where(index => ProgressSources.SameEntry(target, related[index].Entry)).ToArray()) {
                    hits[index].Add(new RelatedLibraryItem(item.Id, SourceKeys.Parse(candidate.Info.SourceKey)?.SeasonNumber));
                    unseen.Remove(index);
                }
                if (unseen.Count == 0)
                    break;
            }
        }
        return hits;
    }

    /// <summary>
    /// The AniList entry of <paramref name="source"/> for a reader who named none: the saved AniList mapping when AniList is
    /// linked and saved matches apply, otherwise the one the library's IDs give.
    /// </summary>
    private async Task<int?> AniListEntry(LibrarySource source, Guid userId, bool applySaved, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        var saved = sources.Saved(source, userId, ApiName.AniList, applySaved && Linked(userId, ApiName.AniList));
        return saved == null ? (await sources.Known(source, ApiName.AniList, cachedOnly: false))?.Id
            : ProgressSources.MappedEntries(source, saved).FirstOrDefault()?.Id;
    }

    internal async Task<AiringView?> Airing(LibrarySource source, Guid userId, int? entryId, bool applySaved, CancellationToken cancellationToken) {
        try {
            if (entryId != null) {
                if (trackers.ForOwner(userId, ApiName.AniList) is not { } tracker)
                    return null;
                var match = await reader.ResolveMatch(source, userId, tracker, applySaved, cancellationToken);
                if (match.Match == null || !ProgressSources.MappedEntries(source, match.Match).Any(entry => entry.Id == entryId))
                    return null;
            } else {
                entryId = await AniListEntry(source, userId, applySaved, cancellationToken);
            }
            return new AiringView(entryId is > 0 ? await airing.Read(entryId.Value, cancellationToken) : null);
        } catch (Exception error) when (ProgressSources.IsUpstreamFailure(error, cancellationToken)) {
            logger.LogDebug("({Provider}) Could not read when the next episode airs: {ErrorMessage}", ApiName.AniList, error.Message);
            return new AiringView(null);
        }
    }
}

public sealed class AniListAiring(IHttpClientFactory clients, IMemoryCache cache, TimeProvider clock, ILogger<AniListAiring> logger) {
    private sealed record Cached(AiringSchedule? Schedule, DateTimeOffset Expires);
    private sealed record Response([property: JsonPropertyName("data")] JsonElement Data,
        [property: JsonPropertyName("errors")] JsonElement Errors);
    private sealed record Media(AiringData? NextAiringEpisode);
    private sealed record AiringData(int Episode, long AiringAt);

    internal async Task<AiringSchedule?> Read(int id, CancellationToken cancellationToken) {
        var key = (nameof(AniListAiring), id);
        var now = clock.GetUtcNow();
        if (cache.TryGetValue(key, out Cached? cached) && cached != null && cached.Expires > now
            && (cached.Schedule == null || cached.Schedule.AirsAtUtc > now))
            return cached.Schedule;

        cancellationToken.ThrowIfCancellationRequested();
        using var client = clients.CreateClient(NamedClient.Default);
        const string query = "query ($id: Int!) { Media(id: $id, type: ANIME) { nextAiringEpisode { episode airingAt } } }";
        var response = await GraphQlHelper.DeserializeRequest<Response>(client, logger, ApiName.AniList, cache, new Delayer(), query,
            new Dictionary<string, object> { ["id"] = id }, cancellationToken);
        if (response?.Data.ValueKind != JsonValueKind.Object || response.Errors.ValueKind == JsonValueKind.Array && response.Errors.GetArrayLength() > 0
            || !response.Data.TryGetProperty("Media", out var value) || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("nextAiringEpisode", out _))
            throw new JsonException("AniList did not return airing data");

        var data = value.Deserialize<Media>(new JsonSerializerOptions(JsonSerializerDefaults.Web))?.NextAiringEpisode;
        now = clock.GetUtcNow();
        AiringSchedule? schedule = null;
        if (data != null) {
            if (data.Episode <= 0 || data.AiringAt is <= 0 or > 253402300799)
                throw new JsonException("AniList returned an invalid airing schedule");
            var timestamp = DateTimeOffset.FromUnixTimeSeconds(data.AiringAt);
            if (timestamp <= now)
                return null;
            schedule = new AiringSchedule(data.Episode, timestamp);
        }
        cache.Set(key, new Cached(schedule, now.AddHours(1)), TimeSpan.FromHours(1));
        return schedule;
    }
}
