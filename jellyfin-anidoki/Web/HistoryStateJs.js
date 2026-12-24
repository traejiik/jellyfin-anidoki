// Wording for history, last update and account attention, from the server's codes (HistoryReader, AccountAttention).
// Pure, so the Node tests can check every row of the Phase 5 design's Wording tables.
import { providerName, skipReason, undoneEntry } from './outcome-lines.js';

const minute = 60 * 1000, hour = 60 * minute, day = 24 * hour;
const plural = (count, unit) => `${count} ${unit}${count === 1 ? '' : 's'}`;
const capital = text => text.charAt(0).toUpperCase() + text.slice(1);
const ordinal = number => {
    const tens = number % 100;
    const suffix = tens >= 11 && tens <= 13 ? 'th' : { 1: 'st', 2: 'nd', 3: 'rd' }[number % 10] ?? 'th';
    return `${number}${suffix}`;
};

/** "just now", "12 minutes ago", "1 hour ago", "yesterday", "3 days ago"; lower case, for use inside a sentence. */
export function relativeTime(time, now = Date.now()) {
    const elapsed = Math.max(0, new Date(now).getTime() - new Date(time).getTime());
    if (elapsed < minute) return 'just now';
    if (elapsed < hour) return `${plural(Math.floor(elapsed / minute), 'minute')} ago`;
    if (elapsed < day) return `${plural(Math.floor(elapsed / hour), 'hour')} ago`;
    const days = Math.floor(elapsed / day);
    return days === 1 ? 'yesterday' : `${days} days ago`;
}

/** The same, standing alone: "Yesterday", "Just now". */
export const relativeLabel = (time, now) => capital(relativeTime(time, now));

export const noRecentUpdates = 'No updates in the last 30 days';

/** The Users table's Last update cell: a time, "No updates…" when linked but nothing in retention, "—" when nothing is linked. */
export function lastUpdateCell(lastUpdateUtc, linked, now) {
    if (!linked) return '—';
    return lastUpdateUtc ? relativeLabel(lastUpdateUtc, now) : noRecentUpdates;
}

/** A linked account row's second line. */
export const lastUpdateLine = (lastUpdateUtc, now) => lastUpdateUtc ? `Last update ${relativeTime(lastUpdateUtc, now)}` : noRecentUpdates;

/**
 * An account's attention line, or '' when it needs none. surface: 'table' (short), 'user' (their own page) or 'admin'
 * (the admin's panel for userName).
 */
export function attentionText(provider, attention, { surface, userName = 'the user', now } = {}) {
    if (!attention) return '';
    const name = providerName(provider), when = relativeTime(attention.sinceUtc, now), token = provider === 'Annict';
    if (attention.kind === 'UpdatesFailing') {
        if (surface === 'table') return `${name} updates are failing`;
        return `Updates are failing: ${name} was ${attention.step === 'transient' ? 'unreachable' : 'busy'}. Tried 4 times over 7 hours, then stopped.`;
    }
    if (attention.kind !== 'SignInRejected') return '';
    if (surface === 'table') return `${name} needs a new ${token ? 'token' : 'sign-in'}`;
    if (token) return surface === 'admin'
        ? `Annict rejected ${userName}’s token ${when}. Nothing is sent to Annict until you add a new one.`
        : `Annict rejected your token ${when}. Nothing is sent to Annict until your administrator adds a new one.`;
    return surface === 'admin'
        ? `${name} rejected the sign-in ${when}. Nothing is sent to ${name} until ${userName} signs in again.`
        : `${name} rejected your sign-in ${when}. Nothing is sent to ${name} until you sign in again.`;
}

/** One tracker's line in a history entry: { text, tone }. Tones: success, attention, muted. */
export function resultLine(result) {
    const name = providerName(result.provider);
    switch (result.result) {
        case 'Updated': return { text: result.try ? `${name} updated on the ${ordinal(result.try)} try` : `${name} updated`, tone: 'success', ...(result.undo ? { undo: result.undo } : {}) };
        case 'Retrying': return { text: `${name} failed, retrying`, tone: 'attention', ...(result.retryId ? { retryId: result.retryId } : {}) };
        case 'GaveUp': return { text: `${name} failed, gave up`, tone: 'attention' };
        case 'NeedsSignIn': return { text: `${name} needs a new ${result.provider === 'Annict' ? 'token' : 'sign-in'}`, tone: 'attention' };
        case 'Unconfirmed': return { text: `${name} may have updated; check it`, tone: 'attention' };
        case 'Skipped': {
            const reason = skipReason(result.step);
            return { text: reason ? `${name} skipped: ${reason.charAt(0).toLowerCase()}${reason.slice(1)}` : `${name} skipped`, tone: 'muted' };
        }
        case 'Unresolved': return { text: `${name}: no matching entry`, tone: 'muted' };
        default: return { text: `${name} failed`, tone: 'attention' };
    }
}

export const noChangeLine = { text: 'No change needed', tone: 'muted' };

/** Tracker names as part of a sentence: "AniList", "AniList and Kitsu", "MyAnimeList, AniList and Kitsu". */
const namesOf = providers => {
    const names = providers.map(providerName);
    return names.length < 2 ? names.join('') : `${names.slice(0, -1).join(', ')} and ${names.at(-1)}`;
};

/** What to speak when one action answered for several trackers at once: answers is [{ provider, message }]. */
export const spokenAnswers = answers => answers.length === 1 ? answers[0].message.spoken
    : answers.map(({ provider, message }) => `${providerName(provider)}: ${message.text.replace(/[.…]$/, '')}.`).join(' ');

// Retry now on a row's Retrying lines (Phase 8 D9).
/** The Retry now icon's name, for its tooltip and assistive technology: it retries every tracker it names. */
export const retryNowLabel = providers => `Retry ${namesOf(providers)} now`;
export const historyUpdated = 'History updated';
const shortTime = time => new Date(time).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });

/**
 * What the line says after Retry now: { text, tone, spoken, reload }. answer: 'started', or the route's refusal
 * ('running', 'rate-limited' with untilUtc, when the queued retry runs, 'gone'), or 'failed'. reload: show the page again instead of a line.
 */
export function retryNowMessage(answer, provider, { untilUtc, formatTime = shortTime } = {}) {
    const name = providerName(provider);
    const said = (text, tone, { spoken = text, reload = false } = {}) => ({ text, tone, spoken, reload });
    switch (answer) {
        case 'started': return said('Retrying now…', 'muted', { spoken: `Retrying ${name} now` });
        case 'running': return said(`${name} is already retrying.`, 'muted');
        case 'rate-limited': return said(`${name} is limiting requests. The retry runs at ${formatTime(untilUtc)}.`, 'attention');
        case 'gone': return said('That retry already ran', 'muted', { reload: true });
        default: return said('Could not start the retry. Check your connection to Jellyfin, then try again.', 'attention');
    }
}

const triggers = { Playback: 'Playback', WatchedToggle: 'Marked watched', ConfirmedManual: 'Confirmed mark', Retry: 'Retry', Edit: 'Edited in AniDōki' };

/** A history entry ready to render: title, episode label, trigger, when, and its result lines. */
export function historyRow(entry, now) {
    return {
        id: entry.operationId,
        title: entry.title,
        episode: Number.isInteger(entry.episode) ? `Episode ${entry.episode}` : '',
        trigger: triggers[entry.trigger] ?? 'Update',
        when: relativeLabel(entry.whenUtc, now),
        lines: entry.results?.length ? entry.results.map(resultLine) : [noChangeLine]
    };
}

export const historyMessages = {
    loading: { own: 'Loading your history…', other: 'Loading history…' },
    failed: { own: 'Could not load your history. Check your connection to Jellyfin, then try again.', other: 'Could not load this history. Check your connection to Jellyfin, then try again.' },
    storage: 'History is unavailable because AniDōki could not open its storage. Trackers are not being updated either. Your administrator can see why on the AniDōki settings page.',
    adminStorage: 'History is unavailable because AniDōki could not open its storage. Trackers are not being updated either. The AniDōki settings page says why.',
    empty: 'No updates in the last 30 days. They appear here after you watch an episode or mark one watched.',
    emptyOther: 'No updates in the last 30 days. They appear here after a user watches an episode or marks one watched.'
};

/** The pager's words for the rows shown: "11–20 of 42". */
export const pageRange = (offset, count, total) => count ? `${offset + 1}–${offset + count}${Number.isInteger(total) ? ` of ${total}` : ''}` : '';

// Undo on a row's Updated lines (Phase 8 D10), in the toast's words (outcome-lines.js).
const updatesOf = providers => `${namesOf(providers)} update${providers.length === 1 ? '' : 's'}`;
/** A single tracker's Undo, for its tooltip and assistive technology. */
export const undoLabel = provider => `Undo ${updatesOf([provider])}`;
/** A row with several trackers: the icon that opens the bubble, the bubble itself, and its All button. */
export const undoChoice = { icon: 'Undo this update', bubble: 'Undo on', all: 'All' };
export const undoAllLabel = providers => `Undo all: ${namesOf(providers)}`;
export const undoingSpoken = providers => `Undoing ${updatesOf(providers)}`;

/**
 * What the line says after Undo: { text, tone, spoken }. answer: { results } (each target's result from the undo route; the
 * worst speaks for the line, ranked as the toast ranks them) or { refused } (the route's 409 reason, or 'failed').
 * restored: { progress } the entry went back to, for "Undone · Episode N". brief: leave out that Jellyfin still shows it
 * watched, which one line says for the whole row.
 */
export function undoMessage(answer, provider, { restored, isMovie = false, brief = false } = {}) {
    const name = providerName(provider);
    const said = (text, tone) => ({ text, tone, spoken: text });
    if (answer?.refused === 'too-old') return said('Too late to undo: updates can be undone for 24 hours.', 'attention');
    if (answer?.refused === 'not-linked') return said(`${name} isn’t linked any more, so this can’t be undone.`, 'attention');
    const results = answer?.results?.length ? answer.results : ['Refused'];
    const worst = results.map(result => undoneEntry({ provider }, result, restored, { isMovie, userPages: true }))
        .reduce((low, each) => each.rank < low.rank ? each : low);
    const undone = worst.tone === 'neutral';
    return said(brief && undone ? worst.text : `${worst.text}. ${worst.note}`, undone ? 'muted' : 'attention');
}
