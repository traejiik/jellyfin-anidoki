using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;


namespace jellyfin_anidoki.Notifications;

public enum OutcomeKind { Confirmed, NoChange, Skipped, Unresolved, Failed, Unconfirmed }

/// <param name="Reason">An Unresolved outcome's resolver reason code (no-cour-covers-episode, not-found…), for the toast's
/// wording; empty otherwise. Never free text, and not stored in history, which keeps the resolver's note instead.</param>
/// <param name="EarlierPart">The outcome is for a part of the sequel walk before the played entry, so the toast can tell its
/// skip from the played entry's own. Not stored in history.</param>
/// <param name="Undoable">The toast or card may offer to undo this write (<see cref="UndoEligibility"/>), as the collector saw it
/// with its detail. The undo route checks again. Not stored in history.</param>
/// <param name="Retrying">A failed outcome whose tracker the retry queue will try again, as the operation settled it
/// (<see cref="Operations.OperationContext.SettleRetries"/>), so a message never promises a retry that was not queued. Not stored in history.</param>
public sealed record ProviderWriteOutcome(ApiName Provider, string TargetId, string TargetTitle,
    OutcomeKind Kind, int? ConfirmedProgress, Status? ConfirmedStatus, bool StatusOnly,
    string Step, bool MeaningfulChange, string Reason = "", bool EarlierPart = false, bool Undoable = false, bool Retrying = false);
