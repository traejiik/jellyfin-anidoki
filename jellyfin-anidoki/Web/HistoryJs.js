// The History table on the user's page and the admin's History section, with its loading, failed, storage and empty
// states and pages of 10. Every state keeps the heading row, so the panel does not jump when rows arrive.
import { historyMessages, historyRow, pageRange, retryNowLabel, retryNowMessage, historyUpdated, spokenAnswers, undoAllLabel, undoChoice, undoLabel, undoingSpoken, undoMessage } from './history-state.js';
import { providerName } from './outcome-lines.js';

export const pageSize = 10;

/** How often, and how many times, Retry now and Undo ask whether their operation finished (as the popup does). */
export const retryPollMs = 1000, retryPollLimit = 60;
/** The most entries one undo request takes (ProgressUndo.MaxTargets). */
const undoLimit = 8;
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));

/**
 * Renders into container. load(offset, limit) resolves to { entries, more } or rejects with the failed Response.
 * own: the signed-in user's history (wording "your"). userName(id): adds a User column, for the admin's all-users table.
 * runRetry(retryId) resolves to { operationId } or rejects with the Response, and watch(operationId) resolves to the
 * operation: given both (the user's own page only), the table gets a narrow Actions column, and a row with Retrying lines
 * one icon there that runs Retry now for all of them. undo(operationId, targets) resolves to the undo route's UndoStarted,
 * and undoResult(id) to its results: given both, a row gets one Undo icon there for every line that can be undone. With
 * several, the icon opens a bubble to undo one tracker or all of them.
 * delay(ms): a test seam.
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
        const tools = common.element('td', 'doki-update-actions'), retries = [], undos = [];
        item.lines.forEach((line, index) => {
            const node = common.element('span', 'doki-update-line', line.text); node.dataset.tone = line.tone; result.append(node);
            const retry = actions && canRetry && line.retryId, undoable = actions && canUndo && line.undo;
            if (!retry && !undoable) return;
            const provider = entry.results[index]?.provider;
            const notes = common.element('span', 'doki-update-notes'); result.append(notes);
            if (retry) { retries.push({ provider, retryId: line.retryId, notes }); return; }
            // An undo this page ran (or is running) keeps its result when the row is drawn again, and is not offered twice.
            const key = `${line.undo.operationId}:${provider}`;
            undoNotes.set(key, notes);
            if (undone.has(key)) notes.append(noteFor(undone.get(key)));
            else if (!undoing.has(key)) undos.push({ provider, key, operationId: line.undo.operationId, targets: line.undo.targets });
        });
        // One icon per action, however many trackers it covers: a row of the same icon would not say which is whose.
        const isMovie = !Number.isInteger(entry.episode);
        if (retries.length) tools.append(retryAction(retries, entry.operationId));
        if (undos.length) tools.append((undos.length > 1 ? undoBubble : undoAction)(undos, entry.operationId, isMovie));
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
    // By entry: the undone line that says Jellyfin still shows the episode watched, and its message without that. One line
    // says it for the whole row, the last to be undone.
    const watchedLines = new Map();
    const noteFor = message => {
        const node = common.element('span', 'doki-update-line', message.text); node.dataset.tone = message.tone;
        node.setAttribute('tabindex', '-1');
        return node;
    };
    // Shows each answer under its tracker's line, and returns the first, which takes the focus of an icon that goes.
    const showAnswers = answers => answers.map(({ notes, message }) => {
        const node = noteFor(message); notes?.replaceChildren(node);
        return node;
    })[0];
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
    // An action in the Actions column: an icon named by a delayed tooltip, with what came of it under each tracker's line.
    // The icon is never moved or disabled while it has focus (aria-disabled instead), so a keyboard user keeps their place.
    // run(step) does the work; step.finish(node) ends the action (the icon goes and node takes its focus), step.again(label)
    // keeps the icon to try again for the trackers label names, step.say(text) speaks.
    const iconAction = (icon, label, run) => {
        const button = common.element('button', 'doki-icon-action'); button.type = 'button'; button.dataset.icon = icon;
        const tip = common.element('span', 'doki-icon-tip'); tip.setAttribute('aria-hidden', 'true'); button.append(tip);
        const named = text => { button.setAttribute('aria-label', text); tip.textContent = text; };
        named(label);
        let sending = false;
        const step = {
            say: text => { spoken.textContent = text; },
            finish: node => {
                button.removeAttribute('aria-busy');
                // Focus follows only if the icon still has it: an undo can answer long after the user moved on.
                const had = (button.ownerDocument ?? globalThis.document)?.activeElement === button;
                button.remove();
                if (had) node?.focus?.();
            },
            again: text => {
                sending = false; button.removeAttribute('aria-busy'); button.removeAttribute('aria-disabled');
                named(text);
            }
        };
        button.addEventListener('click', async () => {
            if (sending) return;
            sending = true; button.setAttribute('aria-disabled', 'true'); button.setAttribute('aria-busy', 'true');
            await run(step);
        }, { signal });
        return button;
    };
    const providersOf = lines => lines.map(line => line.provider);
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
    // Retry now (Phase 8 D9): runs the row's queued retries, then draws its entry again once they finished.
    // lines: [{ provider, retryId, notes }].
    const retryAction = (lines, entryId) => {
        let waiting = lines;
        const start = async line => {
            try {
                return { ...line, started: await runRetry(line.retryId), message: retryNowMessage('started', line.provider) };
            } catch (error) {
                const refusal = await refusalOf(error);
                // A refusal ends the action for that tracker; a failure can be tried again.
                return { ...line, again: !['running', 'rate-limited', 'gone'].includes(refusal?.reason),
                    message: retryNowMessage(refusal?.reason ?? 'failed', line.provider, { untilUtc: refusal?.untilUtc }) };
            }
        };
        return iconAction('retry', retryNowLabel(providersOf(lines)), async step => {
            for (const line of waiting) line.notes.replaceChildren();
            const answers = await Promise.all(waiting.map(start));
            if (signal.aborted) return;
            const shown = answers.filter(answer => !answer.message.reload), gone = answers.find(answer => answer.message.reload);
            waiting = shown.filter(answer => answer.again);
            if (shown.length) {
                const first = showAnswers(shown);
                step.say(spokenAnswers(shown));
                if (waiting.length) step.again(retryNowLabel(providersOf(waiting)));
                else step.finish(first);
            }
            const ended = await Promise.all(answers.filter(answer => answer.started)
                .map(answer => poll(() => watch(answer.started.operationId), operation => !['Queued', 'Running'].includes(operation.state))));
            if (signal.aborted || (!gone && !ended.some(Boolean))) return;
            await refreshRow(entryId);
            if (!signal.aborted) step.say(ended.some(Boolean) ? historyUpdated : gone.message.spoken);
        });
    };
    // One undo request takes one operation's writes, and only so many: lines from a later retry, or past the limit, go in
    // another. A line's own writes stay together (the server offers none past the limit).
    const undoRequests = lines => {
        const requests = [];
        for (const line of lines) {
            const room = requests.find(each => each.operationId === line.operationId && each.size + line.targets.length <= undoLimit);
            if (room) { room.lines.push(line); room.size += line.targets.length; }
            else requests.push({ operationId: line.operationId, size: line.targets.length, lines: [line] });
        }
        return requests;
    };
    // Sends one request; resolves to each line's answer, for undoMessage. again: nothing was undone, and it can be tried again.
    const sendUndo = async request => {
        let started;
        try {
            started = await undo(request.operationId, request.lines.flatMap(({ provider, targets }) => targets.map(targetId => ({ provider, targetId }))));
        } catch (error) {
            const refused = (await refusalOf(error))?.reason;
            return request.lines.map(line => ({ line, again: !refused, answer: { refused: refused ?? 'failed' } }));
        }
        const outcome = await poll(() => undoResult(started.operationId), answer => answer.finished);
        return request.lines.map(line => {
            const restored = started.restored?.find(each => each.provider === line.provider);
            // Left out of what is restored: the tracker was unlinked since, and the others went ahead without it.
            if (!restored) return { line, answer: { refused: 'not-linked' } };
            // Still running when History stopped waiting (it queues behind the user's other updates): it may yet take
            // effect. Once finished, a target the undo never answered for could not be undone, as in the toast.
            const results = line.targets.map(targetId => !outcome?.finished ? 'Unconfirmed'
                : outcome.results?.find(each => each.provider === line.provider && each.entryId === targetId)?.result ?? 'Refused');
            return { line, restored, answer: { results } };
        });
    };
    // Undo (Phase 8 D10): the toast's undo of these lines of one entry, together, with each result under its line. No
    // reload, which would offer Undo again on the same lines. lines: [{ provider, key, operationId, targets }]. Resolves to
    // { left, first }: the lines that can be tried again and the first result shown, or null once the page went away.
    const undoLines = async (lines, entryId, isMovie) => {
        for (const { key } of lines) { undoing.add(key); undoNotes.get(key)?.replaceChildren(); }
        spoken.textContent = undoingSpoken(providersOf(lines));
        const answers = (await Promise.all(undoRequests(lines).map(sendUndo))).flat();
        if (signal.aborted) return null;
        const messageOf = ({ line, restored, answer }, brief) => undoMessage(answer, line.provider, { restored, isMovie, brief });
        const saved = answers.filter(({ answer }) => answer.results?.every(result => result === 'Saved')), last = saved.at(-1);
        const said = watchedLines.get(entryId);
        if (last && said) {
            undone.set(said.key, said.message);
            undoNotes.get(said.key)?.replaceChildren(noteFor(said.message));
        }
        if (last) watchedLines.set(entryId, { key: last.line.key, message: messageOf(last, true) });
        const shown = answers.map(each => ({ provider: each.line.provider, notes: undoNotes.get(each.line.key),
            message: messageOf(each, saved.includes(each) && each !== last) }));
        answers.forEach(({ line, again }, index) => {
            undoing.delete(line.key);
            if (!again) undone.set(line.key, shown[index].message);
        });
        const first = showAnswers(shown);
        spoken.textContent = spokenAnswers(shown);
        return { left: answers.filter(each => each.again).map(each => each.line), first };
    };
    // One tracker to undo: the icon does it.
    const undoAction = ([line], entryId, isMovie) => iconAction('undo', undoLabel(line.provider), async step => {
        const result = await undoLines([line], entryId, isMovie);
        if (!result) return;
        if (result.left.length) step.again(undoLabel(line.provider));
        else step.finish(result.first);
    });
    // Several trackers: the icon opens a bubble over itself with each tracker's logo, and All. It opens while a mouse is over
    // it, or from a tap or the keyboard; one is open at a time, and Escape, focus elsewhere or a press elsewhere closes it.
    let openBubble = null;
    container.ownerDocument?.addEventListener('pointerdown', event => {
        if (openBubble && !openBubble.root.contains(event.target)) openBubble.close();
    }, { signal });
    const undoBubble = (lines, entryId, isMovie) => {
        const root = common.element('div', 'doki-undo'), bubble = common.element('div', 'doki-undo-bubble');
        const button = common.element('button', 'doki-icon-action'); button.type = 'button'; button.dataset.icon = 'undo';
        button.setAttribute('aria-label', undoChoice.icon); button.setAttribute('aria-expanded', 'false');
        bubble.setAttribute('role', 'group'); bubble.setAttribute('aria-label', undoChoice.bubble);
        const focused = () => (root.ownerDocument ?? globalThis.document)?.activeElement;
        const self = {
            root,
            open: () => {
                if (openBubble !== self) openBubble?.close();
                openBubble = self; root.dataset.open = 'true'; button.setAttribute('aria-expanded', 'true');
            },
            close: () => {
                // A hidden bubble cannot hold focus, so it goes back to the icon that opened it.
                if (bubble.contains(focused())) button.focus();
                if (openBubble === self) openBubble = null;
                delete root.dataset.open; button.setAttribute('aria-expanded', 'false');
            }
        };
        const tiles = new Map(), running = new Set();
        const all = common.element('button', 'doki-undo-all', undoChoice.all); all.type = 'button';
        // All is for two trackers or more; with one left, its logo says enough.
        const nameAll = () => {
            const left = [...tiles.keys()];
            all.hidden = left.length < 2;
            all.setAttribute('aria-label', undoAllLabel(providersOf(left)));
        };
        const run = async picked => {
            const chosen = picked.filter(line => tiles.has(line) && !running.has(line));
            if (!chosen.length) return;
            for (const line of chosen) {
                running.add(line);
                tiles.get(line).setAttribute('aria-disabled', 'true'); tiles.get(line).setAttribute('aria-busy', 'true');
            }
            button.setAttribute('aria-busy', 'true');
            const result = await undoLines(chosen, entryId, isMovie);
            if (!result) return;
            const had = focused(), inside = root.contains(had);
            for (const line of chosen) {
                running.delete(line);
                const tile = tiles.get(line);
                if (result.left.includes(line)) { tile.removeAttribute('aria-disabled'); tile.removeAttribute('aria-busy'); }
                else { tile.remove(); tiles.delete(line); }
            }
            if (!running.size) button.removeAttribute('aria-busy');
            nameAll();
            if (!tiles.size) {
                if (openBubble === self) openBubble = null;
                root.remove();
                if (inside) result.first?.focus?.();
            } else if (inside && had !== button && (all.hidden || had !== all) && ![...tiles.values()].includes(had)) {
                // The logo that had focus is gone: the next one takes it.
                [...tiles.values()][0].focus();
            }
        };
        for (const line of lines) {
            const tile = common.element('button', 'doki-undo-tile'); tile.type = 'button';
            tile.setAttribute('aria-label', undoLabel(line.provider));
            const tip = common.element('span', 'doki-undo-tip', providerName(line.provider)); tip.setAttribute('aria-hidden', 'true');
            tile.append(common.providerIcon({ key: line.provider }), tip);
            tile.addEventListener('click', () => run([line]), { signal });
            tiles.set(line, tile);
        }
        all.addEventListener('click', () => run([...tiles.keys()]), { signal });
        nameAll();
        bubble.append(...tiles.values(), all);
        root.append(button, bubble);
        // A touch reports entering too, just before its click, which would then close what it opened.
        let hovering = false;
        root.addEventListener('pointerenter', event => { if (event.pointerType !== 'touch') { hovering = true; self.open(); } }, { signal });
        root.addEventListener('pointerleave', event => { if (event.pointerType !== 'touch') { hovering = false; self.close(); } }, { signal });
        button.addEventListener('click', () => { if (hovering || !root.dataset.open) self.open(); else self.close(); }, { signal });
        root.addEventListener('keydown', event => {
            if (event.key !== 'Escape' || !root.dataset.open) return;
            event.stopPropagation(); self.close();
        }, { signal });
        root.addEventListener('focusout', event => { if (event.relatedTarget && !root.contains(event.relatedTarget)) self.close(); }, { signal });
        return root;
    };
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
