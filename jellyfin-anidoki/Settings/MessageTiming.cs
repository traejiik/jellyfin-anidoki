namespace jellyfin_anidoki.Settings;

/// <summary>
/// How long AniDōki's messages stay on screen, as the admin chose it: confirmation toasts on the settings and Matches
/// pages, and tracker-update notifications after playback. A value outside the allowed range reads as the default.
/// </summary>
public static class MessageTiming {
    public const int Minimum = 2;
    public const int Maximum = 30;
    public const int DefaultToastSeconds = 5;
    public const int DefaultNotificationSeconds = 6;

    public static int Seconds(int chosen, int fallback) => chosen is >= Minimum and <= Maximum ? chosen : fallback;

    public static int ToastSeconds(PluginConfiguration? configuration) =>
        Seconds(configuration?.ToastSeconds ?? DefaultToastSeconds, DefaultToastSeconds);

    public static int NotificationSeconds(PluginConfiguration? configuration) =>
        Seconds(configuration?.NotificationSeconds ?? DefaultNotificationSeconds, DefaultNotificationSeconds);
}
