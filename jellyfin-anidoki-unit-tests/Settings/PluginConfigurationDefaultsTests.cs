using System.IO;
using System.Xml.Serialization;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Settings;

[TestFixture]
public class PluginConfigurationDefaultsTests {
    // Jellyfin reads the plugin XML with XmlSerializer, which keeps the constructor's value for a missing element.
    [TestCase("<PluginConfiguration />", true)]
    [TestCase("<PluginConfiguration><applySavedMatches>true</applySavedMatches></PluginConfiguration>", true)]
    [TestCase("<PluginConfiguration><applySavedMatches>false</applySavedMatches></PluginConfiguration>", false)]
    public void SavedMatchesAreOnUnlessSwitchedOff(string xml, bool expected) {
        using var reader = new StringReader(xml);
        var config = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;
        Assert.That(config.applySavedMatches, Is.EqualTo(expected));
    }

    [Test]
    public void ANewConfigurationUsesSavedMatches() => Assert.That(new PluginConfiguration().applySavedMatches, Is.True);

    [TestCase("<PluginConfiguration />", true)]
    [TestCase("<PluginConfiguration><LogFileDebug>false</LogFileDebug></PluginConfiguration>", false)]
    public void TheLogFileHasDebugLinesUnlessSwitchedOff(string xml, bool expected) {
        using var reader = new StringReader(xml);
        var config = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;
        Assert.That(config.LogFileDebug, Is.EqualTo(expected));
    }

    /// <summary>A server upgraded from before 3.0.0 gets the same skip rules as a new one (D4, D4a).</summary>
    [Test]
    public void AnUpgradedConfigurationHasTheSeekDefaultsOfANewOne() {
        foreach (PluginConfiguration config in new[] { new PluginConfiguration(), Read("<PluginConfiguration />") }) {
            Assert.That(config.DefaultSeekProtection, Is.EqualTo(SeekProtection.Balanced));
            Assert.That(config.DefaultCustomSkipPercent, Is.EqualTo(20));
            Assert.That(config.DefaultRecogniseSegments, Is.True);
            Assert.That(config.SettingsVersion, Is.Zero, "the first start notes the version");
        }
    }

    [Test]
    public void ExplicitSeekSettingsAreRead() {
        var config = Read("<PluginConfiguration><DefaultSeekProtection>Off</DefaultSeekProtection><DefaultCustomSkipPercent>0</DefaultCustomSkipPercent><DefaultRecogniseSegments>false</DefaultRecogniseSegments></PluginConfiguration>");

        Assert.That((config.DefaultSeekProtection, config.DefaultCustomSkipPercent, config.DefaultRecogniseSegments), Is.EqualTo((SeekProtection.Off, 0, false)));
    }

    private static PluginConfiguration Read(string xml) {
        using var reader = new StringReader(xml);
        return (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;
    }
}
