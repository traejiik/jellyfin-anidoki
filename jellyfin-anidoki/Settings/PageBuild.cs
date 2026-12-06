namespace jellyfin_anidoki.Settings;

/// <summary>
/// The build a settings page was served with. A page left open across an update runs its old script, which would save
/// without the settings it does not know; its saves are refused instead (<see cref="CurrentPageAttribute"/>).
/// </summary>
internal static class PageBuild {
    /// <summary>The request header every settings page sends (<c>CommonJs.js</c>).</summary>
    internal const string Header = "X-AniDoki-Page";

    /// <summary>Replaced by <see cref="Current"/> when <c>common.js</c> is served.</summary>
    internal const string Token = "__ANIDOKI_PAGE_BUILD__";

    internal const string OutdatedMessage = "AniDōki was updated. Reload this page to see the new settings.";

    /// <summary>This build: every build, a local one too, is a new page, as for the notification script.</summary>
    internal static string Current { get; } = typeof(PageBuild).Assembly.ManifestModule.ModuleVersionId.ToString("N");
}
