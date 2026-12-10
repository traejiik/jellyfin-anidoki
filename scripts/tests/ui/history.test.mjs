import test from 'node:test';
import assert from 'node:assert/strict';
import * as common from '../../../jellyfin-anidoki/Web/CommonJs.js';
import { importConfiguration } from './load-configuration.mjs';
const { default: renderHistory, retryPollLimit } = await importConfiguration('HistoryJs.js');

class Node extends EventTarget {
    children = [];
    attributes = new Map();
    dataset = {};
    style = { values: new Map(), setProperty(name, value) { this.values.set(name, value); } };
    hidden = false;
    disabled = false;
    className = '';
    #text = '';
    constructor(tag) { super(); this.tag = tag; }
    get classList() {
        const names = () => this.className.split(' ').filter(Boolean);
        return { add: name => { this.className = [...names(), name].join(' '); }, remove: name => { this.className = names().filter(each => each !== name).join(' '); }, contains: name => names().includes(name) };
    }
    get textContent() { return this.#text + this.children.map(child => typeof child === 'string' ? child : child.textContent).join(''); }
    set textContent(value) { this.#text = String(value); this.children = []; }
    append(...children) { for (const child of children) if (child instanceof Node) child.parent = this; this.children.push(...children); }
    replaceChildren(...children) { for (const child of children) if (child instanceof Node) child.parent = this; this.#text = ''; this.children = children; }
    remove() { if (this.parent) this.parent.children = this.parent.children.filter(child => child !== this); this.parent = null; }
    replaceWith(node) { if (!this.parent) return; node.parent = this.parent; this.parent.children = this.parent.children.map(child => child === this ? node : child); this.parent = null; }
    setAttribute(name, value) { this.attributes.set(name, String(value)); }
    getAttribute(name) { return this.attributes.get(name) ?? null; }
    removeAttribute(name) { this.attributes.delete(name); }
    click() { if (!this.disabled) this.dispatchEvent(new Event('click')); }
    static focused = null;
    focus() { Node.focused = this; }
    *all() { for (const child of this.children) if (child instanceof Node) { yield child; yield* child.all(); } }
    find(predicate) { for (const node of this.all()) if (predicate(node)) return node; return null; }
    findAll(predicate) { return [...this.all()].filter(predicate); }
    byClass(name) { return this.find(node => node.className.split(' ').includes(name)); }
    button(label) { return this.find(node => node.tag === 'button' && node.textContent === label); }
    byLabel(label) { return this.find(node => node.getAttribute?.('aria-label') === label); }
}

function setup(t) {
    Object.defineProperty(globalThis, 'document', { configurable: true, value: { createElement: tag => new Node(tag), createElementNS: (_, tag) => new Node(tag), get activeElement() { return Node.focused; } } });
    t.after(() => { delete globalThis.document; });
}

const settle = () => new Promise(resolve => setImmediate(resolve));
const entry = (episode, results = [{ provider: 'AniList', result: 'Updated' }]) =>
    ({ operationId: `op${episode}`, trigger: 'Playback', whenUtc: new Date().toISOString(), title: 'Frieren', episode, results });
const rows = container => container.byClass('doki-update-table').find(node => node.tag === 'tbody').children;

function render(load, options = {}) {
    const container = new Node('div');
    renderHistory(container, { load, ...options }, common, new AbortController().signal);
    return container;
}

test('while loading, three quiet rows hold the table, and screen readers hear it is loading', t => {
    setup(t);
    const container = render(() => new Promise(() => {}));
    assert.equal(rows(container).length, 3);
    assert.equal(container.byClass('doki-update-table').getAttribute('aria-busy'), 'true');
    assert.equal(container.byClass('doki-sr-only').textContent, 'Loading your history…');
    assert.equal(container.byClass('doki-update-table').find(node => node.tag === 'thead').textContent, 'EpisodeTriggerWhenResult', 'the header stays');
});

test('loaded rows show the episode, trigger, time and result lines', async t => {
    setup(t);
    const container = render(async () => ({ entries: [entry(12), entry(11)], more: false }));
    await settle();
    assert.equal(rows(container).length, 2);
    assert.equal(container.byClass('doki-update-table').getAttribute('aria-busy'), null);
    const first = rows(container)[0];
    assert.equal(first.byClass('doki-update-title').title, 'Frieren', 'a truncated title keeps the full title');
    assert.equal(first.byClass('doki-update-number').textContent, 'Episode 12');
    assert.equal(first.byClass('doki-update-trigger').textContent, 'Playback');
    assert.equal(first.byClass('doki-update-meta').textContent, 'Just now · Playback');
    assert.deepEqual(first.findAll(node => node.className === 'doki-update-line').map(line => [line.textContent, line.dataset.tone]), [['AniList updated', 'success']]);
    assert.equal(container.byClass('doki-pager').hidden, true, 'one page needs no pager');
});

test('pages of 10: Next replaces the rows with the next page, Previous goes back', async t => {
    setup(t);
    const calls = [];
    const container = render(async (offset, limit) => {
        calls.push([offset, limit]);
        return offset === 0 ? { entries: Array.from({ length: 10 }, (_, i) => entry(20 - i)), more: true, total: 11 } : { entries: [entry(10)], more: false, total: 11 };
    });
    await settle();
    const pager = container.byClass('doki-pager');
    assert.equal(pager.hidden, false);
    assert.equal(container.byLabel('Previous page').disabled, true);
    assert.equal(container.byClass('doki-pager-range').textContent, '1–10 of 11');
    container.byLabel('Next page').click(); await settle();
    assert.deepEqual(calls, [[0, 10], [10, 10]]);
    assert.equal(rows(container).length, 1, 'the page replaces the rows');
    assert.equal(container.byClass('doki-pager-range').textContent, '11–11 of 11');
    assert.equal(container.byLabel('Next page').disabled, true, 'nothing after this page');
    assert.equal(container.byClass('doki-sr-only').textContent, '11–11 of 11', 'screen readers hear the new page');
    container.byLabel('Previous page').click(); await settle();
    assert.deepEqual(calls.at(-1), [0, 10]);
    assert.equal(rows(container).length, 10);
});

test('the admin’s table adds a User column and names the user in the stacked line', async t => {
    setup(t);
    const container = render(async () => ({ entries: [{ ...entry(4), userId: 'u1' }], more: false }), { own: false, userName: id => id === 'u1' ? 'pr12-viewer' : '' });
    await settle();
    assert.equal(container.byClass('doki-update-table').find(node => node.tag === 'thead').textContent, 'EpisodeUserTriggerWhenResult');
    const first = rows(container)[0];
    assert.equal(first.byClass('doki-update-user').textContent, 'pr12-viewer');
    assert.equal(first.byClass('doki-update-meta').textContent, 'Just now · pr12-viewer · Playback');
});

test('the admin’s empty table speaks about users, across all five columns', async t => {
    setup(t);
    const container = render(async () => ({ entries: [], more: false }), { own: false, userName: () => '' });
    await settle();
    const message = container.byClass('doki-update-message');
    assert.equal(message.colSpan, 5);
    assert.match(message.textContent, /after a user watches an episode/);
});

test('an update that changed nothing reads No change needed', async t => {
    setup(t);
    const container = render(async () => ({ entries: [entry(3, [])], more: false }));
    await settle();
    assert.deepEqual(rows(container)[0].findAll(node => node.className === 'doki-update-line').map(line => [line.textContent, line.dataset.tone]), [['No change needed', 'muted']]);
});

test('nothing in the last 30 days says so in one spanning row', async t => {
    setup(t);
    const container = render(async () => ({ entries: [], more: false }));
    await settle();
    const message = container.byClass('doki-update-message');
    assert.equal(message.colSpan, 4);
    assert.equal(message.textContent, 'No updates in the last 30 days. They appear here after you watch an episode or mark one watched.');
    assert.equal(container.byClass('doki-pager').hidden, true);
});

test('a failed load offers Try again, which loads again', async t => {
    setup(t);
    let attempts = 0;
    const container = render(async () => { attempts++; if (attempts === 1) throw new Response('', { status: 500 }); return { entries: [entry(1)], more: false }; });
    await settle();
    const message = container.byClass('doki-update-message');
    assert.equal(message.dataset.tone, 'error');
    assert.match(message.textContent, /^Could not load your history\. Check your connection to Jellyfin, then try again\./);
    container.button('Try again').click(); await settle();
    assert.equal(attempts, 2);
    assert.equal(rows(container).length, 1);
});

test('unavailable storage says trackers are not being updated either, in the attention tone with the icon', async t => {
    setup(t);
    const container = render(async () => { throw Response.json({ storageUnavailable: true, message: 'locked' }, { status: 503 }); });
    await settle(); await settle();
    const message = container.byClass('doki-update-message');
    assert.equal(message.dataset.tone, 'attention');
    assert.ok(message.find(node => node.tag === 'svg'), 'the icon carries it as well as the colour');
    assert.match(message.textContent, /^History is unavailable because AniDōki could not open its storage\. Trackers are not being updated either\./);
    assert.equal(container.button('Try again'), null);
});

// Retry now (Phase 8 D9)

const retrying = (episode = 5) => entry(episode, [{ provider: 'AniList', result: 'Retrying', retryId: 'r1' }]);
const refused = (reason, extra = {}) => Response.json({ reason, ...extra }, { status: 409 });
const instant = () => Promise.resolve();
const retryIcon = (container, name = 'AniList') => container.byLabel(`Retry ${name} now`);
const notesOf = container => container.byClass('doki-update-notes');
const spokenText = container => container.find(node => node.getAttribute?.('role') === 'status').textContent;
const own = (load, options) => render(load, { watch: async () => ({ state: 'Running' }), delay: instant, ...options });

test('the user’s table has a narrow Actions column, and a Retrying line an icon there named by its tooltip', async t => {
    setup(t);
    const container = own(async () => ({ entries: [retrying(), entry(4)], more: false }), { runRetry: async () => ({ operationId: 'op' }) });
    await settle();
    const heading = container.byClass('doki-update-table').find(node => node.tag === 'th' && node.className === 'doki-update-actions');
    assert.equal(heading.textContent, 'Actions', 'named for assistive technology');
    assert.equal(heading.children[0].className, 'doki-sr-only', 'but not shown, so the column stays narrow');
    const [first, second] = rows(container);
    const icon = retryIcon(container);
    assert.equal(icon.parent, first.byClass('doki-update-actions'));
    assert.equal(icon.dataset.icon, 'retry');
    const tip = icon.byClass('doki-icon-tip');
    assert.equal(tip.textContent, 'Retry AniList now');
    assert.equal(tip.getAttribute('aria-hidden'), 'true');
    assert.ok(first.classList.contains('doki-update-has-action'));
    assert.equal(second.byClass('doki-update-actions').children.length, 0, 'a row with nothing to do keeps an empty cell');
    assert.equal(second.classList.contains('doki-update-has-action'), false);
});

test('the admin’s table has no Actions column and no Retry now', async t => {
    setup(t);
    const container = render(async () => ({ entries: [{ ...retrying(), userId: 'u1' }], more: false }), { userName: () => 'test' });
    await settle();
    assert.equal(container.byClass('doki-update-actions'), null);
    assert.equal(retryIcon(container), null);
});

test('Retry now spins while sending, says Retrying now…, then reloads the page it is on when the retry finished', async t => {
    setup(t);
    const loads = [];
    let answer, states = ['Queued', 'Running', 'NoChange'];
    const container = own(async offset => { loads.push(offset); return { entries: [retrying()], more: false }; }, {
        runRetry: id => { assert.equal(id, 'r1'); return new Promise(resolve => { answer = resolve; }); },
        watch: async id => { assert.equal(id, 'op'); return { state: states.shift() }; }
    });
    await settle();
    const icon = retryIcon(container);
    icon.click(); await settle();
    assert.equal(icon.getAttribute('aria-disabled'), 'true');
    assert.equal(icon.getAttribute('aria-busy'), 'true');
    icon.click(); await settle();
    assert.equal(states.length, 3, 'a second press while sending sends nothing');
    answer({ operationId: 'op' });
    for (let i = 0; i < 8; i++) await settle();
    assert.deepEqual(loads, [0, 0]);
    assert.equal(states.length, 0, 'it watched until the operation finished');
    assert.equal(spokenText(container), 'History updated');
});

test('while the retry runs the line reads Retrying now… under it, the icon goes, and the status says so', async t => {
    setup(t);
    const container = own(async () => ({ entries: [retrying()], more: false }), { runRetry: async () => ({ operationId: 'op' }), delay: () => new Promise(() => {}) });
    await settle();
    retryIcon(container).click(); await settle(); await settle();
    assert.equal(notesOf(container).textContent, 'Retrying now…');
    assert.equal(spokenText(container), 'Retrying AniList now');
    assert.equal(retryIcon(container), null);
});

test('a refused Retry now says why under the line: already retrying, or rate limited', async t => {
    setup(t);
    for (const [response, text] of [
        [refused('running'), 'AniList is already retrying.'],
        [refused('rate-limited', { untilUtc: '2026-12-09T21:40:00Z' }), /^AniList is limiting requests\. The retry runs at .+\.$/]
    ]) {
        const container = own(async () => ({ entries: [retrying()], more: false }), { runRetry: async () => { throw response; } });
        await settle();
        retryIcon(container).click();
        for (let i = 0; i < 4; i++) await settle();
        if (typeof text === 'string') assert.equal(notesOf(container).textContent, text);
        else assert.match(notesOf(container).textContent, text);
        assert.equal(retryIcon(container), null);
    }
});

test('a retry that already ran reloads the page and says so', async t => {
    setup(t);
    const loads = [];
    const container = own(async offset => { loads.push(offset); return { entries: [retrying()], more: false }; }, { runRetry: async () => { throw refused('gone'); } });
    await settle();
    retryIcon(container).click();
    for (let i = 0; i < 6; i++) await settle();
    assert.deepEqual(loads, [0, 0]);
    assert.equal(spokenText(container), 'That retry already ran');
});

test('a failed Retry now says so under the line and can be tried again from the same icon', async t => {
    setup(t);
    let calls = 0;
    const container = own(async () => ({ entries: [retrying()], more: false }), { runRetry: async () => { calls++; throw new Response('', { status: 500 }); } });
    await settle();
    const icon = retryIcon(container), cell = icon.parent;
    icon.click();
    for (let i = 0; i < 4; i++) await settle();
    assert.equal(notesOf(container).textContent, 'Could not start the retry. Check your connection to Jellyfin, then try again.');
    assert.equal(icon.getAttribute('aria-busy'), null);
    assert.equal(icon.getAttribute('aria-disabled'), null);
    assert.equal(retryIcon(container), icon);
    assert.equal(icon.parent, cell, 'never moved, so it keeps keyboard focus');
    icon.click();
    for (let i = 0; i < 4; i++) await settle();
    assert.equal(calls, 2);
    assert.equal(notesOf(container).children.length, 1, 'a second failure replaces the first message');
});

test('Retry now stops watching after the limit and keeps Retrying now…', async t => {
    setup(t);
    let watched = 0, loads = 0;
    const container = own(async () => { loads++; return { entries: [retrying()], more: false }; }, {
        runRetry: async () => ({ operationId: 'op' }), watch: async () => { watched++; return { state: 'Running' }; }
    });
    await settle();
    retryIcon(container).click();
    for (let i = 0; i < retryPollLimit * 3 + 10; i++) await settle();
    assert.equal(watched, retryPollLimit);
    assert.equal(loads, 1, 'no reload');
    assert.equal(notesOf(container).textContent, 'Retrying now…');
});

test('when Retry now ends the action, focus moves from the icon to what the line now says', async t => {
    setup(t);
    for (const [runRetry, text] of [
        [async () => { throw refused('running'); }, 'AniList is already retrying.'],
        [async () => ({ operationId: 'op' }), 'Retrying now…']
    ]) {
        const container = own(async () => ({ entries: [retrying()], more: false }), { runRetry, delay: () => new Promise(() => {}) });
        await settle();
        Node.focused = retryIcon(container);
        retryIcon(container).click();
        for (let i = 0; i < 4; i++) await settle();
        assert.equal(Node.focused?.textContent, text);
        assert.equal(Node.focused.getAttribute('tabindex'), '-1');
    }
});

// Undo (Phase 8 D10)

const updated = (episode = 4, provider = 'AniList') => entry(episode, [{ provider, result: 'Updated', undo: { operationId: 'op1', targets: ['500'] } }]);
const undoIcon = (container, name = 'AniList') => container.byLabel(`Undo ${name} update`);
const undoing = (load, options) => own(load, { runRetry: async () => ({}), undo: async () => ({ operationId: 'edit1', restored: [{ provider: 'AniList', targetId: '500', status: 'Watching', progress: 3 }] }),
    undoResult: async () => ({ finished: true, results: [{ provider: 'AniList', entryId: '500', result: 'Saved' }] }), ...options });

test('an Updated line offers Undo in the Actions column, named by its tooltip', async t => {
    setup(t);
    const container = undoing(async () => ({ entries: [updated()], more: false }));
    await settle();
    const icon = undoIcon(container);
    assert.equal(icon.dataset.icon, 'undo');
    assert.equal(icon.parent, rows(container)[0].byClass('doki-update-actions'));
    assert.equal(icon.byClass('doki-icon-tip').textContent, 'Undo AniList update');
    assert.equal(icon.byClass('doki-icon-tip').getAttribute('aria-hidden'), 'true');
});

test('the admin’s table offers no Undo', async t => {
    setup(t);
    const container = render(async () => ({ entries: [{ ...updated(), userId: 'u1' }], more: false }), { userName: () => 'test' });
    await settle();
    assert.equal(undoIcon(container), null);
});

test('Undo sends the line’s operation and targets, then shows the result under the line without reloading', async t => {
    setup(t);
    let body, loads = 0, polls = 0;
    const container = undoing(async () => { loads++; return { entries: [updated()], more: false }; }, {
        undo: async (operationId, targets) => { body = { operationId, targets }; return { operationId: 'edit1', restored: [{ provider: 'AniList', targetId: '500', status: 'Watching', progress: 3 }] }; },
        undoResult: async id => { assert.equal(id, 'edit1'); polls++; return polls < 2 ? { finished: false, results: [] } : { finished: true, results: [{ provider: 'AniList', entryId: '500', result: 'Saved' }] }; }
    });
    await settle();
    const icon = undoIcon(container);
    Node.focused = icon;
    icon.click();
    assert.equal(icon.getAttribute('aria-busy'), 'true', 'it spins from the press until the result');
    for (let i = 0; i < 10; i++) await settle();
    assert.deepEqual(body, { operationId: 'op1', targets: [{ provider: 'AniList', targetId: '500' }] });
    assert.equal(polls, 2);
    assert.equal(notesOf(container).textContent, 'Undone · Episode 3. Jellyfin still shows it watched.');
    assert.equal(loads, 1, 'no reload, which would offer Undo again');
    assert.equal(undoIcon(container), null);
    assert.equal(Node.focused?.textContent, 'Undone · Episode 3. Jellyfin still shows it watched.');
});

test('a refused Undo says why and the icon goes', async t => {
    setup(t);
    for (const [reason, text] of [['too-old', 'Too late to undo: updates can be undone for 24 hours.'], ['not-linked', 'AniList isn’t linked any more, so this can’t be undone.']]) {
        const container = undoing(async () => ({ entries: [updated()], more: false }), { undo: async () => { throw Response.json({ reason }, { status: 409 }); } });
        await settle();
        undoIcon(container).click();
        for (let i = 0; i < 4; i++) await settle();
        assert.equal(notesOf(container).textContent, text);
        assert.equal(undoIcon(container), null);
    }
});

test('a failed Undo request keeps the same icon to try again', async t => {
    setup(t);
    let calls = 0;
    const container = undoing(async () => ({ entries: [updated()], more: false }), { undo: async () => { calls++; throw new Response('', { status: 500 }); } });
    await settle();
    const icon = undoIcon(container);
    icon.click();
    for (let i = 0; i < 4; i++) await settle();
    assert.equal(notesOf(container).textContent, "Couldn't undo. Edit progress to change it.");
    assert.equal(undoIcon(container), icon);
    assert.equal(icon.getAttribute('aria-disabled'), null);
    icon.click();
    for (let i = 0; i < 4; i++) await settle();
    assert.equal(calls, 2);
});

test('Undo and Retry now share a row, in tracker order', async t => {
    setup(t);
    const both = entry(4, [{ provider: 'AniList', result: 'Updated', undo: { operationId: 'op1', targets: ['500'] } }, { provider: 'Kitsu', result: 'Retrying', retryId: 'r1' }]);
    const container = undoing(async () => ({ entries: [both], more: false }));
    await settle();
    const cell = rows(container)[0].byClass('doki-update-actions');
    assert.deepEqual(cell.children.map(icon => icon.getAttribute('aria-label')), ['Undo AniList update', 'Retry Kitsu now']);
    assert.equal(rows(container)[0].findAll(node => node.className === 'doki-update-notes').length, 2, 'each line keeps its own messages');
});

test('the Actions column is as wide as the busiest row, so a row’s icons sit side by side', async t => {
    setup(t);
    const both = entry(4, [{ provider: 'AniList', result: 'Updated', undo: { operationId: 'op1', targets: ['500'] } }, { provider: 'Kitsu', result: 'Updated', undo: { operationId: 'op1', targets: ['181'] } }]);
    const container = undoing(async () => ({ entries: [both, entry(3)], more: false }));
    const table = () => container.byClass('doki-update-table');
    await settle();
    assert.equal(table().style.values.get('--doki-action-count'), '2');
});

test('an Undo that finishes after the user moved on leaves focus where they are', async t => {
    setup(t);
    const elsewhere = new Node('button');
    const container = undoing(async () => ({ entries: [updated()], more: false }));
    await settle();
    Node.focused = elsewhere;
    undoIcon(container).click();
    for (let i = 0; i < 10; i++) await settle();
    assert.equal(notesOf(container).textContent, 'Undone · Episode 3. Jellyfin still shows it watched.');
    assert.equal(Node.focused, elsewhere);
});

test('an Undo still running when History stops waiting says it may have taken effect, not that it failed', async t => {
    setup(t);
    let polls = 0;
    const container = undoing(async () => ({ entries: [updated()], more: false }), { undoResult: async () => { polls++; return { finished: false, results: [] }; } });
    await settle();
    undoIcon(container).click();
    for (let i = 0; i < retryPollLimit * 3 + 10; i++) await settle();
    assert.equal(polls, retryPollLimit);
    assert.equal(notesOf(container).textContent, 'Undo not confirmed. It may have taken effect.');
});

test('Retry now refreshes only its own row, so an Undo result on another row stays', async t => {
    setup(t);
    const undone = { ...updated(4), operationId: 'opA' };
    const waiting = { ...retrying(5), operationId: 'opB' };
    let loads = 0;
    const container = undoing(async () => {
        loads++;
        return { entries: [undone, loads === 1 ? waiting : { ...waiting, results: [{ provider: 'AniList', result: 'Updated', try: 2 }] }], more: false };
    }, { watch: async () => ({ state: 'Succeeded' }) });
    await settle();
    const [first] = rows(container);
    undoIcon(container).click();
    for (let i = 0; i < 10; i++) await settle();
    retryIcon(container).click();
    for (let i = 0; i < 10; i++) await settle();
    assert.equal(loads, 2);
    assert.equal(rows(container)[0], first, 'the undone row is the same row');
    assert.equal(notesOf(container).textContent, 'Undone · Episode 3. Jellyfin still shows it watched.');
    assert.equal(undoIcon(container), null, 'Undo is not offered again');
    assert.equal(rows(container)[1].byClass('doki-update-line').textContent, 'AniList updated on the 2nd try');
});

test('an Undo result survives its own row being refreshed by Retry now on another tracker', async t => {
    setup(t);
    const both = results => ({ ...entry(4, results), operationId: 'op1' });
    const undoLine = { provider: 'AniList', result: 'Updated', undo: { operationId: 'op1', targets: ['500'] } };
    let loads = 0;
    const container = undoing(async () => {
        loads++;
        return { entries: [both([undoLine, loads === 1 ? { provider: 'Kitsu', result: 'Retrying', retryId: 'r1' } : { provider: 'Kitsu', result: 'Updated', try: 2 }])], more: false };
    }, { watch: async () => ({ state: 'Succeeded' }) });
    await settle();
    undoIcon(container).click();
    for (let i = 0; i < 10; i++) await settle();
    retryIcon(container, 'Kitsu').click();
    for (let i = 0; i < 10; i++) await settle();
    assert.equal(loads, 2);
    assert.equal(undoIcon(container), null);
    assert.equal(rows(container)[0].byClass('doki-update-notes').textContent, 'Undone · Episode 3. Jellyfin still shows it watched.');
});
