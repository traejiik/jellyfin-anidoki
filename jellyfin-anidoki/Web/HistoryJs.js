// The History table on the user's page and the admin's History section, with its loading, failed, storage and empty
// states and pages of 10. Every state keeps the heading row, so the panel does not jump when rows arrive.
import { historyMessages, historyRow, pageRange, retryNowLabel, retryNowMessage, historyUpdated, undoLabel, undoingSpoken, undoMessage } from './history-state.js';

export const pageSize = 10;

/** How often, and how many times, Retry now and Undo ask whether their operation finished (as the popup does). */
export const retryPollMs = 1000, retryPollLimit = 60;
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));

/**
 * Renders into container. load(offset, limit) resolves to { entries, more } or rejects with the failed Response.
 * own: the signed-in user's history (wording "your"). userName(id): adds a User column, for the admin's all-users table.
 * runRetry(retryId) resolves to { operationId } or rejects with the Response, and watch(operationId) resolves to the
 * operation: given both (the user's own page only), the table gets a narrow Actions column, and a Retrying line an icon
 * there that runs Retry now. undo(operationId, targets) resolves to the undo route's UndoStarted, and undoResult(id) to its
 * results: given both, an Updated line that can be undone gets an Undo icon there too. delay(ms): a test seam.
 */
export default function renderHistory(container, { load, own = true, userName, runRetry, watch, undo, undoResult, delay = wait }, common, signal) {
    const canRetry = Boolean(runRetry && watch), canUndo = Boolean(undo && undoResult);
    const actions = (canRetry || canUndo) && !userName;
    const columns = userName ? ['Episode', 'User', 'Trigger', 'When', 'Result'] : ['Episode', 'Trigger', 'When', 'Result', ...(actions ? ['Actions'] : [])];
    const table = common.element('table', 'doki-update-table');
    if (userName) table.classList.add('doki-update-table-users');
    if (actions) table.classList.add('doki-update-table-actions');
    const head = common.element('thead'), headRow = common.element('tr');
    for (const name of columns) {
        // The Actions heading is for assistive technology; the column stays as narrow as its icon.
        const cell = common.element('th', `doki-update-${name.toLowerCase()}`, name === 'Actions' ? '' : name); cell.scope = 'col';
        if (name === 'Actions') cell.append(common.element('span', 'doki-sr-only', name));
        headRow.append(cell);
    }
    head.append(headRow);
    const body = common.element('tbody');
    table.append(head, body);
    const shell = common.element('div', 'doki-table-shell'); shell.append(table);
    const spoken = common.element('p', 'doki-sr-only'); spoken.setAttribute('role', 'status');
    const pager = common.element('nav', 'doki-pager'); pager.setAttribute('aria-label', 'History pages'); pager.hidden = true;
    const step = (label, icon) => {
        const button = common.element('button', 'doki-button doki-icon-button'); button.type = 'button';
        button.setAttribute('aria-label', label); button.title = label; button.append(common.icon(icon));
        return button;
    };
    const previous = step('Previous page', 'chevron-left'), next = step('Next page', 'chevron-right');
    const range = common.element('span', 'doki-pager-range');
    const steps = common.element('div', 'doki-pager-steps'); steps.append(previous, next);
    pager.append(range, steps);
    container.classList.add('doki-history');
    container.replaceChildren(shell, pager, spoken);
    let offset = 0;

    const message = (text, tone, retry) => {
        const row = common.element('tr'), cell = common.element('td', 'doki-update-message'); cell.colSpan = columns.length;
        cell.dataset.tone = tone;
        const words = common.element('p');
        if (tone === 'attention') words.append(common.icon('triangle'));
        words.append(text); cell.append(words);
        if (retry) { const again = common.element('button', 'doki-button', 'Try again'); again.type = 'button'; again.addEventListener('click', retry, { signal }); cell.append(again); }
        row.append(cell); body.replaceChildren(row);
    };
    const skeleton = rows => {
        table.setAttribute('aria-busy', 'true');
        body.replaceChildren(...Array.from({ length: rows }, () => {
            const row = common.element('tr', 'doki-update-loading'); row.setAttribute('aria-hidden', 'true');
            for (const _ of columns) { const cell = common.element('td'); cell.append(common.element('span', 'doki-update-skeleton')); row.append(cell); }
            return row;
        }));
        spoken.textContent = own ? historyMessages.loading.own : historyMessages.loading.other;
    };
    const rowFor = entry => {
        const item = historyRow(entry);
        const row = common.element('tr'); row.dataset.operation = entry.operationId;
        const episode = common.element('td', 'doki-update-episode');
        const who = userName ? userName(entry.userId) : '';
        episode.append(common.element('span', 'doki-update-meta', [item.when, who, item.trigger].filter(Boolean).join(' · ')));
        const name = common.element('span', 'doki-update-name');
        const title = common.element('strong', 'doki-update-title', item.title); title.title = item.title;
        name.append(title);
        if (item.episode) name.append(common.element('span', 'doki-muted doki-update-number', item.episode));
        episode.append(name);
        const result = common.element('td', 'doki-update-result');
        const tools = common.element('td', 'doki-update-actions');
        item.lines.forEach((line, index) => {
            const node = common.element('span', 'doki-update-line', line.text); node.dataset.tone = line.tone; result.append(node);
            const retry = actions && canRetry && line.retryId, undoable = actions && canUndo && line.undo;
            if (!retry && !undoable) return;
            const provider = entry.results[index]?.provider;
            const notes = common.element('span', 'doki-update-notes'); result.append(notes);
            if (retry) { tools.append(retryAction(line.retryId, provider, notes, entry.operationId)); return; }
            // An undo this page ran (or is running) keeps its result when the row is drawn again, and is not offered twice.
            const key = `${line.undo.operationId}:${provider}`;
            undoNotes.set(key, notes);
            if (undone.has(key)) notes.append(noteFor(undone.get(key)));
            else if (!undoing.has(key)) tools.append(undoAction(line.undo, provider, key, !Number.isInteger(entry.episode)));
        });
        row.append(episode);
        if (userName) row.append(common.element('td', 'doki-update-user', who));
        row.append(common.element('td', 'doki-update-trigger', item.trigger), common.element('td', 'doki-update-when', item.when), result);
        if (actions) {
            row.append(tools); row.dataset.actions = String(tools.children.length);
            if (tools.children.length) row.classList.add('doki-update-has-action');
        }
        return row;
    };
    // Undo results by `${operationId}:${provider}`: the message once finished, whether one is running, and the line's current
    // notes, so a row drawn again (Retry now on another line, paging back) shows them instead of offering Undo again.
    const undone = new Map(), undoing = new Set(), undoNotes = new Map();
    const noteFor = message => {
        const node = common.element('span', 'doki-update-line', message.text); node.dataset.tone = message.tone;
        return node;
    };
    const sizeActions = rows => table.style?.setProperty('--doki-action-count', String(Math.max(1, ...rows.map(row => Number(row.dataset.actions ?? 0)))));
    // Draws one entry again from a fresh page read, leaving every other row (and its results and focus) alone.
    const refreshRow = async operationId => {
        let page;
        try { page = await load(offset, pageSize); } catch { return; }
        if (signal.aborted) return;
        const fresh = page.entries.find(each => each.operationId === operationId);
        const old = [...body.children].find(row => row.dataset.operation === operationId);
        if (!fresh || !old) { await show(offset); return; }
        old.replaceWith(rowFor(fresh));
        sizeActions([...body.children]);
    };
    // An action in the Actions column: an icon named by a delayed tooltip, with what came of it under the tracker's line.
    // The icon is never moved or disabled while it has focus (aria-disabled instead), so a keyboard user keeps their place.
    // run(step) does the work; step.finish(message) ends the action (the icon goes and the message takes its focus),
    // step.again(message) keeps the icon to try again, step.say(text) speaks without ending it. notes is the line's notes,
    // or a function giving its current ones when the row may be drawn again meanwhile.
    const iconAction = (icon, label, notes, run) => {
        const button = common.element('button', 'doki-icon-action'); button.type = 'button'; button.dataset.icon = icon;
        button.setAttribute('aria-label', label);
        const tip = common.element('span', 'doki-icon-tip', label); tip.setAttribute('aria-hidden', 'true'); button.append(tip);
        const note = noteFor, lines = () => typeof notes === 'function' ? notes() : notes;
        let sending = false;
        const step = {
            say: text => { spoken.textContent = text; },
            finish: message => {
                button.removeAttribute('aria-busy');
                // Focus follows only if the icon still has it: an undo can answer long after the user moved on.
                const had = (button.ownerDocument ?? globalThis.document)?.activeElement === button;
                const node = note(message); node.setAttribute('tabindex', '-1');
                lines()?.replaceChildren(node); button.remove();
                if (had) node.focus?.();
                spoken.textContent = message.spoken;
            },
            again: message => {
                sending = false; button.removeAttribute('aria-busy'); button.removeAttribute('aria-disabled');
                lines()?.replaceChildren(note(message)); spoken.textContent = message.spoken;
            }
        };
        button.addEventListener('click', async () => {
            if (sending) return;
            sending = true; button.setAttribute('aria-disabled', 'true'); button.setAttribute('aria-busy', 'true');
            lines()?.replaceChildren();
            await run(step);
        }, { signal });
        return button;
    };
    // Polls until finished(answer) or the limit; the last answer, or null when it gave up or the page went away.
    const poll = async (read, finished) => {
        for (let attempt = 0; attempt < retryPollLimit; attempt++) {
            await delay(retryPollMs);
            if (signal.aborted) return null;
            const answer = await read().catch(() => null);
            if (signal.aborted) return null;
            if (answer && finished(answer)) return answer;
        }
        return null;
    };
    const refusalOf = async error => error?.status === 409 ? await error.json().catch(() => null) : null;
    // Retry now (Phase 8 D9): runs the queued retry, then draws its entry again once it finished.
    const retryAction = (retryId, provider, notes, entryId) => iconAction('retry', retryNowLabel(provider), notes, async step => {
        let operationId;
        try {
            ({ operationId } = await runRetry(retryId));
        } catch (error) {
            if (signal.aborted) return;
            const refusal = await refusalOf(error);
            const message = retryNowMessage(refusal?.reason ?? 'failed', provider, { untilUtc: refusal?.untilUtc });
            if (message.reload) { await refreshRow(entryId); if (!signal.aborted) step.say(message.spoken); return; }
            // A refusal ends the action; a failure keeps the icon to try again.
            if (['running', 'rate-limited'].includes(refusal?.reason)) step.finish(message);
            else step.again(message);
            return;
        }
        if (signal.aborted) return;
        step.finish(retryNowMessage('started', provider));
        if (await poll(() => watch(operationId), operation => !['Queued', 'Running'].includes(operation.state))) {
            await refreshRow(entryId);
            if (!signal.aborted) step.say(historyUpdated);
        }
    });
    // Undo (Phase 8 D10): the toast's undo of this tracker's writes in that update, shown under the line. No reload,
    // which would offer Undo again on the same line.
    const undoAction = (reference, provider, key, isMovie) => iconAction('undo', undoLabel(provider), () => undoNotes.get(key), async step => {
        const targets = reference.targets.map(targetId => ({ provider, targetId }));
        const done = message => { undone.set(key, message); undoing.delete(key); step.finish(message); };
        undoing.add(key);
        let started;
        try {
            started = await undo(reference.operationId, targets);
        } catch (error) {
            if (signal.aborted) return;
            const refusal = await refusalOf(error);
            if (refusal?.reason) done(undoMessage({ refused: refusal.reason }, provider));
            else { undoing.delete(key); step.again(undoMessage({ refused: 'failed' }, provider)); }
            return;
        }
        if (signal.aborted) return;
        step.say(undoingSpoken(provider));
        const outcome = await poll(() => undoResult(started.operationId), answer => answer.finished);
        if (signal.aborted) return;
        // Still running when History stopped waiting (it queues behind the user's other updates): it may yet take effect.
        // Once finished, a target the undo never answered for could not be undone, as in the toast.
        const results = targets.map(target => !outcome?.finished ? 'Unconfirmed'
            : outcome.results?.find(each => each.provider === provider && each.entryId === target.targetId)?.result ?? 'Refused');
        const restored = started.restored?.find(each => each.provider === provider);
        done(undoMessage({ results }, provider, { restored, isMovie }));
    });
    const failure = async error => {
        if (error?.status === 503) {
            const detail = await error.json().catch(() => null);
            if (detail?.storageUnavailable) return 'storage';
        }
        return 'failed';
    };
    async function show(start = 0) {
        const moving = start !== offset;
        skeleton(moving ? Math.max(body.children.length, 3) : 3);
        previous.disabled = next.disabled = true;
        try {
            const page = await load(start, pageSize);
            if (signal.aborted) return;
            offset = start;
            if (!page.entries.length) message(own ? historyMessages.empty : historyMessages.emptyOther, 'muted');
            else {
                const shown = page.entries.map(rowFor);
                body.replaceChildren(...shown);
                // The Actions column is as wide as the busiest row on the page, so a row's icons sit side by side.
                sizeActions(shown);
            }
            pager.hidden = offset === 0 && !page.more;
            previous.disabled = offset === 0; next.disabled = !page.more;
            range.textContent = pageRange(offset, page.entries.length, page.total);
            spoken.textContent = moving ? range.textContent : '';
            if (moving) shell.scrollIntoView?.({ block: 'nearest' });
        } catch (error) {
            if (signal.aborted) return;
            spoken.textContent = '';
            pager.hidden = true;
            if (await failure(error) === 'storage') message(own ? historyMessages.storage : historyMessages.adminStorage, 'attention');
            else message(own ? historyMessages.failed.own : historyMessages.failed.other, 'error', () => show(start));
        } finally {
            if (!signal.aborted) table.removeAttribute('aria-busy');
        }
    }
    previous.addEventListener('click', () => show(Math.max(0, offset - pageSize)), { signal });
    next.addEventListener('click', () => show(offset + pageSize), { signal });
    show(0);
    return { reload: () => show(0) };
}
