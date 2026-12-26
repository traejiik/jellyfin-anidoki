using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Trackers;

namespace jellyfin_anidoki.Progress;

/// <summary>Whether an undo may run.</summary>
internal abstract record UndoCheck {
    /// <param name="Source">The undone operation's source, so History names the same series and episode.</param>
    public sealed record Ready(string Source, IReadOnlyList<CheckedEdit> Edits, IReadOnlyList<UndoTarget> Restored) : UndoCheck;

    /// <summary>The operation, or one of its writes, does not exist.</summary>
    public sealed record NotFound : UndoCheck;

    /// <summary>The operation is another user's.</summary>
    public sealed record Forbidden : UndoCheck;

    /// <summary>A rule of D8 refuses it; nothing is written.</summary>
    public sealed record Refused(string Reason) : UndoCheck;

    public sealed record Invalid(string Message) : UndoCheck;
}

/// <summary>
/// Phase 7 D8: turns a request to undo writes of one operation into entry edits. Each restores the entry as it was read
/// before the write, and <see cref="EntryEditor"/> writes it only while the tracker still shows what the write left, so a
/// newer change is never overwritten. Scores and rewatching are never touched, and an entry is never removed. A tracker the
/// user has unlinked since is left out, so the others are still undone; it is missing from what <see cref="UndoStarted"/> restores.
/// </summary>
public sealed class ProgressUndo(OperationStore store, IMatchTrackers trackers, TimeProvider clock) {
    public const int MaxTargets = 8;

    internal UndoCheck Check(Guid userId, UndoRequest request) {
        if (request.Targets is not { Count: > 0 and <= MaxTargets })
            return new UndoCheck.Invalid($"Choose between one and {MaxTargets} updates to undo.");
        if (request.Targets.GroupBy(target => (target.Provider, target.TargetId)).Any(group => group.Count() > 1))
            return new UndoCheck.Invalid("Each update can be undone once per request.");
        if (store.Read(request.OperationId) is not { } view)
            return new UndoCheck.NotFound();
        if (view.UserId != userId)
            return new UndoCheck.Forbidden();
        if (view.FinishedUtc == null)
            return new UndoCheck.Refused("not-finished");
        if (!UndoEligibility.Within(view.FinishedUtc, clock.GetUtcNow()))
            return new UndoCheck.Refused("too-old");

        IReadOnlyList<RecordedAction> actions = store.ReadActions(request.OperationId);
        var edits = new List<CheckedEdit>();
        var restored = new List<UndoTarget>();
        foreach (UndoTargetRef target in request.Targets) {
            RecordedAction? action = actions.LastOrDefault(action =>
                action.Provider == target.Provider && action.TargetId == target.TargetId && action.Outcome == OutcomeKind.Confirmed);
            if (action == null)
                return new UndoCheck.NotFound();
            if (!UndoEligibility.Allows(view.Kind, action.Outcome, action.Meaningful, action.ConfirmedStatus, action.PlannedChange, action.PlannedAgainst)
                || action is not { PlannedChange: { } change, PlannedAgainst: { List: { } before } against })
                return new UndoCheck.Refused("not-undoable");
            if (trackers.ForOwner(userId, target.Provider) is not { } tracker)
                continue;
            // What the write left: its planned status and progress (a status-only tracker keeps the progress it had), and the
            // score as it was, since a sync never sets one.
            int shownProgress = tracker.Capabilities.TracksProgress ? change.Progress : before.Progress;
            var shown = new ShownStateContract(change.Status, shownProgress, change.Score ?? before.Score);
            var edit = new EntryEditContract(target.Provider, against.Entry.Id, against.Entry.AlternativeId, shown, before.Status, before.Progress, null, false);
            string title = action.TargetTitle.Length > 0 ? action.TargetTitle : against.Entry.Id.ToString(CultureInfo.InvariantCulture);
            edits.Add(new CheckedEdit(tracker, edit, against.Entry, title));
            restored.Add(new UndoTarget(target.Provider, target.TargetId, before.Status, before.Progress));
        }
        return edits.Count == 0 ? new UndoCheck.Refused("not-linked") : new UndoCheck.Ready(view.Source, edits, restored);
    }
}
