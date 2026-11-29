using System.Collections.Generic;
using System.Linq;
using jellyfin_anidoki.Settings;

namespace jellyfin_anidoki.Trackers;

/// <summary>
/// The order a user's linked trackers are shown in: the default they chose first, then the rest in the order they
/// linked them. Your anime opens on the first, and the popup and the lists put it first.
/// </summary>
public static class TrackerOrder {
    /// <summary>The user's linked trackers, each once, their default first. Empty for a user with nothing linked.</summary>
    public static IReadOnlyList<ApiName> For(UserConfig? config) {
        var linked = (config?.UserApiAuth ?? []).Select(link => link.Name).Distinct().ToList();
        if (config?.DefaultTracker is { } chosen && linked.Remove(chosen))
            linked.Insert(0, chosen);
        return linked;
    }

    /// <summary>providers in that order; any it does not name follow in <see cref="ApiName"/> order.</summary>
    public static IEnumerable<ApiName> Sort(IEnumerable<ApiName> providers, IReadOnlyList<ApiName> order) =>
        providers.OrderBy(provider => order.IndexOf(provider) is var index and >= 0 ? index : int.MaxValue).ThenBy(provider => provider);

    private static int IndexOf(this IReadOnlyList<ApiName> order, ApiName provider) {
        for (int index = 0; index < order.Count; index++) {
            if (order[index] == provider)
                return index;
        }
        return -1;
    }
}
