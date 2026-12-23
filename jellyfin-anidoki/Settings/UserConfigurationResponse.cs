using System;
using System.Linq;
using jellyfin_anidoki.Auth;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Trackers;

namespace jellyfin_anidoki.Settings;

public sealed class UserConfigurationResponse {
    public UserConfigurationResponse(UserConfig? config) {
        PlanToWatchOnly = config?.PlanToWatchOnly ?? true;
        RewatchCompleted = config?.RewatchCompleted ?? true;
        AddUnlistedAnime = config?.AddUnlistedAnime ?? false;
        ShowLogNotifications = config?.ShowLogNotifications ?? true;
        ShowAttentionNotifications = config?.ShowAttentionNotifications ?? true;
        TrackerThresholdPercent = config?.TrackerThresholdPercent;
        SeekProtection = config?.SeekProtection;
        CustomSkipPercent = config?.CustomSkipPercent;
        RecogniseSegments = config?.RecogniseSegments;
        DefaultTracker = config?.DefaultTracker;
        ConnectedProviders = config?.UserApiAuth?
            .Where(auth => !string.IsNullOrWhiteSpace(auth.AccessToken))
            .Select(auth => auth.Name).Distinct().ToArray() ?? Array.Empty<ApiName>();
    }

    public bool PlanToWatchOnly { get; }
    public bool RewatchCompleted { get; }
    public bool AddUnlistedAnime { get; }
    public bool ShowLogNotifications { get; }
    public bool ShowAttentionNotifications { get; }
    public int? TrackerThresholdPercent { get; }
    public SeekProtection? SeekProtection { get; }
    public int? CustomSkipPercent { get; }
    public bool? RecogniseSegments { get; }
    public ApiName? DefaultTracker { get; }
    public ApiName[] ConnectedProviders { get; }
}
