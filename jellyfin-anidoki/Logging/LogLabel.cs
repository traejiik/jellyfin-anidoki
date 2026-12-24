using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Logging;

/// <summary>
/// What a line in AniDōki's log file belongs to: "[Sync 14d15dc7]", "[Discord]". Set as a logging scope, so every line
/// written inside it carries the label whichever class writes it. The innermost label wins, and a line outside any label
/// takes one from its class (<see cref="ForClass"/>).
/// </summary>
internal static class LogLabel {
    public const string Property = "LogLabel";

    /// <summary>Labels every line until the result is disposed.</summary>
    public static IDisposable? Label(this ILogger logger, string label, Guid? id = null) =>
        logger.BeginScope(new Dictionary<string, object> { [Property] = Text(label, id) });

    public static string Text(string label, Guid? id) => id is Guid known ? $"{label} {Short(known)}" : label;

    /// <summary>The part of an ID the log shows: enough to search for, and the start of the full one.</summary>
    public static string Short(Guid id) => id.ToString()[..8];

    /// <summary>The label for a class whose lines are usually about one thing; null for a class that does many callers' work.</summary>
    public static string? ForClass(string category) => category[(category.LastIndexOf('.') + 1)..] switch {
        "AniDokiLogFile" or "Plugin" or "PluginPagesCleanup" or "CompletionRequeue" => "Startup",
        "PlaybackListener" or "PlaybackSegmentReader" or "UserDataServerEntry" => "Playback",
        "WatchedToggleTrigger" or "ManualMarkRequestFilter" or "ManualMarkService" or "ManualMarkWorker" => "Marks",
        "RetryWorker" or "RetryQueue" => "Retries",
        "WatchCheckpointWriter" or "OperationRunner" => "Upkeep",
        "DiscordNotificationDispatcher" => "Discord",
        "NotificationDeliveryService" => "Toasts",
        "AuthController" => "Sign-in",
        "AnimeListSource" => "Anime list",
        "SeriesDetails" or "SeriesProgressReader" or "RelatedMerger" => "Popup",
        "MatchSweepService" or "MatchLibrary" => "Matches",
        "SettingsController" or "PagesController" or "AnimeLibrarySeeding" => "Settings",
        _ => null
    };
}
