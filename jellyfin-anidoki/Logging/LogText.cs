using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace jellyfin_anidoki.Logging;

/// <summary>Text shaping for log lines.</summary>
internal static class LogText {
    public const int MaxBodyLength = 400;

    private static readonly JsonSerializerOptions Stacked = new() {
        WriteIndented = true,
        NewLine = "\n",
        // The log is read as text, so titles keep their own letters.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>A response body cut to <see cref="MaxBodyLength"/> characters, so one large answer cannot flood the log.</summary>
    public static string Truncate(string? text) {
        if (text == null)
            return "";
        return text.Length <= MaxBodyLength ? text : text[..MaxBodyLength] + "...";
    }

    /// <summary>A response body for the end of a line: JSON stacked underneath it, anything else on the line itself. Cut like <see cref="Truncate"/>.</summary>
    public static string Body(string? text) {
        if (string.IsNullOrWhiteSpace(text))
            return " nothing";
        try {
            using JsonDocument json = JsonDocument.Parse(text);
            return "\n" + Truncate(JsonSerializer.Serialize(json.RootElement, Stacked));
        } catch (JsonException) {
            return " " + Truncate(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        }
    }

    /// <summary>The end of an address: "library-entries/123". The query is left out, as is the host unless there is nothing else.</summary>
    public static string Address(string url) {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return "an invalid address";
        IEnumerable<string> parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(part => part is "api" or "edge" || part.Length == 2 && part[0] == 'v' && char.IsAsciiDigit(part[1]));
        string path = string.Join('/', parts);
        return path.Length == 0 ? uri.Host : path;
    }

    /// <summary>Named values as stacked JSON, for the end of a line. A null value is left out.</summary>
    public static string Details(params IEnumerable<(string Name, object? Value)> values) =>
        "\n" + JsonSerializer.Serialize(values.Where(value => value.Value != null).ToDictionary(value => value.Name, value => value.Value), Stacked);

    /// <summary>A place in an episode as a player shows it: 1:03, or 1:02:05 past an hour.</summary>
    public static string Position(long? ticks) {
        if (ticks is not long known)
            return "an unknown position";
        TimeSpan time = TimeSpan.FromTicks(Math.Max(known, 0));
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes}:{time.Seconds:00}");
    }

    /// <summary>The noun for a count, for nouns that take an s.</summary>
    public static string Plural(int count, string noun) => count == 1 ? noun : noun + "s";

    /// <summary>A wait in whole minutes, or in hours from two hours on, rounded up.</summary>
    public static string Wait(TimeSpan wait) {
        int minutes = Math.Max((int)Math.Ceiling(wait.TotalMinutes), 1);
        int hours = (int)Math.Ceiling(minutes / 60.0);
        return minutes < 120 ? $"{minutes} {Plural(minutes, "minute")}" : $"{hours} hours";
    }

    /// <summary>How long something took: tenths of a second up to a minute, whole seconds after that. Never "0.0 s".</summary>
    public static string Duration(long milliseconds) => milliseconds >= 60_000
        ? string.Create(CultureInfo.InvariantCulture, $"{milliseconds / 1000} s")
        : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(milliseconds / 1000.0, 0.1):0.0} s");

    /// <summary>Whole milliseconds since <paramref name="startedTimestamp"/>, a <see cref="Stopwatch.GetTimestamp"/> value.</summary>
    public static long ElapsedMs(long startedTimestamp) => (long)Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;

    /// <summary><see cref="Duration"/> since <paramref name="startedTimestamp"/>, a <see cref="Stopwatch.GetTimestamp"/> value.</summary>
    public static string Since(long startedTimestamp) => Duration(ElapsedMs(startedTimestamp));
}
