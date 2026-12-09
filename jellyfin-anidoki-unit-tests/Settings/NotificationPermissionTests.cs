using jellyfin_anidoki.Settings;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Settings;

/// <summary>Phase 8 D8: while the admin manages notifications, each user's choices are ignored, not changed.</summary>
[TestFixture]
public class NotificationPermissionTests {
    [TestCase(null, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public void UsersChooseUnlessTheAdminTurnedItOff(bool? allowed, bool expected) {
        var configuration = allowed is { } value ? new PluginConfiguration { AllowUserNotifications = value } : null;

        Assert.That(NotificationPermission.UsersChoose(configuration), Is.EqualTo(expected));
    }

    [Test]
    public void ANewConfigurationLetsUsersChoose() =>
        Assert.That(new PluginConfiguration().AllowUserNotifications, Is.True);

    [TestCase(true, true, false, true, false)]
    [TestCase(true, false, true, false, true)]
    [TestCase(false, false, false, true, true)]
    [TestCase(false, true, true, true, true)]
    public void ToastsFollowTheUserOnlyWhileUsersChoose(bool allowed, bool toasts, bool attention, bool showsToasts, bool showsAttention) {
        var configuration = new PluginConfiguration { AllowUserNotifications = allowed };
        var user = new UserConfig { ShowLogNotifications = toasts, ShowAttentionNotifications = attention };

        Assert.Multiple(() => {
            Assert.That(NotificationPermission.ShowToasts(configuration, user), Is.EqualTo(showsToasts));
            Assert.That(NotificationPermission.ShowAttention(configuration, user), Is.EqualTo(showsAttention));
        });
    }

    [Test]
    public void AUserWithNoSettingsGetsToasts() {
        Assert.Multiple(() => {
            Assert.That(NotificationPermission.ShowToasts(null, null), Is.True);
            Assert.That(NotificationPermission.ShowAttention(new PluginConfiguration(), null), Is.True);
        });
    }
}
