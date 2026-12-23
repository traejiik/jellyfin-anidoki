// One outcome → line mapping for the playback toast and the manual card, so their wording cannot drift.
// Discord says the same in Notifications/Discord/DiscordOutcomeText.cs.
export const providerNames = { AniList: 'AniList', Mal: 'MyAnimeList', Kitsu: 'Kitsu', Annict: 'Annict', Shikimori: 'Shikimori', Simkl: 'Simkl' };
export const providerName = id => providerNames[id] ?? 'Tracker';
export const list = values => values.length < 2 ? values[0] : `${values.slice(0, -1).join(', ')} and ${values.at(-1)}`;

// Step codes the planner records; the line icon already says "skipped".
const reasons = {
    'already-watched': 'Episode already watched',
    'manual-forward-only': 'Already at or past this episode',
    'rewatch-disabled': 'Completed, and rewatching is off',
    'rewatch-unclear': 'This rewatch may already be counted',
    'rewatch-unsupported': 'Rewatching is not supported',
    'plan-to-watch-only': 'Not on Plan to Watch',
    'match-ignored': 'Ignored by a saved match',
    'edit-stale': 'Changed on the tracker since you opened it'
};
/** The planner's reason for a skip, or undefined for a step it does not name. */
export const skipReason = step => reasons[step];
// The resolver's reason codes for an unresolved result; any other code reads as no match.
const unresolved = {
    'no-cour-covers-episode': 'No entry covers this episode',
    'past-entry-end': 'No entry covers this episode',
    'no-ids': 'No tracker IDs for this series',
    'no-anidb-id': 'No tracker IDs for this series',
    'no-season': 'Season not recognised',
    'sequel-fetch-failed': "Couldn't read the next season"
};
const results = { NoChange: 'Already up to date', Skipped: 'Skipped', Unresolved: 'No matching entry found', Failed: 'Update failed', Unconfirmed: 'Update not confirmed' };
export const needsSignIn = outcome => outcome.kind === 'Failed' && outcome.step === 'unauthorized';
/**
 * What happens next after a failed or unconfirmed update, or '' for any other result. `retrying` is what the retry queue
 * decided for the tracker (ProviderWriteOutcome.Retrying), never a guess from the step.
 */
export function outcomeNote(outcome) {
    if (outcome.kind === 'Unconfirmed') return "It may have taken effect. It won't be retried automatically.";
    if (outcome.kind !== 'Failed') return '';
    if (needsSignIn(outcome)) return `Sign in to ${providerName(outcome.provider)} again.`;
    return outcome.retrying === true ? 'Will retry automatically.' : 'Not retried automatically.';
}
// Read out in place of the icon, which is decoration.
const spoken = { Confirmed: 'Updated', NoChange: 'No change', Skipped: 'Skipped', Unresolved: 'Unresolved', Failed: 'Failed', Unconfirmed: 'Not confirmed' };
const tones = { Confirmed: 'success', NoChange: 'neutral', Skipped: 'attention', Unresolved: 'attention', Unconfirmed: 'attention', Failed: 'error' };
const icons = { Confirmed: 'check', NoChange: 'dash', Skipped: 'skip', Unresolved: 'question', Unconfirmed: 'triangle', Failed: 'cross' };
// Worst first: a tracker's line takes the icon of its worst entry. Undo results slot in between (undoneEntry).
const ranks = { Failed: 0, Unconfirmed: 1, Unresolved: 2, Skipped: 3, Confirmed: 4, NoChange: 5 };
const text = value => String(value ?? '').slice(0, 256);
const comparable = value => String(value ?? '').normalize('NFKD').replace(/[^\p{L}\p{N}]+/gu, '').toLowerCase();
/** The key an outcome, its Undo target and its undo result share. */
export const outcomeKey = outcome => `${outcome.provider}:${outcome.targetId}`;
/** The trackers the results name, in order, each once. */
export const trackerNames = outcomes => [...new Set((outcomes ?? []).map(outcome => providerName(outcome.provider)))];

/** The tracker entry is named only when it differs from the Jellyfin series, e.g. a split season's STAGE entry. */
export function showsEntryTitle(outcome, sourceTitle) {
    return Boolean(outcome.targetTitle) && comparable(outcome.targetTitle) !== comparable(sourceTitle);
}

/**
 * One entry of a tracker's line. `text` is the result without the tracker, which has its own column: "Episode 1 · Completed"
 * for a confirmed write, else the reason and the episode when the outcome has one. `entry` names the entry when it differs.
 */
export function describeOutcome(outcome, sourceTitle, { isMovie = false, withNotes = false } = {}) {
    const status = outcome.status?.replaceAll('_', ' ');
    const episode = !isMovie && !outcome.statusOnly && Number.isInteger(outcome.progress) ? `Episode ${outcome.progress}` : '';
    const result = outcome.kind === 'Confirmed'
        ? [episode, status].filter(Boolean).join(' · ') || 'Updated'
        : [reasons[outcome.step] ?? (outcome.kind === 'Unresolved' ? unresolved[outcome.reason] : undefined) ?? results[outcome.kind] ?? 'Updated', episode].filter(Boolean).join(' · ');
    return {
        key: outcomeKey(outcome),
        tracker: providerName(outcome.provider),
        rank: ranks[outcome.kind] ?? 5,
        tone: tones[outcome.kind] ?? 'neutral',
        icon: icons[outcome.kind] ?? 'dash',
        spoken: spoken[outcome.kind] ?? 'Result',
        entry: showsEntryTitle(outcome, sourceTitle) ? text(outcome.targetTitle) : '',
        text: result,
        note: withNotes ? outcomeNote(outcome) : ''
    };
}

/**
 * One line per tracker, in the order the sync produced them; a repeated result for one entry keeps its last position. A tracker
 * that wrote more than one entry (a sequel walk) gets one line, with its worst result's icon and each entry under it.
 * `undo`, when given, may describe an outcome's undo result in place of the outcome (withUndo).
 */
export function outcomeLines(outcomes, sourceTitle, options = {}) {
    const latest = new Map();
    for (const outcome of outcomes ?? []) {
        const key = `${outcome.provider}:${outcome.targetId}:${outcome.kind}:${outcome.step}`;
        latest.delete(key);
        latest.set(key, outcome);
    }
    const groups = new Map();
    for (const outcome of latest.values()) {
        const described = { ...describeOutcome(outcome, sourceTitle, options), ...options.undo?.(outcome) };
        const group = groups.get(outcome.provider) ?? { key: outcome.provider, tracker: described.tracker, entries: [] };
        group.entries.push(described);
        groups.set(outcome.provider, group);
    }
    return [...groups.values()].map(group => {
        const worst = group.entries.reduce((a, b) => b.rank < a.rank ? b : a);
        return { key: group.key, tracker: group.tracker, tone: worst.tone, icon: worst.icon, spoken: worst.spoken,
            entries: group.entries.map(({ key, entry, text, note }) => ({ key, entry, text, note })) };
    });
}

/**
 * The heading of a set of results, or null when none is worth one. It names the tracker only when the results name one.
 * Worst first when nothing changed: Failed, Unconfirmed, Unresolved, Skipped.
 */
export function resultHeading(outcomes) {
    const names = trackerNames(outcomes), one = names.length === 1 ? names[0] : '';
    const changed = outcomes.filter(o => o.kind === 'Confirmed' && o.meaningfulChange);
    if (changed.length) {
        const completed = changed.every(o => !o.statusOnly && o.status === 'Completed');
        const statusOnly = changed.every(o => o.statusOnly);
        const heading = completed ? (one ? `Completed on ${one}` : 'Completed')
            : statusOnly ? (one ? `Status updated on ${one}` : 'Status updated') : (one ? `Logged to ${one}` : 'Logged');
        return { tone: 'success', icon: 'check', heading };
    }
    if (outcomes.some(o => o.kind === 'Failed')) return { tone: 'error', icon: 'cross', heading: 'Not updated' };
    if (outcomes.some(o => o.kind === 'Unconfirmed')) return { tone: 'attention', icon: 'triangle', heading: 'Not confirmed' };
    if (outcomes.some(o => o.kind === 'Unresolved')) return { tone: 'attention', icon: 'question', heading: one ? `No ${one} match` : 'No match' };
    if (outcomes.some(o => o.kind === 'Skipped')) return { tone: 'attention', icon: 'skip', heading: 'Skipped' };
    return null;
}

/** The lines a toast or card can undo together, each once. */
export const undoTargets = outcomes => [...new Map((outcomes ?? []).filter(o => o.undoable && o.kind === 'Confirmed')
    .map(o => [outcomeKey(o), { provider: o.provider, targetId: o.targetId }])).values()];

/** What an entry says after its undo: Saved, Stale, Unconfirmed, or anything else (Failed, NotFound, refused). */
export function undoneEntry(outcome, result, restored, { isMovie = false, userPages = false } = {}) {
    const name = providerName(outcome.provider);
    if (result === 'Saved') {
        const episode = !isMovie && !outcome.statusOnly && restored?.progress > 0 ? ` · Episode ${restored.progress}` : '';
        return { rank: 4.5, tone: 'neutral', icon: 'undo', spoken: 'Undone', text: `Undone${episode}`, note: 'Jellyfin still shows it watched.' };
    }
    if (result === 'Stale')
        return { rank: 3.5, tone: 'attention', icon: 'triangle', spoken: 'Not undone', text: 'Not undone', note: `Changed on ${name} since.` };
    if (result === 'Unconfirmed')
        return { rank: 1, tone: 'attention', icon: 'triangle', spoken: 'Not confirmed', text: 'Undo not confirmed', note: 'It may have taken effect.' };
    return { rank: 0, tone: 'error', icon: 'cross', spoken: 'Failed', text: "Couldn't undo",
        note: userPages ? 'Edit progress to change it.' : `Change it on ${name}.` };
}

/**
 * A presentation after its Undo finished: the undone lines say what happened, and when anything was undone the heading says
 * so. `undo.results` maps outcomeKey to a result (undoneEntry); `undo.restored` maps it to { status, progress }.
 */
export function withUndo(presentation, outcomes, sourceTitle, undo, { isMovie = false, userPages = false } = {}) {
    if (!presentation || !undo?.results) return presentation;
    const lines = outcomeLines(outcomes, sourceTitle, { isMovie, withNotes: true,
        undo: outcome => undo.results.has(outcomeKey(outcome)) && outcome.kind === 'Confirmed'
            ? undoneEntry(outcome, undo.results.get(outcomeKey(outcome)), undo.restored?.get(outcomeKey(outcome)), { isMovie, userPages }) : undefined });
    const done = { ...presentation, lines, undoTargets: [] };
    const saved = [...undo.results.values()].filter(result => result === 'Saved').length;
    if (!saved) return done;
    const names = trackerNames(outcomes);
    const heading = saved < undo.results.size ? 'Partially undone' : names.length === 1 ? `Undone update to ${names[0]}` : 'Undone';
    return { ...done, heading, tone: 'neutral', icon: 'undo' };
}
