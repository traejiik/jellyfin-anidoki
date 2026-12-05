import { needsSignIn, outcomeLines, providerName, resultHeading, undoTargets } from './outcome-lines.js';

const active = new Set(['Pending', 'Queued', 'Sending']);
// States with no tracker results to word; the rest take the playback toast's headings (resultHeading).
const headings = { Queued: 'Tracker update queued', Sending: 'Updating trackers…', Partial: 'Partial update', NoChange: 'Already up to date',
    Confirmed: 'Logged', Skipped: 'Skipped', Unresolved: 'No match', Failed: 'Not updated', Unconfirmed: 'Not confirmed',
    Cancelled: 'Tracker update cancelled', Dismissed: 'Tracker update dismissed', Expired: 'Confirmation expired', Superseded: 'Updated by completed playback' };
// Dismissing is the viewer's choice, so it is neutral rather than an error.
const tones = { Pending: 'active', Queued: 'active', Sending: 'active', Confirmed: 'success', Superseded: 'success', Partial: 'attention', Skipped: 'attention', Unresolved: 'attention', Unconfirmed: 'attention', Failed: 'error', NoChange: 'neutral', Cancelled: 'neutral', Dismissed: 'neutral', Expired: 'neutral' };
const icons = { Queued: 'clock', Confirmed: 'check', Superseded: 'check', Partial: 'triangle', NoChange: 'dash', Skipped: 'skip', Unresolved: 'question', Failed: 'cross', Unconfirmed: 'triangle' };
// The results already say what happened here, notes included, so the server's sentence would only repeat them.
const linesSpeak = new Set(['Confirmed', 'Partial', 'NoChange', 'Skipped', 'Failed', 'Unconfirmed']);
// These explain the result, so they read after it.
const afterLines = new Set(['Unresolved', 'Failed', 'Unconfirmed']);
// A finished update whose results the popup can show.
const results = new Set(['Confirmed', 'Partial', 'NoChange', 'Skipped', 'Unresolved', 'Failed', 'Unconfirmed', 'Superseded']);
const withResults = new Set(['Confirmed', 'Skipped', 'Unresolved', 'Failed', 'Unconfirmed']);
export function buildManualMarkPresentation(operation) {
    const state = operation.state, outcomes = operation.outcomes ?? [], lines = outcomeLines(outcomes, operation.sourceTitle, { withNotes: true });
    // The trackers the card updates, as linked when it was made; a single one is named.
    const linked = (operation.trackers ?? []).map(providerName), one = linked.length === 1 ? linked[0] : '';
    const worded = withResults.has(state) && resultHeading(outcomes);
    const heading = state === 'Pending' ? (one ? `Update ${one}?` : 'Update trackers?') : worded?.heading ?? headings[state] ?? 'Tracker update';
    return { lines, heading,
        tone: tones[state] ?? 'neutral', icon: icons[state] ?? '', terminal: !active.has(state), spinner: state === 'Sending',
        confirmLabel: one ? `Update ${one}` : 'Update trackers',
        detailAfterLines: afterLines.has(state),
        // The viewer's tracking settings are where to fix these. A skip without results (a bulk or movie mark) never reached a tracker.
        settingsLink: (state === 'Skipped' && lines.length > 0) || state === 'Unresolved' || (['Failed', 'Partial'].includes(state) && outcomes.some(needsSignIn)),
        undoTargets: ['Confirmed', 'Partial'].includes(state) ? undoTargets(outcomes) : [],
        editLink: results.has(state) && (state !== 'Skipped' || lines.length > 0),
        detail: linesSpeak.has(state) && lines.length ? '' : operation.reason || (state === 'Pending' ? 'Jellyfin is marked watched. Confirm within two minutes to update trackers.' : state === 'Sending' ? 'Updating has already started. Closing this card does not undo a transmitted update.' : '') };
}
export function createManualMarkState() {
    const operations = new Map(), hidden = new Set();
    return { operations,
        upsert(operation) { if (!operation?.operationId || !Number.isSafeInteger(operation.revision)) return false; const existing = operations.get(operation.operationId); if (existing && existing.revision >= operation.revision) return false; if (!existing && operations.size >= 256) {
            const retired = [...operations.values()].find(o => !active.has(o.state));
            if (!retired) return false;
            operations.delete(retired.operationId); hidden.delete(retired.operationId);
        }
        operations.set(operation.operationId, operation); return true; },
        visible() { return [...operations.values()].filter(o => !hidden.has(o.operationId)).sort((a,b) => Number(!active.has(a.state))-Number(!active.has(b.state))).slice(0,2); },
        hide(id) { hidden.add(id); }, clear() { operations.clear(); hidden.clear(); }
    };
}
