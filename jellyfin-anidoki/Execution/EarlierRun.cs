using System.Collections.Generic;
using System.Linq;
using jellyfin_anidoki.Planning;
using jellyfin_anidoki.Trackers;

namespace jellyfin_anidoki.Execution;

/// <summary>What earlier runs of the same update did, by tracker, so running it again repeats nothing.</summary>
/// <param name="Finished">Trackers that need nothing more; they are not asked again.</param>
/// <param name="Unfinished">Trackers that may already hold the update. One that is in neither was never written to.</param>
public sealed record EarlierRuns(IReadOnlySet<ApiName> Finished, IReadOnlyDictionary<ApiName, EarlierRun> Unfinished) {
    public static readonly EarlierRuns None = new(new HashSet<ApiName>(), new Dictionary<ApiName, EarlierRun>());
}

/// <summary>
/// What an earlier run sent to one tracker. Every other change can be planned again from the entry's current state, but a
/// finished rewatch of a completed entry adds one to its count each time, so it is repeated only when the first is known not to
/// have arrived.
/// </summary>
/// <param name="PlannedAgainst">Each entry it sent a change to, as the entry was before.</param>
/// <param name="MayHaveSentMore">The run was cut off, so a change may have arrived without being recorded here.</param>
public sealed record EarlierRun(IReadOnlyList<EntryState> PlannedAgainst, bool MayHaveSentMore) {
    /// <param name="read">The entry as it is now.</param>
    /// <param name="reportsRewatchCount">Whether the tracker's reads would show that the count went up.</param>
    public PlanDecision Guard(PlanDecision decision, EntryState read, bool reportsRewatchCount) {
        // An entry still being rewatched shows by itself that the finish did not arrive.
        if (decision is not Write { Change.Rewatch: RewatchTransition.Finish, PlannedAgainst.List.Rewatching: false })
            return decision;
        List<EntryState> before = PlannedAgainst.Where(entry => entry.Entry.Id == read.Entry.Id && entry.Entry.AlternativeId == read.Entry.AlternativeId).ToList();
        if (before.Count == 0)
            return MayHaveSentMore ? new Skip("rewatch-unclear") : decision;
        if (!before.Exists(entry => Executor.SameEntry(entry, read)))
            return new NoChange("already-watched");
        return reportsRewatchCount ? decision : new Skip("rewatch-unclear");
    }
}
