using System;

namespace jellyfin_anidoki.Notifications;

/// <summary>Where a confirmed result goes once its wait is over.</summary>
public enum DeliveryChoice {
    /// <summary>Post it to Discord.</summary>
    Discord,

    /// <summary>Send nothing: the session that played fetched its toast.</summary>
    Skip,

    /// <summary>Show it as Jellyfin's own message in the session that played.</summary>
    Native
}

/// <summary>Whether a result is queued for Discord, and whether it first waits to see if Jellyfin showed it.</summary>
public sealed record QueueDecision(bool Queue, bool Wait);

/// <summary>
/// Phase 7 D10: Discord only when Jellyfin could not show the result. "Always" (the default) queues every result at once, as
/// before. Under "only when", a playback result waits <see cref="Wait"/> for its session to fetch the toast; a result without a
/// session (a watched mark from another app, a retry, the legacy task) could not have been shown, so it sends at once; and a
/// manual card never goes to Discord, because the card is the delivery.
/// </summary>
public static class DeliveryGate {
    /// <summary>Longer than the hidden-tab poll (15 s), with margin.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    public static QueueDecision AtEnqueue(bool onlyWhenUnseen, SyncNotificationTrigger trigger, bool hasSession) =>
        !onlyWhenUnseen ? new(true, false)
        : trigger == SyncNotificationTrigger.ConfirmedManual ? new(false, false)
        : new(true, hasSession);

    /// <summary>The choice for a result that waited, with the user's setting as it is now.</summary>
    public static DeliveryChoice AtDue(bool onlyWhenUnseen, bool seen, bool canShowMessage) =>
        !onlyWhenUnseen ? DeliveryChoice.Discord
        : seen ? DeliveryChoice.Skip
        : canShowMessage ? DeliveryChoice.Native
        : DeliveryChoice.Discord;
}
