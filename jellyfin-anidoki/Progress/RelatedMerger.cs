using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Trackers;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Progress;

/// <summary>A related entry as one tracker listed it, with the MAL ID its read gave (null when it gave none).</summary>
internal sealed record RelatedCandidate(RelatedEntry Entry, int? MalId);

/// <summary>One tracker's related entries, in the order it listed them.</summary>
internal sealed record ProviderRelations(ApiName Provider, IReadOnlyList<RelatedCandidate> Relations);

/// <summary>
/// Merges several trackers' related entries into one list. The first non-empty list is kept whole; a later tracker's
/// entry is added only when it is not the same anime as one already kept from another tracker. When it is, and the later
/// tracker is AniList, AniList's entry takes the earlier one's place, so the link goes to AniList. Entries are compared on
/// their cross IDs, and on their library hits only when one side has no ID, so two parts that map to one library season
/// are both kept. ARM is asked only for Kitsu entries and AniList entries without a MAL ID, and only when two or more
/// trackers listed entries.
/// </summary>
public sealed class RelatedMerger(ArmClient arm, ILogger<RelatedMerger> logger) {
    private sealed record Ids(int? AniList, int? Mal, int? Kitsu, int? AniDb) {
        public bool Any => AniList != null || Mal != null || Kitsu != null || AniDb != null;

        public bool Shares(Ids other) => Same(AniList, other.AniList) || Same(Mal, other.Mal) || Same(Kitsu, other.Kitsu)
            || Same(AniDb, other.AniDb);

        private static bool Same(int? left, int? right) => left != null && left == right;
    }

    private sealed record Kept(ApiName Provider, RelatedEntry Entry, Ids Ids);

    internal async Task<IReadOnlyList<RelatedEntry>> Merge(IReadOnlyList<ProviderRelations> lists, CancellationToken cancellationToken) {
        var filled = lists.Where(list => list.Relations.Count > 0).ToList();
        var candidates = filled.SelectMany(list => list.Relations.Select(relation => (list.Provider, Relation: relation))).ToList();
        Ids[] ids = filled.Count < 2
            ? candidates.Select(candidate => OwnIds(candidate.Provider, candidate.Relation)).ToArray()
            : await Task.WhenAll(candidates.Select(candidate => WithArm(candidate.Provider, candidate.Relation, cancellationToken)));

        var kept = new List<Kept>();
        int index = 0;
        foreach (var list in filled) {
            int earlier = kept.Count;
            foreach (var relation in list.Relations) {
                var own = ids[index++];
                int same = kept.FindIndex(0, earlier, other => SameAnime(other, relation.Entry, own));
                if (same < 0) {
                    kept.Add(new Kept(list.Provider, relation.Entry, own));
                } else if (list.Provider == ApiName.AniList) {
                    // AniList's page is the one to link to; the entry keeps the place the earlier tracker gave it.
                    var other = kept[same];
                    var entry = relation.Entry.LibraryMatches.Count > 0 ? relation.Entry : relation.Entry with { LibraryMatches = other.Entry.LibraryMatches };
                    kept[same] = new Kept(list.Provider, entry, new Ids(own.AniList ?? other.Ids.AniList, own.Mal ?? other.Ids.Mal,
                        own.Kitsu ?? other.Ids.Kitsu, own.AniDb ?? other.Ids.AniDb));
                }
            }
        }
        logger.LogDebug("Merged {Count} related entries", kept.Count);
        return kept.Select(entry => entry.Entry).ToList();
    }

    /// <summary>
    /// Two entries are the same anime when both have IDs and share one of a kind, or, when either has none, when both
    /// have library hits and the hits are the same.
    /// </summary>
    private static bool SameAnime(Kept other, RelatedEntry entry, Ids ids) {
        if (other.Ids.Any && ids.Any)
            return other.Ids.Shares(ids);
        return other.Entry.LibraryMatches.Count > 0 && entry.LibraryMatches.Count > 0
            && other.Entry.LibraryMatches.ToHashSet().SetEquals(entry.LibraryMatches);
    }

    private static Ids OwnIds(ApiName provider, RelatedCandidate relation) {
        int? id = relation.Entry.EntryId > 0 ? relation.Entry.EntryId : null;
        int? mal = relation.MalId > 0 ? relation.MalId : null;
        return provider switch {
            ApiName.AniList => new Ids(id, mal, null, null),
            ApiName.Kitsu => new Ids(null, mal, id, null),
            ApiName.Mal or ApiName.Shikimori or ApiName.Annict => new Ids(null, mal ?? id, null, null),
            _ => new Ids(null, mal, null, null)
        };
    }

    private async Task<Ids> WithArm(ApiName provider, RelatedCandidate relation, CancellationToken cancellationToken) {
        var own = OwnIds(provider, relation);
        ArmClient.Source? source = provider switch {
            ApiName.Kitsu when own.Kitsu != null => ArmClient.Source.Kitsu,
            ApiName.AniList when own.AniList != null && own.Mal == null => ArmClient.Source.Anilist,
            _ => null
        };
        if (source == null)
            return own;
        cancellationToken.ThrowIfCancellationRequested();
        ArmClient.OfflineDatabaseResponse? found;
        try {
            found = await arm.GetIds(relation.Entry.EntryId, source.Value);
        } catch (Exception error) when (error is not OperationCanceledException) {
            logger.LogDebug("({Provider}) Could not look up the IDs of a related entry: {ErrorMessage}", provider, error.Message);
            return own;
        }
        if (found == null)
            return own;
        return new Ids(own.AniList ?? Positive(found.Anilist), own.Mal ?? Positive(found.MyAnimeList), own.Kitsu ?? Positive(found.Kitsu),
            own.AniDb ?? Positive(found.AniDb));
    }

    private static int? Positive(int? id) => id > 0 ? id : null;
}
