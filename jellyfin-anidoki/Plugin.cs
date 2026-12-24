using System;
using System.Collections.Generic;
using System.Reflection;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;


namespace jellyfin_anidoki;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages {
    private readonly ILogger<Plugin> _logger;

    private readonly SecretStore _secrets;

    public Plugin(IApplicationPaths applicationPaths,
        IServerConfigurationManager serverConfigurationManager,
        IXmlSerializer xmlSerializer,
        ILogger<Plugin> logger) : base(applicationPaths, xmlSerializer) {
        _logger = logger;
        Instance = this;
        Database = AniDokiDatabase.ForDataPath(applicationPaths.DataPath);
        _secrets = new SecretStore(Database);
        LoadCredentials();
        HonourSimklUpdateAll();
        StampSettingsVersion();
        Logging.AniDokiLogFile.IncludeDebugLines(PluginConfiguration.LogFileDebug);
        if (Logging.AniDokiLogFile.Folder == null)
            _logger.LogWarning("Could not set up the AniDoki log file, writing to Jellyfin's log only");
        try {
            if (PluginConfiguration.enableUserPages)
                CheckPluginPages(applicationPaths, serverConfigurationManager);
            else
                RemovePluginPages(applicationPaths);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) {
            _logger.LogWarning(error, "Could not add the AniDoki page for users");
        }
    }

    public override string Name => "AniDoki";
    public override Guid Id => Guid.Parse("dceb799c-238e-4a33-aa5e-14fc0b1efe9d");
    public override string Description => "Synchronize anime watch status between Jellyfin and anime tracking sites.";
    public PluginConfiguration PluginConfiguration => Configuration;
    public static Plugin? Instance { get; private set; }

    /// <summary>The plugin database. Check <see cref="StorageError"/> before relying on it.</summary>
    public AniDokiDatabase Database { get; }

    /// <summary>
    /// Why stored credentials cannot be used, or null. While set, syncs pause and saves are refused, so a save can
    /// never drop credentials that are only in the old XML file.
    /// </summary>
    public string? StorageError { get; private set; }

    private bool _loadingConfiguration;

    private void LoadCredentials() {
        // Read old credentials before touching Configuration: if the XML is unreadable, Jellyfin replaces it with defaults on load.
        Dictionary<SecretKey, string> legacy = new();
        string? legacyError = null;
        try {
            legacy = LegacySecrets.Read(ConfigurationFilePath);
        } catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException) {
            legacyError = $"Credentials in {ConfigurationFilePath} could not be read: {error.Message}";
        }
        // Jellyfin may save default settings while loading the file. Those saves must not replace stored credentials.
        _loadingConfiguration = true;
        try {
            _ = Configuration;
        } finally {
            _loadingConfiguration = false;
        }
        StorageError = Database.Failure ?? legacyError;
        if (StorageError != null) {
            _logger.LogError("AniDoki database unavailable ({StorageError}); trackers are not updated and settings cannot be saved", StorageError);
            return;
        }
        try {
            var credentials = _secrets.ReadAll();
            // Anything still in the XML was written after the last move (for example by an older version), so it wins.
            foreach (var (key, value) in legacy)
                credentials[key] = value;
            lock (Configuration)
                SecretOverlay.Apply(Configuration, credentials);
            if (legacy.Count == 0)
                return;
            SaveConfiguration();
            var stored = _secrets.ReadAll();
            if (legacy.Any(pair => !stored.TryGetValue(pair.Key, out var value) || value != pair.Value)) {
                StorageError = "Credentials moved from the plugin configuration could not be confirmed in the AniDoki database";
                _logger.LogError("AniDoki database unavailable ({StorageError}); trackers are not updated and settings cannot be saved", StorageError);
                return;
            }
            _logger.LogInformation("Moved {Count} {Noun} from the settings file into the database", legacy.Count, Logging.LogText.Plural(legacy.Count, "sign-in"));
        } catch (Exception error) when (error is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or IOException) {
            StorageError = $"Credentials could not be loaded: {error.Message}";
            _logger.LogError("AniDoki database unavailable ({StorageError}); trackers are not updated and settings cannot be saved", StorageError);
        }
    }

    /// <summary>
    /// Until 1.7.2 the Simkl "update all episodes" switch was ignored and every write sent every episode. Turn it on once,
    /// so nobody's Simkl history changes with the fix; an admin who turns it off afterwards keeps it off.
    /// </summary>
    private void HonourSimklUpdateAll() {
        // Saves are refused while storage is unavailable; the next start tries again.
        if (StorageError != null || PluginConfiguration.simklUpdateAllHonoured)
            return;
        PluginConfiguration.simklUpdateAll = true;
        PluginConfiguration.simklUpdateAllHonoured = true;
        SaveConfiguration();
        _logger.LogInformation("Turned on \"update every episode\" for Simkl, already in effect before");
    }

    /// <summary>Notes that this server has started with the current settings, new ones at their defaults.</summary>
    private void StampSettingsVersion() {
        if (StorageError != null || PluginConfiguration.SettingsVersion >= PluginConfiguration.CurrentSettingsVersion)
            return;
        PluginConfiguration.SettingsVersion = PluginConfiguration.CurrentSettingsVersion;
        try {
            SaveConfiguration();
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) {
            // Only a note, and the next start writes it again.
            _logger.LogWarning("Could not save the settings version: {ErrorMessage}", error.Message);
        }
    }

    public override void SaveConfiguration() => SaveConfiguration(Configuration);

    /// <summary>Writes credentials to the database first, then the XML; if the database write fails, nothing is written.</summary>
    public override void SaveConfiguration(PluginConfiguration config) {
        if (_loadingConfiguration) {
            base.SaveConfiguration(config);
            return;
        }
        if (StorageError != null)
            throw new InvalidOperationException($"AniDoki settings were not saved because storage is unavailable: {StorageError}");
        _secrets.ReplaceAll(SecretOverlay.Extract(config));
        base.SaveConfiguration(config);
        Logging.AniDokiLogFile.IncludeDebugLines(config.LogFileDebug);
    }

    /// <summary>The admin page posts configuration without credentials; carry the current ones over before saving.</summary>
    /// <exception cref="ArgumentException">A new seek setting is not valid; Jellyfin answers 400 and nothing is saved.</exception>
    public override void UpdateConfiguration(BasePluginConfiguration configuration) {
        if (configuration is PluginConfiguration incoming) {
            RefuseInvalidSeekSettings(incoming);
            lock (Configuration)
                SecretOverlay.Apply(incoming, SecretOverlay.Extract(Configuration));
        }
        base.UpdateConfiguration(configuration);
    }

    private void RefuseInvalidSeekSettings(PluginConfiguration incoming) {
        string? problem = SeekPolicy.Problem(incoming.DefaultSeekProtection, Configuration.DefaultSeekProtection);
        foreach (UserConfig user in incoming.UserConfig ?? []) {
            UserConfig? stored = Configuration.UserConfig?.FirstOrDefault(config => config.UserId == user.UserId);
            problem ??= SeekPolicy.Problem(user.SeekProtection, stored?.SeekProtection);
        }
        if (problem != null)
            throw new ArgumentException(problem, nameof(incoming));
    }

    public void CheckPluginPages(IApplicationPaths applicationPaths, IServerConfigurationManager serverConfigurationManager) {
        int pluginPageConfigVersion = 2;
        string pluginPagesConfig = Path.Combine(applicationPaths.PluginConfigurationsPath, "Jellyfin.Plugin.PluginPages", "config.json");

        JsonObject config = new JsonObject();
        if (!File.Exists(pluginPagesConfig)) {
            FileInfo info = new FileInfo(pluginPagesConfig);
            info.Directory?.Create();
        } else {
            config = PluginPagesJson.Parse(File.ReadAllText(pluginPagesConfig));
        }

        if (!config.ContainsKey("pages")) {
            config.Add("pages", new JsonArray());
        }

        if (config["pages"] is not JsonArray pages || pages.Any(page =>
            page is not JsonObject entry ||
            (entry.ContainsKey("Id") && !PluginPagesJson.IsString(entry["Id"], out _)))) {
            throw new JsonException("Plugin Pages configuration contains an invalid pages collection or page ID.");
        }

        JsonObject? hssPageConfig = pages.OfType<JsonObject>().FirstOrDefault(IsOwnPage);

        if (hssPageConfig != null) {
            if (!TryReadVersion(hssPageConfig["Version"], out int? version)) {
                throw new JsonException("AniDoki's Plugin Pages registration contains an invalid version.");
            }

            if ((version ?? 0) < pluginPageConfigVersion) {
                pages.Remove(hssPageConfig);
            }
        }

        if (!pages.OfType<JsonObject>().Any(IsOwnPage)) {
            Assembly? pluginPagesAssembly = PluginPagesRuntime.Find();

            Version earliestVersionWithSubUrls = new Version("2.4.1.0");
            bool supportsSubUrls = pluginPagesAssembly != null && pluginPagesAssembly.GetName().Version >= earliestVersionWithSubUrls;

            string rootUrl = serverConfigurationManager.GetNetworkConfiguration().BaseUrl.TrimStart('/').Trim();
            if (!string.IsNullOrEmpty(rootUrl)) {
                rootUrl = $"/{rootUrl}";
            }

            pages.Add(new JsonObject {
                ["Id"] = typeof(Plugin).Namespace,
                ["Url"] = $"{(supportsSubUrls ? "" : rootUrl)}/AniDoki/settings",
                ["DisplayText"] = "AniDōki",
                ["Icon"] = "sync",
                ["Version"] = pluginPageConfigVersion
            });

            File.WriteAllText(pluginPagesConfig, PluginPagesJson.Serialize(config));
        }
    }

    private static bool IsOwnPage(JsonObject page) =>
        PluginPagesJson.IsString(page["Id"], out var id) && id == typeof(Plugin).Namespace;

    // Plugin Pages has stored the version as both a number and a numeric string.
    private static bool TryReadVersion(JsonNode? node, out int? version) {
        version = null;
        if (node == null)
            return true;
        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue(out int number)) {
            version = number;
            return true;
        }
        if (PluginPagesJson.IsString(node, out var text) && int.TryParse(text, out number)) {
            version = number;
            return true;
        }
        return false;
    }

    public void RemovePluginPages(IApplicationPaths applicationPaths) {
        string path = Path.Combine(applicationPaths.PluginConfigurationsPath,
            "Jellyfin.Plugin.PluginPages", "config.json");
        PluginPagesCleanup.Remove(path, typeof(Plugin).Namespace!, _logger,
            PluginPagesRuntime.RemovePage);
    }

    public override void OnUninstalling() {
        RemovePluginPages(ApplicationPaths);
        try {
            Notifications.NotificationWebIntegration.Remove();
        } catch (Exception error) {
            using IDisposable? label = _logger.Label("Toasts");
            _logger.LogWarning(error, "Could not remove toasts from the Jellyfin page");
        }
        RemoveData();
        base.OnUninstalling();
    }

    private void RemoveData() {
        string directory = Path.GetDirectoryName(Database.FilePath)!;
        try {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            using IDisposable? label = _logger.Label("Uninstall");
            _logger.LogWarning(error, "Could not remove AniDoki's data in \"{DataDirectory}\"", directory);
        }
    }

    public IEnumerable<PluginPageInfo> GetPages() {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "AniDōki",
                EnableInMainMenu = true,
                MenuIcon = "sync",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.ConfigPage.html"
            },
            new PluginPageInfo {
                Name = "AniDoki_ConfigPageJs",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.ConfigPageJs.js"
            },
            new PluginPageInfo {
                Name = "AniDoki_CommonJs",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.CommonJs.js"
            },
            new PluginPageInfo {
                Name = "AniDoki_Styles",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.Anidoki.css"
            },
            new PluginPageInfo {
                Name = "AniDoki_ConfigStateJs",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.ConfigStateJs.js"
            },
            new PluginPageInfo {
                Name = "AniDoki_ConfigPageUserJs",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.ConfigPageUserJs.js"
            },
            new PluginPageInfo {
                Name = "AniDoki_ManualSync",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.ManualSync.html"
            },
            new PluginPageInfo {
                Name = "AniDoki_ManualSyncJs",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.ManualSyncJs.js"
            },
            new PluginPageInfo {
                Name = "AniDoki_Matches",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.Matches.html"
            },
            new PluginPageInfo {
                Name = "AniDoki_MatchesJs",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.MatchesJs.js"
            }
        };
    }

    /// <summary>
    /// Get the views that the plugin serves.
    /// </summary>
    /// <returns>Array of <see cref="PluginPageInfo"/>.</returns>
    public IEnumerable<PluginPageInfo> GetViews() {
        return new[]
        {
            new PluginPageInfo {
                Name = "settings",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.ConfigPageUser.html"
            }
        };
    }
}
