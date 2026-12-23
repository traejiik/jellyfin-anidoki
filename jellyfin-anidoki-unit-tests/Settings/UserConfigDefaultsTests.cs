using System;
using System.IO;
using System.Text.Json;
using System.Xml.Serialization;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Settings;

[TestFixture]
public class UserConfigDefaultsTests {
    [TestCase(typeof(UserConfig), false, null, true)]
    [TestCase(typeof(UserConfig), false, true, true)]
    [TestCase(typeof(UserConfig), false, false, false)]
    [TestCase(typeof(UserConfig), true, null, true)]
    [TestCase(typeof(UserConfig), true, true, true)]
    [TestCase(typeof(UserConfig), true, false, false)]
    [TestCase(typeof(UserEditableConfig), false, null, true)]
    [TestCase(typeof(UserEditableConfig), false, true, true)]
    [TestCase(typeof(UserEditableConfig), false, false, false)]
    [TestCase(typeof(UserEditableConfig), true, null, true)]
    [TestCase(typeof(UserEditableConfig), true, true, true)]
    [TestCase(typeof(UserEditableConfig), true, false, false)]
    public void NotificationPreferenceMigrationRetainsDefaultAndExplicitValues(Type model, bool xml, bool? savedValue, bool expected) {
        object result;
        if (xml) {
            var field = savedValue.HasValue ? $"<ShowLogNotifications>{savedValue.Value.ToString().ToLowerInvariant()}</ShowLogNotifications>" : string.Empty;
            using var reader = new StringReader($"<{model.Name}>{field}</{model.Name}>");
            result = new XmlSerializer(model).Deserialize(reader)!;
        } else {
            var json = savedValue.HasValue ? $"{{\"ShowLogNotifications\":{savedValue.Value.ToString().ToLowerInvariant()}}}" : "{}";
            result = JsonSerializer.Deserialize(json, model)!;
        }
        var serialized = JsonSerializer.SerializeToElement(result, model);
        Assert.That(serialized.TryGetProperty("ShowLogNotifications", out var preference), Is.True,
            "Notification preference must be present after old/new configuration deserialization");
        Assert.That(preference.GetBoolean(), Is.EqualTo(expected));
    }

    // D9: the old per-user list is still read from the XML, so the first start of 2.0.0 can seed the admin list from it.
    [TestCase("<UserConfig />", null)]
    [TestCase("<UserConfig><LibraryToCheck /></UserConfig>", new string[0])]
    [TestCase("<UserConfig><LibraryToCheck><string>library-a</string></LibraryToCheck></UserConfig>", new[] { "library-a" })]
    public void AnOldLibraryListIsStillReadForSeeding(string xml, string[]? expected) {
        using var reader = new StringReader(xml);
        var config = (UserConfig)new XmlSerializer(typeof(UserConfig)).Deserialize(reader)!;
        Assert.That(config.LibraryToCheck, Is.EqualTo(expected));
    }

    [Test]
    public void NewStoredUserRetainsExistingPreferenceDefaults() {
        var config = new UserConfig();
        Assert.Multiple(() => {
            Assert.That(config.PlanToWatchOnly, Is.True);
            Assert.That(config.RewatchCompleted, Is.True);
            Assert.That(config.ShowLogNotifications, Is.True);
        });
    }

    // An explicit choice, Off and false included, must never read back as following the admin, nor the other way round.
    [TestCase("<UserConfig />", null, null, null)]
    [TestCase("<UserConfig><SeekProtection>Off</SeekProtection><CustomSkipPercent>0</CustomSkipPercent><RecogniseSegments>false</RecogniseSegments></UserConfig>", SeekProtection.Off, 0, false)]
    public void SeekChoicesSurviveTheFile(string xml, SeekProtection? protection, int? percent, bool? recognise) {
        var serializer = new XmlSerializer(typeof(UserConfig));
        using var reader = new StringReader(xml);
        var config = (UserConfig)serializer.Deserialize(reader)!;
        using var written = new StringWriter();
        serializer.Serialize(written, config);
        using var again = new StringReader(written.ToString());

        foreach (UserConfig read in new[] { config, (UserConfig)serializer.Deserialize(again)! })
            Assert.That((read.SeekProtection, read.CustomSkipPercent, read.RecogniseSegments), Is.EqualTo((protection, percent, recognise)));
    }
}
