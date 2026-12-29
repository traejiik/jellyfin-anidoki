using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using jellyfin_anidoki;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers.Mal;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace jellyfin_anidoki_unit_tests;

/// <summary>
/// The ARM client and the anime list as tests build them. With no <paramref name="configuration"/> they read the plugin's
/// settings as the server's registration does; a test that depends on a setting passes its own.
/// </summary>
internal static class IdServices {
    /// <summary>An ARM client whose HTTP factory answers nothing, for tests that never reach ARM.</summary>
    public static ArmClient Arm() => Arm(new Mock<IHttpClientFactory>().Object);

    /// <summary>An anime list whose HTTP factory answers nothing, for tests that never reach the list.</summary>
    public static AnimeListSource AnimeList() => AnimeList(new Mock<IHttpClientFactory>().Object);

    public static ArmClient Arm(IHttpClientFactory http, PluginConfiguration? configuration = null) =>
        new(http, NullLogger<ArmClient>.Instance, () => configuration ?? Plugin.Instance?.PluginConfiguration);

    /// <summary>The ID a lookup asks ARM about, from the body it sent: {"anidb":7} is anidb 7.</summary>
    public static (string Source, int Id) ArmQuestion(string? body) {
        var asked = JsonSerializer.Deserialize<Dictionary<string, int>>(body!)!.Single();
        return (asked.Key, asked.Value);
    }

    /// <summary>What ARM answers <paramref name="body"/> with: <paramref name="ids"/>, holding the ID that was asked about.</summary>
    public static string ArmAnswer(string? body, ArmClient.OfflineDatabaseResponse ids) {
        var (source, id) = ArmQuestion(body);
        return JsonSerializer.Serialize(new ArmClient.OfflineDatabaseResponse {
            AniDb = source == "anidb" ? id : ids.AniDb,
            Anilist = source == "anilist" ? id : ids.Anilist,
            MyAnimeList = source == "myanimelist" ? id : ids.MyAnimeList,
            Kitsu = source == "kitsu" ? id : ids.Kitsu
        });
    }

    public static AnimeListSource AnimeList(IHttpClientFactory http, IApplicationPaths? paths = null, PluginConfiguration? configuration = null) =>
        new(http, paths ?? new Mock<IApplicationPaths>().Object, NullLogger<AnimeListSource>.Instance,
            () => configuration ?? Plugin.Instance?.PluginConfiguration);
}
