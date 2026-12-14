using System;
using System.Globalization;

namespace jellyfin_anidoki.Trackers;

/// <summary>A tracker calendar date with optional month and day precision.</summary>
public sealed record TrackerDate(int Year, int? Month, int? Day) {
    public static TrackerDate? FromParts(int? year, int? month, int? day) {
        if (year is not (>= 1 and <= 9999) || month is < 1 or > 12)
            return null;
        if (day is int number && (month is not int validMonth || number < 1 || number > DateTime.DaysInMonth(year.Value, validMonth)))
            return null;
        return new TrackerDate(year.Value, month, day);
    }

    public static TrackerDate? ParseIso(string? value) {
        if (value is null || value.Length is not (4 or 7 or 10))
            return null;

        var text = value.AsSpan();
        if (!int.TryParse(text[..4], NumberStyles.None, CultureInfo.InvariantCulture, out int year))
            return null;
        if (text.Length == 4)
            return FromParts(year, null, null);
        if (text[4] != '-' || !int.TryParse(text.Slice(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int month))
            return null;
        if (text.Length == 7)
            return FromParts(year, month, null);
        if (text[7] != '-' || !int.TryParse(text.Slice(8, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int day))
            return null;
        return FromParts(year, month, day);
    }

    public string ToIsoString() => Day.HasValue ? FormattableString.Invariant($"{Year:D4}-{Month:D2}-{Day:D2}")
        : Month.HasValue ? FormattableString.Invariant($"{Year:D4}-{Month:D2}") : Year.ToString("D4", CultureInfo.InvariantCulture);
}
