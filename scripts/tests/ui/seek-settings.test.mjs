import test from 'node:test';
import assert from 'node:assert/strict';
import * as common from '../../../jellyfin-anidoki/Web/CommonJs.js';
import { changedValues, createDraft, mergeChanges, mergePreferences, userPreferences } from '../../../jellyfin-anidoki/Web/ConfigStateJs.js';
import { createDocument } from './fake-dom.mjs';

const balanced = { protection: 'Balanced', percent: 20, recognise: true };
const follows = { protection: null, percent: null, recognise: null };

function render(t, options) {
    const prior = Object.getOwnPropertyDescriptor(globalThis, 'document');
    const document = createDocument();
    Object.defineProperty(globalThis, 'document', { configurable: true, value: document });
    t.after(() => prior ? Object.defineProperty(globalThis, 'document', prior) : delete globalThis.document);
    const changes = [];
    const [row, customRow, segments] = common.seekSettings({ defaults: balanced, onChange: value => changes.push(value), signal: new AbortController().signal, ...options });
    const select = row.querySelector('select'), percent = customRow.querySelector('input'), recognise = segments.querySelector('input');
    const fire = (node, ...types) => types.forEach(type => node.dispatchEvent(new Event(type)));
    return {
        changes, customRow, percent, recognise, select, last: () => changes.at(-1),
        options: select.children.map(option => option.textContent),
        summary: () => row.querySelectorAll('.doki-help')[1].textContent,
        note: () => segments.querySelectorAll('.doki-help')[1],
        title: row.querySelector('strong').textContent, help: row.querySelector('.doki-help').textContent,
        choose: value => { select.value = value; fire(select, 'change'); },
        type: value => { percent.value = value; fire(percent, 'input'); },
        leave: () => fire(percent, 'change'),
        toggle: on => { recognise.checked = on; fire(recognise, 'change'); }
    };
}

test('without a choice of their own a user sees the server’s defaults, marked as such', t => {
    const view = render(t, { value: follows });
    assert.deepEqual(view.options, ['Off', 'Relaxed, 40%', 'Balanced, 20% (default)', 'Strict, 10%', 'Custom']);
    assert.equal(view.select.value, 'Balanced');
    assert.equal(view.summary(), 'Skipping up to 20% in all still counts: about 5 minutes of a 24-minute episode.');
    assert.equal(view.customRow.hidden, true);
    assert.equal(view.recognise.checked, true);
    assert.equal(view.note().textContent, 'Server default: on.');
});

test('a choice is saved as the user’s own, and picking the default follows the server again', t => {
    const view = render(t, { value: follows });
    view.choose('Strict');
    assert.deepEqual(view.last(), { protection: 'Strict', percent: null, recognise: null });
    view.toggle(false);
    assert.deepEqual(view.last(), { protection: 'Strict', percent: null, recognise: false });
    view.toggle(true);
    view.choose('Balanced');
    assert.deepEqual(view.last(), follows);
});

test('Off explains itself and keeps the segment choice, which it does not use', t => {
    const view = render(t, { value: { ...follows, recognise: false }, defaults: balanced });
    view.choose('Off');
    assert.deepEqual(view.last(), { protection: 'Off', percent: null, recognise: false });
    assert.equal(view.recognise.disabled, true);
    assert.equal('unavailable' in view.recognise.dataset, true, 'unlocking the page after a save leaves it disabled');
    assert.match(view.summary(), /Only the position counts/);
    assert.equal(view.note().textContent, 'Server default: on. Not used while seek protection is off.');
    view.choose('Strict');
    assert.equal(view.recognise.disabled, false);
    assert.equal(view.recognise.checked, false);
});

test('the percentage shows for Custom only and starts at the server’s', t => {
    const view = render(t, { value: follows, defaults: { ...balanced, percent: 30 } });
    view.choose('Custom');
    assert.equal(view.customRow.hidden, false);
    assert.equal(view.percent.value, '30');
    assert.deepEqual(view.last(), { protection: 'Custom', percent: 30, recognise: null });
    view.type('0');
    assert.deepEqual(view.last(), { protection: 'Custom', percent: 0, recognise: null });
    assert.equal(view.summary(), 'Nothing that is skipped counts as watched.');
    view.type('4');
    assert.match(view.summary(), /about 1 minute of/);
    view.choose('Strict');
    assert.deepEqual(view.last(), { protection: 'Strict', percent: null, recognise: null }, 'an unsaved percentage is not kept behind another protection');
    view.choose('Custom');
    assert.equal(view.last().percent, 4, 'but returns while the page is open');
});

test('a percentage that cannot be saved is marked, never passed on, and settled on leaving the field', t => {
    const view = render(t, { value: { ...follows, protection: 'Custom', percent: 15 } });
    for (const bad of ['51', '-1', '12.5', '']) {
        view.type(bad);
        assert.equal(view.percent.getAttribute('aria-invalid'), 'true', bad);
    }
    assert.deepEqual(view.changes, []);
    view.leave();
    assert.equal(view.percent.value, '15', 'an empty field returns to the last percentage');
    for (const [typed, settled] of [['51', 50], ['-1', 0], ['12.5', 13]]) {
        view.type(typed); view.leave();
        assert.deepEqual([view.percent.value, view.last().percent, view.percent.getAttribute('aria-invalid')], [String(settled), settled, 'false']);
    }
});

test('with Custom as the default, its percentage is followed until the user types another', t => {
    const view = render(t, { value: follows, defaults: { protection: 'Custom', percent: 30, recognise: false } });
    assert.equal(view.options.at(-1), 'Custom, 30% (default)');
    assert.deepEqual([view.select.value, view.percent.value, view.customRow.hidden, view.recognise.checked], ['Custom', '30', false, false]);
    view.type('10');
    assert.deepEqual(view.last(), { protection: 'Custom', percent: 10, recognise: null });
    view.type('30');
    assert.deepEqual(view.last(), follows);
    view.type('10'); view.choose('Custom');
    assert.deepEqual([view.last(), view.percent.value], [follows, '30']);
});

test('the admin’s defaults are always explicit, and their panel names the user', t => {
    const server = render(t, { server: true, value: balanced, defaults: undefined });
    assert.equal(server.title, 'Default seek protection');
    assert.ok(!server.options.some(option => option.includes('default')));
    assert.equal(server.note().hidden, true);
    server.choose('Custom');
    assert.deepEqual(server.last(), { protection: 'Custom', percent: 20, recognise: true });
    server.toggle(false); server.choose('Balanced');
    assert.deepEqual(server.last(), { protection: 'Balanced', percent: 20, recognise: false });
    assert.match(render(t, { value: follows, userName: 'test' }).help, /^How much test can skip .* the next thing they play\.$/);
});

test('seek settings save and merge like the others, and Off, 0 and false are not "no choice"', () => {
    const chosen = { SeekProtection: 'Off', CustomSkipPercent: 0, RecogniseSegments: false };
    const pick = value => ({ SeekProtection: value.SeekProtection, CustomSkipPercent: value.CustomSkipPercent, RecogniseSegments: value.RecogniseSegments });
    assert.deepEqual(pick(userPreferences()), { SeekProtection: null, CustomSkipPercent: null, RecogniseSegments: null });
    assert.deepEqual(pick(userPreferences(chosen)), chosen);
    assert.deepEqual(pick(mergePreferences(userPreferences(), userPreferences(), { ...userPreferences(), ...chosen }).value), chosen);
    assert.deepEqual(mergePreferences(userPreferences({ SeekProtection: 'Strict' }), userPreferences(), userPreferences(chosen)).conflicts, ['SeekProtection']);

    const saved = { DefaultSeekProtection: 'Balanced', DefaultCustomSkipPercent: 20, DefaultRecogniseSegments: true, SettingsVersion: 1, UserConfig: [{ UserId: 'u', ...userPreferences(chosen) }] };
    const draft = createDraft(saved); draft.DefaultSeekProtection = 'Custom'; draft.DefaultCustomSkipPercent = 0; draft.DefaultRecogniseSegments = false;
    assert.deepEqual(changedValues(createDraft(saved), draft).map(change => change.field), ['DefaultSeekProtection', 'DefaultCustomSkipPercent', 'DefaultRecogniseSegments']);
    const { value } = mergeChanges(saved, saved, draft);
    assert.deepEqual([value.DefaultCustomSkipPercent, value.DefaultRecogniseSegments, value.SettingsVersion], [0, false, 1]);
    assert.deepEqual(pick(value.UserConfig[0]), chosen, 'the user’s own choices stay');
});
