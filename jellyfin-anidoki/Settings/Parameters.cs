using System.Collections.Generic;
using System.Dynamic;
using jellyfin_anidoki.Playback;

namespace jellyfin_anidoki.Settings;

public class Parameters {
    public string? localIpAddress { get; set; }
    public int localPort { get; set; }
    public bool https { get; set; }
    public List<ExpandoObject>? providerList { get; set; }
    public List<ExpandoObject>? libraries { get; set; }
    /// <summary>The server's played percentage (Jellyfin's <c>MaxResumePct</c>), which caps a user's completion percentage.</summary>
    public int maxResumePct { get; set; }

    /// <summary>The admin's default completion percentage as it applies on this server, or null for player exit.</summary>
    public int? defaultThresholdPercent { get; set; }

    /// <summary>The admin's default seek protection, custom allowance and segment recognition, as they apply to a user without their own.</summary>
    public SeekProtection defaultSeekProtection { get; set; }
    public int defaultCustomSkipPercent { get; set; }
    public bool defaultRecogniseSegments { get; set; }

    /// <summary>Phase 8 D8: whether users set up their own notifications; false while the admin manages them.</summary>
    public bool userNotifications { get; set; } = true;

    /// <summary>Seconds a confirmation toast stays, as the admin chose it.</summary>
    public int toastSeconds { get; set; } = MessageTiming.DefaultToastSeconds;
}
