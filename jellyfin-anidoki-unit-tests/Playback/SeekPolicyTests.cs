using System;
using jellyfin_anidoki.Playback;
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
}
