using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using jellyfin_anidoki.Trackers.Mal;

namespace jellyfin_anidoki.Notifications;

/// <param name="Attention">Set by the store: no tracker changed, and the toast says which were not updated (Phase 7 D3).</param>
public sealed record NotificationEvent(Guid EventId, Guid OperationId, long Sequence, DateTimeOffset CreatedUtc,
    Guid UserId, string SessionId, Guid SourceItemId, string SourceTitle, int? SourceEpisode, bool IsMovie,
    ProviderWriteOutcome[] ProviderOutcomes, bool Attention = false);

public sealed record PublicOutcome(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("targetId")] string TargetId,
    [property: JsonPropertyName("targetTitle")] string TargetTitle,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("progress")] int? Progress,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("statusOnly")] bool StatusOnly,
    [property: JsonPropertyName("step")] string Step,
    [property: JsonPropertyName("meaningfulChange")] bool MeaningfulChange,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
    [property: JsonPropertyName("undoable"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Undoable = false,
    [property: JsonPropertyName("retrying"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Retrying = false);

public sealed record PublicNotificationEvent(
    [property: JsonPropertyName("eventId")] Guid EventId,
    [property: JsonPropertyName("operationId")] Guid OperationId,
    [property: JsonPropertyName("createdUtc")] DateTimeOffset CreatedUtc,
    [property: JsonPropertyName("sourceItemId")] Guid SourceItemId,
    [property: JsonPropertyName("sourceTitle")] string SourceTitle,
    [property: JsonPropertyName("sourceEpisode")] int? SourceEpisode,
    [property: JsonPropertyName("isMovie")] bool IsMovie,
    [property: JsonPropertyName("outcomes")] PublicOutcome[] Outcomes,
    [property: JsonPropertyName("summarized")] bool Summarized,
    [property: JsonPropertyName("attention"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Attention) {
    private static readonly Regex Code = new(@"\A[a-z0-9-]{1,64}\z", RegexOptions.CultureInvariant);
    /// <summary>A reason code as it may reach the browser, or null: anything that is not a short code is dropped, never cut.</summary>
    internal static string? ReasonCode(string? reason) => reason != null && Code.IsMatch(reason) ? reason : null;
    internal static string Bounded(string? text) => string.IsNullOrEmpty(text) ? string.Empty : text[..Math.Min(256, text.Length)];
    private static ProviderWriteOutcome[] Sample(ProviderWriteOutcome[] outcomes) {
        if (outcomes.Length <= 24)
            return outcomes;
        var representatives = outcomes.GroupBy(o => (o.Provider, o.Kind)).Select(g => g.FirstOrDefault(o => o.Kind == OutcomeKind.Confirmed && o.MeaningfulChange) ?? g.First())
            .OrderBy(o => o.Kind == OutcomeKind.Confirmed ? 0 : o.Kind is OutcomeKind.Unconfirmed or OutcomeKind.Failed ? 1 : 2).ToArray();
        return representatives.Concat(outcomes).Distinct().Take(24).ToArray();
    }
    internal static PublicNotificationEvent From(NotificationEvent item) => new(item.EventId, item.OperationId,
        item.CreatedUtc, item.SourceItemId, Bounded(item.SourceTitle), item.SourceEpisode, item.IsMovie,
        Sample(item.ProviderOutcomes).Select(outcome => new PublicOutcome(outcome.Provider.ToString(), Bounded(outcome.TargetId),
            Bounded(outcome.TargetTitle), outcome.Kind.ToString(), outcome.ConfirmedProgress, outcome.ConfirmedStatus?.ToString(),
            outcome.StatusOnly, Bounded(outcome.Step), outcome.MeaningfulChange, ReasonCode(outcome.Reason), outcome.Undoable,
            outcome.Retrying)).ToArray(),
        item.ProviderOutcomes.Length > 24, item.Attention);
}

public sealed record NotificationReadResponse(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("cursor")] string Cursor,
    [property: JsonPropertyName("reset")] bool Reset,
    [property: JsonPropertyName("events")] PublicNotificationEvent[] Events) {
    /// <summary>Seconds each notification stays on screen, as the admin chose it.</summary>
    [JsonPropertyName("displaySeconds")]
    public int DisplaySeconds { get; init; } = Settings.MessageTiming.DefaultNotificationSeconds;

    /// <summary>Whether user pages are on, so a toast or manual card may open the progress popup (Edit progress).</summary>
    [JsonPropertyName("userPages")]
    public bool UserPages { get; init; }

    /// <summary>Whether the viewer's tracking settings page has a route (<see cref="Settings.UserPages.Available"/>), so a toast
    /// or manual card may link to it.</summary>
    [JsonPropertyName("settingsPage")]
    public bool SettingsPage { get; init; }
}
