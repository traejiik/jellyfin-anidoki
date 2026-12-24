using System;
using System.Linq;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Settings;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Notifications;

internal sealed record PlaybackNotificationContext(Guid OperationId, Guid UserId, string? SessionId,
    Guid SourceItemId, string SourceTitle, int? SourceEpisode, bool IsMovie) {
    /// <summary>The watch the update is for, the same one its playback log lines name. It stays on the server.</summary>
    internal Guid WatchId { get; init; }

    internal static PlaybackNotificationContext Capture(BaseItem item, SessionInfo? session) => new(Guid.NewGuid(),
        session?.UserId ?? Guid.Empty, session?.Id, item.Id,
        item is Episode episode ? episode.SeriesName ?? item.Name : item.Name,
        item is Episode e ? e.IndexNumber : null, item is Movie);
}

internal static class PlaybackNotificationPublisher {
    internal static void Publish(PlaybackOutcomeCollector collector, PlaybackNotificationContext context, Guid user,
        NotificationEventStore store, ILogger logger) {
        if (context.UserId != user || user == Guid.Empty || string.IsNullOrWhiteSpace(context.SessionId))
            return;
        ProviderWriteOutcome[] outcomes = collector.Outcomes;
        ToastKind kind = ToastWorthiness.Classify(outcomes).Kind;
        if (kind == ToastKind.Silent)
            return;
        try {
            var configuration = Plugin.Instance?.PluginConfiguration;
            var config = configuration?.UserConfig?.FirstOrDefault(c => c.UserId == user);
            if (!NotificationPermission.ShowToasts(configuration, config))
                return;
            if (kind == ToastKind.Attention && !NotificationPermission.ShowAttention(configuration, config))
                return;
            store.Publish(new(Guid.NewGuid(), context.OperationId, 0, DateTimeOffset.UtcNow, user, context.SessionId,
                context.SourceItemId, context.SourceTitle, context.SourceEpisode, context.IsMovie, outcomes));
        } catch (Exception error) {
            using IDisposable? label = logger.Label("Toasts");
            logger.LogWarning(error, "Could not show the result on screen; trackers were still updated");
        }
    }
}
