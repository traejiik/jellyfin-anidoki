using System;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Resolution;
using jellyfin_anidoki.Trackers;
using Microsoft.Extensions.Caching.Memory;

namespace jellyfin_anidoki.Progress;

/// <summary>
/// The automatic match last found for a season on a tracker, kept a few minutes: the popup asks for its progress, its
/// related entries and its airing date apart, and each needs the same match. Only which entries a season maps to is kept,
/// never list state. A season nothing was found for is looked up again.
/// </summary>
public sealed class RecentMatches(IMemoryCache cache) {
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    internal async Task<DerivedSegmentation> Get(LibrarySource source, Guid userId, ApiName provider, Func<Task<DerivedSegmentation>> derive) {
        // A new episode, or other provider IDs or library settings, can change the match.
        string ids = string.Join(',', source.Info.Fingerprint.OrderBy(id => id.Key, StringComparer.Ordinal).Select(id => $"{id.Key}={id.Value}"));
        var key = (nameof(RecentMatches), userId, provider, source.Info.SourceKey, string.Join(',', source.Episodes), ids, source.Last.IdsOnly);
        if (cache.TryGetValue(key, out DerivedSegmentation? recent) && recent != null)
            return recent;
        DerivedSegmentation derived = await derive();
        if (derived.Match != null)
            cache.Set(key, derived, Lifetime);
        return derived;
    }
}
