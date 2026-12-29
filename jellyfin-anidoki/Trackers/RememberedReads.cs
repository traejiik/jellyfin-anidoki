using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace jellyfin_anidoki.Trackers;

/// <summary>
/// A tracker that asks for each entry and each entry's relations once. Matching walks the same entries several times, and
/// every request waits its turn, so one view would otherwise wait for answers it already has. Make one per view and drop
/// it: it never expires, so it must not outlive the view it was made for. An answer that could not be read is not kept.
/// </summary>
internal sealed class RememberedReads : ITrackerProvider {
    private readonly ITrackerProvider _tracker;
    private readonly Dictionary<EntryRef, EntryState> _entries = new();
    private readonly Dictionary<EntryRef, IReadOnlyList<EntryRelation>> _relations = new();

    private RememberedReads(ITrackerProvider tracker) => _tracker = tracker;

    /// <returns><paramref name="tracker"/> itself when it already remembers its reads.</returns>
    public static RememberedReads Of(ITrackerProvider tracker) => tracker as RememberedReads ?? new RememberedReads(tracker);

    public ApiName Name => _tracker.Name;

    public ProviderCapabilities Capabilities => _tracker.Capabilities;

    public async Task<EntryState?> ReadEntry(EntryRef entry, CancellationToken cancellationToken) {
        if (_entries.TryGetValue(entry, out EntryState? known))
            return known;
        EntryState? read = await _tracker.ReadEntry(entry, cancellationToken);
        if (read != null)
            _entries[entry] = read;
        return read;
    }

    public async Task<IReadOnlyList<EntryRelation>?> GetRelations(EntryRef entry, CancellationToken cancellationToken) {
        if (_relations.TryGetValue(entry, out var known))
            return known;
        var read = await _tracker.GetRelations(entry, cancellationToken);
        if (read != null)
            _relations[entry] = read;
        return read;
    }

    public Task<IReadOnlyList<EntryCandidate>> Search(string title, CancellationToken cancellationToken) => _tracker.Search(title, cancellationToken);

    public Task<EntryRef?> FindByCrossIds(ResolvedIds ids, string title, MediaKind kind, CancellationToken cancellationToken) =>
        _tracker.FindByCrossIds(ids, title, kind, cancellationToken);

    public Task<ScoreFormat?> ReadScoreFormat(CancellationToken cancellationToken) => _tracker.ReadScoreFormat(cancellationToken);

    public Task<WriteReceipt?> Apply(EntryState current, EntryChange change, CancellationToken cancellationToken) {
        _entries.Clear();
        return _tracker.Apply(current, change, cancellationToken);
    }
}
