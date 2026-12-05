using System;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;

namespace jellyfin_anidoki.Notifications;

/// <summary>
/// Phase 7 D8: which tracker writes the viewer may undo. Undo restores the entry as it was read before the write, so it needs
/// that reading, an entry that was already on the list (undo never deletes) and a write that left rewatching alone.
/// The collector asks when it records an outcome; the undo route (<c>Progress/UndoController</c>) asks again, with the time.
/// </summary>
public static class UndoEligibility {
    /// <summary>How long after its operation finished a write can still be undone.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>Whether this write may be undone, apart from its age.</summary>
    public static bool Allows(OperationKind kind, OutcomeKind outcome, bool meaningful, Status? confirmedStatus,
        EntryChange? plannedChange, EntryState? plannedAgainst) =>
        kind is OperationKind.Playback or OperationKind.WatchedToggle or OperationKind.ConfirmedManual or OperationKind.Retry
        && outcome == OutcomeKind.Confirmed
        && meaningful
        && plannedAgainst?.List is { Rewatching: false }
        && plannedChange is { Rewatch: RewatchTransition.None }
        && confirmedStatus != Status.Rewatching;

    /// <summary>Whether the operation has finished, and less than <see cref="Window"/> ago.</summary>
    public static bool Within(DateTimeOffset? finished, DateTimeOffset now) =>
        finished is { } at && now - at < Window;
}
