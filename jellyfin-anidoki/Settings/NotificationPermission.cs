namespace jellyfin_anidoki.Settings;

/// <summary>
/// Phase 8 D8: whether users set up their own notifications. While the admin manages them, every user gets toasts and
/// attention toasts, and nothing goes to Discord; each user's stored choices are ignored, never changed, so turning it back
/// on restores them.
/// </summary>
public static class NotificationPermission {
    public const string ManagedMessage = "Your administrator manages notifications.";

    /// <summary>Whether users' own notification settings apply (<see cref="PluginConfiguration.AllowUserNotifications"/>).</summary>
    public static bool UsersChoose(PluginConfiguration? configuration) => configuration?.AllowUserNotifications ?? true;

    /// <summary>Whether a playback update toasts for this user.</summary>
    public static bool ShowToasts(PluginConfiguration? configuration, UserConfig? user) =>
        !UsersChoose(configuration) || (user?.ShowLogNotifications ?? true);

    /// <summary>Whether an update that needs attention toasts for this user (only asked while <see cref="ShowToasts"/> is true).</summary>
    public static bool ShowAttention(PluginConfiguration? configuration, UserConfig? user) =>
        !UsersChoose(configuration) || (user?.ShowAttentionNotifications ?? true);
}
