using System;

namespace jellyfin_anidoki.Settings;

/// <summary>
/// Whether a user can open their AniDōki settings page: the admin turned user pages on and Plugin Pages, which serves the
/// page's route (<c>#/userpluginsettings.html</c>), is installed. Every link to that page asks this, so none leads nowhere.
/// </summary>
internal static class UserPages {
    private static readonly object Gate = new();
    private static readonly Func<bool> Lookup = () => PluginPagesRuntime.Find() != null;
    private static Func<bool> _probe = Lookup;
    private static bool? _pluginPagesLoaded;

    /// <summary>User pages are on and their settings page has a route.</summary>
    internal static bool Available => ConfigHelper.UserPagesEnabled() && PluginPagesLoaded;

    /// <summary>
    /// Whether Plugin Pages is loaded, looked up on first use and kept for the process: installing or removing a plugin
    /// needs a restart. First use is a request, after Jellyfin loaded every plugin.
    /// </summary>
    internal static bool PluginPagesLoaded {
        get {
            lock (Gate)
                return _pluginPagesLoaded ??= _probe();
        }
    }

    /// <summary>Test seam: replaces the Plugin Pages lookup (null restores it), and forgets the kept answer.</summary>
    internal static void UseProbe(Func<bool>? probe) {
        lock (Gate) {
            _probe = probe ?? Lookup;
            _pluginPagesLoaded = null;
        }
    }
}
