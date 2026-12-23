using System;
using System.IO;
using System.Linq;
using jellyfin_anidoki;
using jellyfin_anidoki.Settings;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests;

[TestFixture, NonParallelizable]
public class PluginIntegrationTests {
    private string _directory = null!;
    private string _pagesPath = null!;
    private Mock<IApplicationPaths> _paths = null!;

    [SetUp]
    public void SetUp() {
        _directory = Path.Combine(Path.GetTempPath(), "anidoki-plugin-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        _pagesPath = Path.Combine(_directory, "Jellyfin.Plugin.PluginPages", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_pagesPath)!);
        _paths = new Mock<IApplicationPaths>();
        _paths.SetupGet(p => p.PluginsPath).Returns(_directory);
        _paths.SetupGet(p => p.PluginConfigurationsPath).Returns(_directory);
        _paths.SetupGet(p => p.DataPath).Returns(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    private Plugin CreatePlugin(bool enableUserPages = false) {
        var xml = new Mock<IXmlSerializer>();
        xml.Setup(s => s.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>()))
            .Returns(new PluginConfiguration { enableUserPages = enableUserPages });
        return new Plugin(_paths.Object, CreateServerConfiguration(),
            xml.Object, NullLogger<Plugin>.Instance);
    }

    /// <summary>"Off" never took effect before, so everyone was getting every episode; the first start with the fix keeps that.</summary>
    [Test]
    public void LoadingAnOlderConfigurationTurnsSimklUpdateAllOnOnce() {
        var xml = new Mock<IXmlSerializer>();
        xml.Setup(s => s.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>()))
            .Returns(new PluginConfiguration { simklUpdateAll = false, simklUpdateAllHonoured = false, SettingsVersion = PluginConfiguration.CurrentSettingsVersion });

        var plugin = new Plugin(_paths.Object, CreateServerConfiguration(), xml.Object, NullLogger<Plugin>.Instance);

        Assert.That(plugin.PluginConfiguration.simklUpdateAll, Is.True);
        Assert.That(plugin.PluginConfiguration.simklUpdateAllHonoured, Is.True);
        xml.Verify(s => s.SerializeToFile(plugin.PluginConfiguration, It.IsAny<string>()), Times.Once);
    }

    /// <summary>Once the switch works, an admin who turns it off keeps it off across restarts.</summary>
    [Test]
    public void SimklUpdateAllTurnedOffAfterTheFixStaysOff() {
        var xml = new Mock<IXmlSerializer>();
        xml.Setup(s => s.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>()))
            .Returns(new PluginConfiguration { simklUpdateAll = false, simklUpdateAllHonoured = true, SettingsVersion = PluginConfiguration.CurrentSettingsVersion });

        var plugin = new Plugin(_paths.Object, CreateServerConfiguration(), xml.Object, NullLogger<Plugin>.Instance);

        Assert.That(plugin.PluginConfiguration.simklUpdateAll, Is.False);
        xml.Verify(s => s.SerializeToFile(It.IsAny<object>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public void UninstallRemovesOnlyOwnedPageRegistration() {
        var plugin = CreatePlugin();
        File.WriteAllText(_pagesPath, """
        {"pages":[{"Id":"jellyfin_anidoki"},{"Id":"other.plugin"}],"keep":true}
        """);
        plugin.OnUninstalling();
        var result = JsonNode.Parse(File.ReadAllText(_pagesPath))!;
        Assert.That(result["keep"]!.GetValue<bool>(), Is.True);
        Assert.That(result["pages"]!.AsArray().Count, Is.EqualTo(1));
        Assert.That(result["pages"]![0]!["Id"]!.GetValue<string>(), Is.EqualTo("other.plugin"));
        Assert.DoesNotThrow(() => plugin.OnUninstalling());
    }

    [Test]
    public void MalformedThirdPartyConfigDoesNotPreventStartupOrUninstall() {
        File.WriteAllText(_pagesPath, "not json");
        Plugin? plugin = null;
        Assert.DoesNotThrow(() => plugin = CreatePlugin());
        Assert.DoesNotThrow(() => plugin!.OnUninstalling());
        Assert.That(File.ReadAllText(_pagesPath), Is.EqualTo("not json"));
    }


    [TestCase("not json")]
    [TestCase("{\"pages\":{},\"keep\":true}")]
    [TestCase("{\"pages\":null,\"keep\":true}")]
    [TestCase("{\"pages\":[42],\"keep\":true}")]
    [TestCase("{\"pages\":[{\"Id\":{\"nested\":true}}],\"keep\":true}")]
    [TestCase("{\"pages\":[{\"Id\":\"jellyfin_anidoki\",\"Version\":\"invalid\"}],\"keep\":true}")]
    [TestCase("{\"pages\":[{\"Id\":null}],\"keep\":true}")]
    [TestCase("{\"pages\":[],\"pages\":[{\"Id\":\"jellyfin_anidoki\"}]}")]
    [TestCase("[{\"Id\":\"jellyfin_anidoki\"}]")]
    public void EnabledUserPagesContainMalformedRegistrationWithoutRewriting(string original) {
        var seed = CreatePlugin();
        File.WriteAllText(seed.ConfigurationFilePath, "fixture");
        File.WriteAllText(_pagesPath, original);
        Plugin? plugin = null;
        Assert.DoesNotThrow(() => plugin = CreatePlugin(true));
        Assert.That(plugin!.PluginConfiguration.enableUserPages, Is.True);
        Assert.That(File.ReadAllText(_pagesPath), Is.EqualTo(original));
    }

    [Test]
    public void DisablingUserPagesRemovesOwnedRegistrationDuringStartup() {
        File.WriteAllText(_pagesPath, "{\"pages\":[{\"Id\":\"jellyfin_anidoki\"},{\"Id\":\"other.plugin\"}]}");
        CreatePlugin();
        Assert.That(JsonNode.Parse(File.ReadAllText(_pagesPath))!["pages"]![0]!["Id"]!.GetValue<string>(),
            Is.EqualTo("other.plugin"));
    }

    [Test]
    public void EnablingUserPagesUpgradesOwnedMenuMetadataAndPreservesOtherPages() {
        var seed = CreatePlugin();
        File.WriteAllText(seed.ConfigurationFilePath, "fixture");
        File.WriteAllText(_pagesPath, """
        {"pages":[{"Id":"jellyfin_anidoki","DisplayText":"AniDoki Configuration","Icon":"build","Version":1},{"Id":"other.plugin","Icon":"star"}],"keep":true}
        """);

        var plugin = CreatePlugin(true);
        string written = File.ReadAllText(_pagesPath);
        var result = JsonNode.Parse(written)!;
        var pages = result["pages"]!.AsArray();
        var owned = pages.Single(page => page!["Id"]!.GetValue<string>() == "jellyfin_anidoki")!;
        Assert.Multiple(() => {
            Assert.That(owned["DisplayText"]!.GetValue<string>(), Is.EqualTo("AniDōki"));
            Assert.That(owned["Icon"]!.GetValue<string>(), Is.EqualTo("sync"));
            Assert.That(owned["Url"]!.GetValue<string>(), Is.EqualTo("/jellyfin/AniDoki/settings"));
            Assert.That(owned["Version"]!.GetValue<int>(), Is.EqualTo(2));
            Assert.That(pages.Single(page => page!["Id"]!.GetValue<string>() == "other.plugin")!["Icon"]!.GetValue<string>(), Is.EqualTo("star"));
            Assert.That(result["keep"]!.GetValue<bool>(), Is.True);
            Assert.That(written, Does.Contain("\"AniDōki\""));
        });
        plugin.CheckPluginPages(_paths.Object, CreateServerConfiguration());
        Assert.That(JsonNode.Parse(File.ReadAllText(_pagesPath))!["pages"]!.AsArray(), Has.Count.EqualTo(2));
    }

    [TestCase(2)]
    [TestCase("2")]
    public void CurrentRegistrationIsLeftAloneWhetherVersionIsNumberOrString(object version) {
        var seed = CreatePlugin();
        File.WriteAllText(seed.ConfigurationFilePath, "fixture");
        string versionJson = version is string text ? $"\"{text}\"" : version.ToString()!;
        string original = "{\"pages\":[{\"Id\":\"jellyfin_anidoki\",\"Icon\":\"custom\",\"Version\":" + versionJson + "}]}";
        File.WriteAllText(_pagesPath, original);
        CreatePlugin(true);
        Assert.That(File.ReadAllText(_pagesPath), Is.EqualTo(original));
    }

    private static IServerConfigurationManager CreateServerConfiguration() {
        var manager = new Mock<IServerConfigurationManager>();
        manager.Setup(configuration => configuration.GetConfiguration("network"))
            .Returns(new NetworkConfiguration { BaseUrl = "/jellyfin" });
        return manager.Object;
    }

    [Test]
    public void TheMatchesPageAndItsControllerAreServedAsHiddenPages() {
        var pages = CreatePlugin().GetPages().ToDictionary(page => page.Name);
        Assert.That(pages["AniDoki_Matches"].EmbeddedResourcePath, Is.EqualTo("jellyfin_anidoki.Web.Matches.html"));
        Assert.That(pages["AniDoki_MatchesJs"].EmbeddedResourcePath, Is.EqualTo("jellyfin_anidoki.Web.MatchesJs.js"));
        Assert.That(pages["AniDoki_Matches"].EnableInMainMenu, Is.False);
        foreach (var page in pages.Values)
            Assert.That(typeof(Plugin).Assembly.GetManifestResourceInfo(page.EmbeddedResourcePath), Is.Not.Null, page.Name);
    }

    /// <summary>Web assets are named after the Web folder; a stale name only shows up as a blank page.</summary>
    [Test]
    public void EveryWebAssetIsEmbeddedUnderWeb() {
        var names = typeof(Plugin).Assembly.GetManifestResourceNames();
        Assert.That(names.Where(name => name.StartsWith("jellyfin_anidoki.Configuration.", StringComparison.Ordinal)), Is.Empty);
        Assert.That(names.Where(name => name.StartsWith("jellyfin_anidoki.Web.", StringComparison.Ordinal)), Is.Not.Empty);
        foreach (var page in CreatePlugin().GetPages())
            Assert.That(page.EmbeddedResourcePath, Does.StartWith("jellyfin_anidoki.Web."), page.Name);
    }

    [Test]
    public void OnlyTheAdminPageIsEnabledInTheDashboardMenu() {
        var plugin = CreatePlugin();
        var visible = plugin.GetPages().Where(page => page.EnableInMainMenu).ToArray();
        Assert.That(visible.Length, Is.EqualTo(1));
        Assert.That(visible[0].Name, Is.EqualTo("AniDoki"));
        Assert.That(visible[0].DisplayName, Is.EqualTo("AniDōki"));
        Assert.That(visible[0].MenuIcon, Is.EqualTo("sync"));
        Assert.That(visible[0].EmbeddedResourcePath,
            Is.EqualTo("jellyfin_anidoki.Web.ConfigPage.html"));
    }
}
