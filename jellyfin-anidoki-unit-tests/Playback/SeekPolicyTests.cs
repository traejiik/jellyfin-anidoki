using System;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

[TestFixture]
public class SeekPolicyTests {
    private static readonly long Runtime = TimeSpan.FromMinutes(24).Ticks;

    [TestCase(SeekProtection.Off, 0)]
    [TestCase(SeekProtection.Relaxed, 576)]
    [TestCase(SeekProtection.Balanced, 288)]
    [TestCase(SeekProtection.Strict, 144)]
    public void EachModeAllowsItsShareOfTheRuntime(SeekProtection protection, int seconds) {
        Assert.That(SeekPolicy.For(protection).Allowance(Runtime), Is.EqualTo(TimeSpan.FromSeconds(seconds).Ticks));
    }

    [TestCase(0, 0)]
    [TestCase(25, 360)]
    [TestCase(50, 720)]
    public void ACustomShareIsUsedAsGiven(int percent, int seconds) {
        Assert.That(SeekPolicy.For(SeekProtection.Custom, percent).Allowance(Runtime), Is.EqualTo(TimeSpan.FromSeconds(seconds).Ticks));
    }

    [TestCase(-1, false)]
    [TestCase(0, true)]
    [TestCase(50, true)]
    [TestCase(51, false)]
    public void ACustomShareIsFromNothingToHalf(int percent, bool valid) {
        Assert.That(SeekPolicy.IsValidCustom(percent), Is.EqualTo(valid));
    }

    [TestCase(SeekProtection.Custom, null)]
    [TestCase(SeekProtection.Custom, 51)]
    [TestCase(SeekProtection.Custom, -1)]
    [TestCase((SeekProtection)99, null)]
    public void AChoiceThatIsNotValidGivesTheDefaultAndKeepsRecognition(SeekProtection protection, int? percent) {
        Assert.That(SeekPolicy.For(protection, percent, false), Is.EqualTo(SeekPolicy.For(SeekProtection.Balanced, null, false)));
    }

    [Test]
    public void TheDefaultIsBalancedWithRecognition() {
        Assert.That(SeekPolicy.Default.Protection, Is.EqualTo(SeekProtection.Balanced));
        Assert.That(SeekPolicy.Default.RecogniseSegments, Is.True);
    }

    [Test]
    public void OffHasNoUseForSegments() {
        Assert.That(SeekPolicy.For(SeekProtection.Off, null, true).RecogniseSegments, Is.False);
    }

    [Test]
    public void WithNothingStoredTheDefaultApplies() {
        Assert.That(SeekPolicy.ForUser(null, Guid.NewGuid()), Is.EqualTo(SeekPolicy.Default));
        Assert.That(SeekPolicy.ForUser(new PluginConfiguration(), Guid.NewGuid()), Is.EqualTo(SeekPolicy.Default));
    }

    [Test]
    public void EachSettingIsTheUsersOwnOrTheAdminsDefault() {
        var defaults = new PluginConfiguration { DefaultSeekProtection = SeekProtection.Custom, DefaultCustomSkipPercent = 30, DefaultRecogniseSegments = false };

        Assert.That(SeekPolicy.Resolve(new UserConfig(), defaults), Is.EqualTo(SeekPolicy.For(SeekProtection.Custom, 30, false)));
        Assert.That(SeekPolicy.Resolve(new UserConfig { SeekProtection = SeekProtection.Strict }, defaults), Is.EqualTo(SeekPolicy.For(SeekProtection.Strict, null, false)));
        Assert.That(SeekPolicy.Resolve(new UserConfig { CustomSkipPercent = 0 }, defaults), Is.EqualTo(SeekPolicy.For(SeekProtection.Custom, 0, false)));
        Assert.That(SeekPolicy.Resolve(new UserConfig { RecogniseSegments = true }, defaults), Is.EqualTo(SeekPolicy.For(SeekProtection.Custom, 30, true)));
    }

    /// <summary>A user who switched recognition off keeps it off; one who never chose follows the admin.</summary>
    [TestCase(false, true, false)]
    [TestCase(true, false, true)]
    [TestCase(null, true, true)]
    [TestCase(null, false, false)]
    public void AnExplicitNoIsNotTheSameAsNoChoice(bool? user, bool admin, bool recognises) {
        Assert.That(SeekPolicy.Resolve(new UserConfig { RecogniseSegments = user }, new PluginConfiguration { DefaultRecogniseSegments = admin }).RecogniseSegments, Is.EqualTo(recognises));
    }

    /// <summary>Someone edited the file by hand. The next valid value applies.</summary>
    [Test]
    public void AStoredValueThatIsNotValidCountsAsNoChoice() {
        var admin = new PluginConfiguration { DefaultSeekProtection = SeekProtection.Relaxed, DefaultCustomSkipPercent = 30 };
        var broken = new PluginConfiguration { DefaultSeekProtection = (SeekProtection)99, DefaultCustomSkipPercent = 51 };

        Assert.That(SeekPolicy.Resolve(new UserConfig { SeekProtection = (SeekProtection)99 }, admin).Protection, Is.EqualTo(SeekProtection.Relaxed));
        Assert.That(SeekPolicy.Resolve(new UserConfig { SeekProtection = SeekProtection.Custom, CustomSkipPercent = 51 }, admin).AllowancePercent, Is.EqualTo(30));
        Assert.That(SeekPolicy.Resolve(new UserConfig(), broken), Is.EqualTo(SeekPolicy.Default));
        Assert.That(SeekPolicy.Resolve(new UserConfig { SeekProtection = SeekProtection.Custom }, broken).AllowancePercent, Is.EqualTo(20));
    }
}
