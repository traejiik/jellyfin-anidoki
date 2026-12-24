using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Progress;

/// <summary>An edit that passed the checks, with the tracker it goes to.</summary>
internal sealed record CheckedEdit(ITrackerProvider Tracker, EntryEditContract Edit, EntryRef Entry, string Title);

/// <summary>Whether an edit request may run.</summary>
internal abstract record EditCheck {
    public sealed record Ready(string SeriesName, IReadOnlyList<CheckedEdit> Edits) : EditCheck;

    /// <summary>The item is not one the user can see.</summary>
    public sealed record NotFound : EditCheck;

    /// <summary>An entry the user's matches for the series do not point at.</summary>
    public sealed record Forbidden : EditCheck;

    public sealed record Invalid(string Message) : EditCheck;
}

/// <summary>
/// D4: a pending popup edit becomes an explicit entry edit. Each one re-reads the entry and writes only if the tracker
/// still says what the popup showed, so a change made elsewhere is never overwritten. It may lower progress: the user asked.
/// </summary>
public sealed class EntryEditor(ISeriesItems items, SeriesProgressReader reader, IMatchTrackers trackers, ILogger<EntryEditor> logger, TimeProvider? clock = null) {
    private DateOnly Today => DateOnly.FromDateTime((clock ?? TimeProvider.System).GetLocalNow().DateTime);
    public const string StaleStep = "edit-stale";

    /// <summary>Checks every edit before anything runs: the tracker is linked, the values fit, and the entry is the user's.</summary>
    internal async Task<EditCheck> Check(Guid userId, EditRequest request, bool applySavedMatches, CancellationToken cancellationToken) {
        if (items.Find(request.ItemId, userId) is not { } item)
            return new EditCheck.NotFound();
        if (request.Edits is not { Count: > 0 })
            return new EditCheck.Invalid("Choose at least one change to save.");
        if (request.Edits.GroupBy(edit => (edit.Provider, edit.EntryId, edit.AlternativeId)).Any(group => group.Count() > 1))
            return new EditCheck.Invalid("Each entry can be changed once per save.");

        IReadOnlyList<LibrarySource> sources = reader.Sources(item, userId);
        var ready = new List<CheckedEdit>();
        foreach (var group in request.Edits.GroupBy(edit => edit.Provider)) {
            if (trackers.ForOwner(userId, group.Key) is not { } tracker)
                return new EditCheck.Invalid($"{group.Key} is not linked.");
            // Ownership: only the entries the user's own matches for this series point at.
            var owned = new Dictionary<EntryRef, (MatchTarget Target, EntryState? State)>();
            foreach (LibrarySource source in sources) {
                SeasonMatch season = await reader.Resolve(source, userId, tracker, applySavedMatches, cancellationToken);
                foreach (MatchTarget target in season.Match?.Targets ?? [])
                    owned.TryAdd(target.Entry, (target, season.Entries.GetValueOrDefault(target.Entry)));
            }
            foreach (EntryEditContract edit in group) {
                var found = owned.FirstOrDefault(entry => entry.Key.Id == edit.EntryId && entry.Key.AlternativeId == edit.AlternativeId);
                if (found.Key == null)
                    return new EditCheck.Forbidden();
                if (Problem(edit, found.Value.State, tracker.Capabilities, Today) is { } problem)
                    return new EditCheck.Invalid(problem);
                EntryEditContract kept = tracker.Capabilities.SupportsScore ? edit : edit with { Score = null, ClearScore = false };
                ready.Add(new CheckedEdit(tracker, kept, found.Key, found.Value.Target.Title));
            }
        }
        return new EditCheck.Ready(item.Name, ready);
    }

    internal static string? Problem(EntryEditContract edit, EntryState? state, ProviderCapabilities capabilities, DateOnly today) {
        if (!Enum.IsDefined(edit.Status))
            return "Choose a status.";
        if (edit.Rewatch == null && edit.Shown.Rewatching)
            return "Choose how to update the rewatch status.";
        if (edit.RewatchCount is { } count && (count < 0 || !capabilities.ReportsRewatchCount
            || edit.Provider is not (ApiName.AniList or ApiName.Kitsu) || edit.Shown.RewatchCount == null))
            return "This tracker does not have an editable rewatch count for this entry.";
        if (edit.Rewatch != null && RewatchProblem(edit, state, capabilities) is { } problem)
            return problem;
        if (edit.Progress < 0)
            return "Episode Progress cannot be negative.";
        int total = state?.TotalEpisodes ?? 0;
        if (total > 0 && edit.Progress > total)
            return $"Episode Progress cannot be more than {total}.";
        if (DateProblem(edit, capabilities, today) is { } dateProblem)
            return dateProblem;
        if (!capabilities.SupportsScore)
            return null;
        if (edit.Score != null && edit.ClearScore)
            return "Either set a rating or clear it, not both.";
        if (edit.Score is < 1 or > 100)
            return "The rating is outside the tracker's scale.";
        return null;
    }

    private static string? RewatchProblem(EntryEditContract edit, EntryState? state, ProviderCapabilities capabilities) {
        if (edit.Provider is not (ApiName.Mal or ApiName.AniList or ApiName.Kitsu) || !capabilities.SupportsRewatch || !capabilities.TracksProgress)
            return "This tracker does not support editing rewatches in the popup.";
        int total = state?.TotalEpisodes ?? 0;
        if (edit.Rewatch is ("stop" or "finish") && edit.Provider == ApiName.AniList && state?.List?.Rewatching == true
            && state.List.RewatchCount == null)
            return "Reload AniList before changing this rewatch so its count can be preserved.";
        return edit.Rewatch switch {
            "start" when !edit.Shown.Rewatching && edit.Status == TrackerStatus.Completed => null,
            "continue" when edit.Shown.Rewatching && edit.Status == TrackerStatus.Completed => null,
            "finish" when edit.Shown.Rewatching && edit.Status == TrackerStatus.Completed && (total <= 0 || edit.Progress == total)
                && (edit.RewatchCount.HasValue || edit.Shown.RewatchCount != int.MaxValue) => null,
            "stop" when edit.Shown.Rewatching => null,
            _ => "That rewatch action is unavailable for this entry or episode."
        };
    }

    private static RewatchTransition Transition(string? rewatch) => rewatch switch {
        "start" => RewatchTransition.Start,
        "continue" => RewatchTransition.Continue,
        "finish" => RewatchTransition.Finish,
        "stop" => RewatchTransition.Stop,
        _ => RewatchTransition.None
    };

    private static bool ChangesDates(EntryEditContract edit) =>
        edit.StartedOn != null || edit.FinishedOn != null || edit.ClearStartedOn || edit.ClearFinishedOn;

    private static DateOnly? FullDate(string? value) =>
        TrackerDate.ParseIso(value) is { Month: int month, Day: int day } date ? new(date.Year, month, day) : null;

    private static string? DateProblem(EntryEditContract edit, ProviderCapabilities capabilities, DateOnly today) {
        if (!ChangesDates(edit))
            return null;
        if (!capabilities.SupportsDates || edit.ClearStartedOn && !capabilities.CanClearStartedOn
            || edit.ClearFinishedOn && !capabilities.CanClearFinishedOn)
            return "This tracker does not support the requested date change.";
        if (!edit.Shown.DatesKnown)
            return "Reload the tracker dates before changing them.";
        if (edit.ClearStartedOn && edit.StartedOn != null || edit.ClearFinishedOn && edit.FinishedOn != null)
            return "Choose whether to set or clear each date.";
        DateOnly? start = FullDate(edit.StartedOn), finish = FullDate(edit.FinishedOn);
        if (edit.StartedOn != null && !start.HasValue || edit.FinishedOn != null && !finish.HasValue)
            return "Enter a full date.";
        if (start > today || finish > today)
            return "Dates cannot be after today.";
        TrackerDate? resultingStart = edit.ClearStartedOn ? null : TrackerDate.ParseIso(edit.StartedOn ?? edit.Shown.StartedOn);
        TrackerDate? resultingFinish = edit.ClearFinishedOn ? null : TrackerDate.ParseIso(edit.FinishedOn ?? edit.Shown.FinishedOn);
        if (resultingStart is { } first && resultingFinish is { } last) {
            int month = last.Month ?? 12;
            if (new DateOnly(first.Year, first.Month ?? 1, first.Day ?? 1) > new DateOnly(last.Year, month, last.Day ?? DateTime.DaysInMonth(last.Year, month)))
                return "Finished must be on or after Started.";
        }
        return null;
    }

    internal async Task Run(IReadOnlyList<CheckedEdit> edits, OperationContext operation) {
        int done = 0;
        foreach (CheckedEdit edit in edits) {
            operation.CancellationToken.ThrowIfCancellationRequested();
            await Edit(edit, operation);
            operation.ReportProgress(++done, edits.Count);
        }
    }

    internal async Task Edit(CheckedEdit edit, OperationContext operation) {
        ITrackerProvider tracker = edit.Tracker;
        string targetId = edit.Entry.AlternativeId ?? edit.Entry.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        EntryEditContract wanted = edit.Edit;
        var change = new EntryChange(wanted.Progress, wanted.Status, Transition(wanted.Rewatch), Score: wanted.Score, ClearScore: wanted.ClearScore, RewatchCount: wanted.RewatchCount);
        EntryState? current = null;
        try {
            current = await tracker.ReadEntry(edit.Entry, operation.CancellationToken);
            if (current == null) {
                logger.LogInformation("({Provider}) Could not find \"{Title}\" to edit", tracker.Name, edit.Title);
                operation.Record(Outcome(tracker, targetId, edit.Title, OutcomeKind.Unresolved, "resolve", null), Detail(change, null));
                return;
            }
            if (!Matches(current, wanted.Shown, tracker.Capabilities)) {
                logger.LogInformation("({Provider}) Did not edit \"{Title}\": changed on {Tracker} since the popup opened", tracker.Name, edit.Title, tracker.Name);
                operation.Record(Outcome(tracker, targetId, edit.Title, OutcomeKind.Skipped, StaleStep, null), Detail(change, current));
                return;
            }
            if (wanted.Rewatch != null && RewatchProblem(wanted, current, tracker.Capabilities) != null) {
                operation.Record(Outcome(tracker, targetId, edit.Title, OutcomeKind.Failed, "rejected", null), Detail(change, current));
                return;
            }
            if (ChangesDates(wanted)) {
                if (DateProblem(wanted, tracker.Capabilities, Today) != null) {
                    operation.Record(Outcome(tracker, targetId, edit.Title, OutcomeKind.Failed, "rejected", null), Detail(change, current));
                    return;
                }
                change = change with {
                    DateEdit = new TrackerDateEdit(FullDate(wanted.StartedOn), FullDate(wanted.FinishedOn), wanted.ClearStartedOn, wanted.ClearFinishedOn)
                };
            }
            WriteReceipt? receipt = await tracker.Apply(current, change, operation.CancellationToken);
            if (receipt is not { Complete: true }
                || (wanted.Rewatch != null || wanted.RewatchCount != null) && !await RewatchConfirmed(tracker, current, wanted, receipt, operation.CancellationToken)) {
                logger.LogWarning("({Provider}) Sent the edit to \"{Title}\", but {Tracker} did not confirm it", tracker.Name, edit.Title, tracker.Name);
                operation.Record(Outcome(tracker, targetId, edit.Title, OutcomeKind.Unconfirmed, "edit", receipt), Detail(change, current));
                return;
            }
            logger.LogInformation("({Provider}) Edited \"{Title}\": {Change}", tracker.Name, edit.Title, Changed(current.List, change));
            operation.Record(Outcome(tracker, targetId, edit.Title, OutcomeKind.Confirmed, "edit", receipt), Detail(change, current));
        } catch (TrackerFailureException e) {
            var (kind, step) = Executor.FailureKindOutcome(e.Kind);
            logger.LogWarning("({Provider}) Could not edit \"{Title}\": {Reason}", tracker.Name, edit.Title, OutcomeLog.Failed(step, tracker.Name.ToString()));
            operation.Record(Outcome(tracker, targetId, edit.Title, kind, step, null), Detail(change, current));
        }
    }

    /// <summary>What an edit changed, for the log: "episode 4 → 3, watching → completed, score".</summary>
    private static string Changed(ListState? before, EntryChange change) {
        var parts = new List<string>();
        if ((before?.Progress ?? 0) != change.Progress)
            parts.Add($"episode {before?.Progress ?? 0} → {change.Progress}");
        if (before?.Status != change.Status)
            parts.Add($"{(before == null ? "not on the list" : OutcomeLog.Words(before.Status))} → {OutcomeLog.Words(change.Status)}");
        bool goesOn = change.Rewatch == RewatchTransition.None || change.Rewatch == RewatchTransition.Continue && before?.Rewatching == true;
        if (!goesOn || change.RewatchCount != null && change.RewatchCount != before?.RewatchCount)
            parts.Add("rewatch");
        if (change.Score != null || change.ClearScore)
            parts.Add("score");
        if (change.DateEdit != null)
            parts.Add("dates");
        return parts.Count == 0 ? "nothing changed" : string.Join(", ", parts);
    }

    private static async Task<bool> RewatchConfirmed(ITrackerProvider tracker, EntryState before, EntryEditContract edit,
        WriteReceipt receipt, CancellationToken cancellationToken) {
        bool active = edit.Rewatch is "start" or "continue";
        int? expectedCount = edit.RewatchCount ?? before.List?.RewatchCount + (edit.Rewatch == "finish" ? 1 : 0);
        // MAL reports the final count only in the mutation receipt. TrackerProvider checks it against the increment it sent.
        if (edit.Rewatch == "finish" && expectedCount == null && receipt.RewatchCount == null)
            return false;
        if (receipt.Progress == edit.Progress && receipt.Status == edit.Status && receipt.Rewatching == active
            && (expectedCount == null || receipt.RewatchCount == expectedCount))
            return true;
        try {
            var after = (await tracker.ReadEntry(before.Entry, cancellationToken))?.List;
            return after != null && after.Status == edit.Status && after.Rewatching == active && after.Progress == edit.Progress
                && (expectedCount == null || after.RewatchCount == expectedCount);
        } catch (TrackerFailureException) {
            return false;
        }
    }

    /// <summary>
    /// Whether the tracker still says what the popup showed, including any rewatch count the popup received.
    /// </summary>
    internal static bool Matches(EntryState current, ShownStateContract shown, ProviderCapabilities capabilities) =>
        (current.List?.Rewatching == true) == shown.Rewatching
        && (!capabilities.ReportsRewatchCount || shown.RewatchCount == null || current.List?.RewatchCount == shown.RewatchCount)
        && current.List?.Status == shown.Status
        && (current.List?.Progress ?? 0) == (shown.Progress ?? 0)
        && (!capabilities.SupportsScore || current.List?.Score == shown.Score)
        && (!capabilities.SupportsDates || !shown.DatesKnown
            || current.List?.StartedOn?.ToIsoString() == shown.StartedOn && current.List?.FinishedOn?.ToIsoString() == shown.FinishedOn);

    /// <summary>The results of an edit operation, one per entry, from its recorded actions.</summary>
    internal static EditOutcomeContract Results(OperationView view, IReadOnlyList<RecordedAction> actions) =>
        new(view.OperationId, OperationStates.IsFinished(view.State), actions.Select(action => new EditResultContract(action.Provider, action.TargetId,
            action.Outcome switch {
                OutcomeKind.Confirmed or OutcomeKind.NoChange => EditResultKind.Saved,
                OutcomeKind.Skipped when action.Step == StaleStep => EditResultKind.Stale,
                OutcomeKind.Unconfirmed => EditResultKind.Unconfirmed,
                OutcomeKind.Unresolved => EditResultKind.NotFound,
                _ => EditResultKind.Failed
            },
            action.Outcome == OutcomeKind.Skipped && action.PlannedAgainst is { } against
                ? Show(against.List) : null,
            action.Outcome == OutcomeKind.Failed ? action.Step : null)).ToList());

    private static ShownStateContract Show(ListState? list) => new(list?.Status, list?.Progress, list?.Score,
        list?.StartedOn?.ToIsoString(), list?.FinishedOn?.ToIsoString(), true, list?.Rewatching == true, list?.RewatchCount);

    private static ProviderWriteOutcome Outcome(ITrackerProvider tracker, string targetId, string title, OutcomeKind kind, string step, WriteReceipt? receipt) =>
        new(tracker.Name, targetId, title, kind, receipt?.Progress, TrackerProvider.ConfirmedStatus(receipt), false, step,
            kind == OutcomeKind.Confirmed);

    private static OutcomeDetail Detail(EntryChange change, EntryState? against) => new(null, null, change.Progress, null, null, change, against);
}
