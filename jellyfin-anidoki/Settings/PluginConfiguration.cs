using jellyfin_anidoki.Auth;
using jellyfin_anidoki.Playback;
using MediaBrowser.Model.Plugins;

namespace jellyfin_anidoki.Settings;
/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration {

    /// <summary>
    /// Custom user configuration details.
    /// </summary>
    public UserConfig[]? UserConfig { get; set; }

    /// <summary>
    /// Authentication details of the anime API providers.
    /// </summary>
    public ProviderApiAuth[]? ProviderApiAuth { get; set; }

    /// <summary>
    /// Which libraries hold anime. Empty until an admin chooses; until then every library is scanned as Dedicated.
    /// </summary>
    public AnimeLibrary[] AnimeLibraries { get; set; } = [];

    /// <summary>True once 2.0.0 has seeded <see cref="AnimeLibraries"/> from the users' earlier choices, so it runs once (D9).</summary>
    public bool AnimeLibrariesSeeded { get; set; }

    /// <summary>Which users chose each seeded library, for the admin's note; emptied when the admin saves a choice or dismisses it.</summary>
    public AnimeLibrarySeed[] AnimeLibrarySeeds { get; set; } = [];

    /// <summary>
    /// Overriden callback URL set if the user is using Jellyfin over the internet. Generally should not be set if the user is on LAN.
    /// </summary>
    public string? callbackUrl { get; set; }

    /// <summary>
    /// The URL to redirect the user to on successful authentication.
    /// </summary>
    public string? callbackRedirectUrl { get; set; }

    /// <summary>
    /// Save location of the anime list.
    /// </summary>
    public string? animeListSaveLocation { get; set; }

    /// <summary>
    /// Whether or not marking an episode/movie as watched sends an update to the provider API.
    /// </summary>
    public bool watchedTickboxUpdatesProvider { get; set; }

    /// <summary>
    /// Shikimori app name, which is required on all Shikimori API calls
    /// </summary>
    public string? shikimoriAppName { get; set; }

    /// <summary>
    /// True to update all simkl series episodes to current point.
    /// </summary>
    public bool simklUpdateAll { get; set; } = true;
    /// <summary>
    /// Set once <see cref="simklUpdateAll"/> has been switched on after the release where it started working. Before it,
    /// "off" was ignored, so every user got every episode; turning it on once keeps that, and "off" now holds.
    /// </summary>
    public bool simklUpdateAllHonoured { get; set; }

    /// <summary>
    /// True (the default from 1.5.0) to let saved matches decide what syncs write. Off, they are only compared and
    /// noted, and saved matches stay. A configuration saved without the field reads as on; an explicit false is kept.
    /// </summary>
    public bool applySavedMatches { get; set; } = true;

    /// <summary>
    /// The completion percentage for users who have not chosen their own: 60 to the server's <c>MaxResumePct</c> in steps
    /// of 5, or null (the default) to update the trackers when the player exits, at Jellyfin's own percentage.
    /// </summary>
    public int? DefaultTrackerThresholdPercent { get; set; }

    /// <summary>How much skipping a watch may hold and still count, for users who have not chosen their own. A configuration saved before 3.0.0 has the default too.</summary>
    public SeekProtection DefaultSeekProtection { get; set; } = SeekProtection.Balanced;

    /// <summary>The share of the runtime that may be skipped under <see cref="SeekProtection.Custom"/>, 0 to <see cref="SeekPolicy.MaxCustomPercent"/>.</summary>
    public int DefaultCustomSkipPercent { get; set; } = SeekPolicy.DefaultCustomPercent;

    /// <summary>Whether skipping an opening, ending or other media segment costs none of the allowance, for users who have not chosen.</summary>
    public bool DefaultRecogniseSegments { get; set; } = true;

    /// <summary>
    /// Which settings this configuration has been started with: 0 before 3.0.0, then <see cref="CurrentSettingsVersion"/>. A later
    /// change of a default can use it to tell a server that has run with the old one from a new or older one.
    /// </summary>
    public int SettingsVersion { get; set; }

    /// <summary>1: seek protection and segment recognition (3.0.0).</summary>
    public const int CurrentSettingsVersion = 1;

    /// <summary>Seconds a confirmation toast stays on the settings and Matches pages (<see cref="MessageTiming"/>).</summary>
    public int ToastSeconds { get; set; } = MessageTiming.DefaultToastSeconds;

    /// <summary>Seconds a tracker-update notification stays after playback (<see cref="MessageTiming"/>).</summary>
    public int NotificationSeconds { get; set; } = MessageTiming.DefaultNotificationSeconds;

    /// <summary>
    /// Phase 8 D8: whether users set up their own notifications (toasts, attention toasts, Discord). When false, everyone gets
    /// toasts and nothing goes to Discord; users' own settings are kept (<see cref="NotificationPermission"/>).
    /// </summary>
    public bool AllowUserNotifications { get; set; } = true;

    /// <summary>
    /// True (the default) to write AniDoki's Debug lines to its own log file as well as Information and above.
    /// Jellyfin's log keeps its own level either way.
    /// </summary>
    public bool LogFileDebug { get; set; } = true;

    /// <summary>
    /// True to update NSFW anime.
    /// </summary>
    public bool updateNsfw { get; set; }

    /// <summary>
    /// How long the memory cache holds onto users authentication details in minutes.
    /// </summary>
    public long authenticationLinkExpireTimeMinutes { get; set; }

    /// <summary>
    /// Custom ARM server base URL.
    /// </summary>
    public string? armServerBaseUrl { get; set; }

    /// <summary>
    /// True to enable user authentication pages.
    /// </summary>
    public bool enableUserPages { get; set; }

    /// <summary>
    /// The custom domain for the Shikimori provider.
    /// </summary>
    public string? shikimoriDomain { get; set; }
}
