using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;


namespace jellyfin_anidoki.Notifications;

public enum OutcomeKind { Confirmed, NoChange, Skipped, Unresolved, Failed, Unconfirmed }

/// <param name="Reason">An Unresolved outcome's resolver reason code (no-cour-covers-episode, not-found…), for the toast's
/// wording; empty otherwise. Never free text, and not stored in history, which keeps the resolver's note instead.</param>
public sealed record ProviderWriteOutcome(ApiName Provider, string TargetId, string TargetTitle,
    OutcomeKind Kind, int? ConfirmedProgress, Status? ConfirmedStatus, bool StatusOnly,
    string Step, bool MeaningfulChange, string Reason = "");
