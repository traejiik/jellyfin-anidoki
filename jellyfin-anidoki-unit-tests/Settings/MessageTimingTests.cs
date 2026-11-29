using jellyfin_anidoki.Settings;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Settings;

public class MessageTimingTests {
    [Test]
    public void AChoiceInRangeIsKept() {
        var configuration = new PluginConfiguration { ToastSeconds = 10, NotificationSeconds = 30 };
        Assert.That(MessageTiming.ToastSeconds(configuration), Is.EqualTo(10));
        Assert.That(MessageTiming.NotificationSeconds(configuration), Is.EqualTo(30));
    }

    [TestCase(0), TestCase(1), TestCase(31), TestCase(-5)]
    public void AChoiceOutOfRangeReadsAsTheDefault(int seconds) {
        var configuration = new PluginConfiguration { ToastSeconds = seconds, NotificationSeconds = seconds };
        Assert.That(MessageTiming.ToastSeconds(configuration), Is.EqualTo(MessageTiming.DefaultToastSeconds));
        Assert.That(MessageTiming.NotificationSeconds(configuration), Is.EqualTo(MessageTiming.DefaultNotificationSeconds));
    }

    [Test]
    public void ANewConfigurationAndNoneAtAllUseTheDefaults() {
        Assert.That(MessageTiming.ToastSeconds(new PluginConfiguration()), Is.EqualTo(5));
        Assert.That(MessageTiming.NotificationSeconds(null), Is.EqualTo(6));
    }
}
