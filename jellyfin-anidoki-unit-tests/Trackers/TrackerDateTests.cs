using System.Globalization;
using jellyfin_anidoki.Trackers;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Trackers;

public class TrackerDateTests {
    [TestCase(2024, null, null, "2024")]
    [TestCase(2024, 5, null, "2024-05")]
    [TestCase(2024, 2, 29, "2024-02-29")]
    [TestCase(1, 1, 1, "0001-01-01")]
    [TestCase(null, null, null, null)]
    [TestCase(null, 5, null, null)]
    [TestCase(2024, null, 9, null)]
    [TestCase(2024, 13, null, null)]
    [TestCase(2023, 2, 29, null)]
    [TestCase(0, null, null, null)]
    [SetCulture("th-TH")]
    public void FromPartsPreservesOnlyValidCalendarDates(int? year, int? month, int? day, string? expected) =>
        Assert.That(TrackerDate.FromParts(year, month, day)?.ToIsoString(), Is.EqualTo(expected));

    [TestCase("2024", "2024")]
    [TestCase("2024-05", "2024-05")]
    [TestCase("2024-02-29", "2024-02-29")]
    [TestCase("0001-01-01", "0001-01-01")]
    [TestCase("", null)]
    [TestCase("05/09/2024", null)]
    [TestCase("2024-05-09T00:00:00Z", null)]
    [TestCase("2023-02-29", null)]
    [TestCase("2024-5", null)]
    [TestCase("2024- 5", null)]
    [TestCase("2024-00", null)]
    [SetCulture("th-TH")]
    public void ParseIsoUsesOnlyInvariantCalendarDates(string value, string? expected) {
        Assert.That(CultureInfo.CurrentCulture.Name, Is.EqualTo("th-TH"));
        Assert.That(TrackerDate.ParseIso(value)?.ToIsoString(), Is.EqualTo(expected));
    }
}
