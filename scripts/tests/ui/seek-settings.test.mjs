import test from 'node:test';
import assert from 'node:assert/strict';
import * as common from '../../../jellyfin-anidoki/Web/CommonJs.js';
import { changedValues, createDraft, mergeChanges, mergePreferences, userPreferences } from '../../../jellyfin-anidoki/Web/ConfigStateJs.js';
import { createDocument } from './fake-dom.mjs';

const balanced = { protection: 'Balanced', recognise: true };
const follows = { protection: null, recognise: null };

function render(t, options) {
    const prior = Object.getOwnPropertyDescriptor(globalThis, 'document');
    const document = createDocument();
    Object.defineProperty(globalThis, 'document', { configurable: true, value: document });
    t.after(() => prior ? Object.defineProperty(globalThis, 'document', prior) : delete globalThis.document);
    const changes = [];
    const [row, segments] = common.seekSettings({ defaults: balanced, onChange: value => changes.push(value), signal: new AbortController().signal, ...options });
    const select = row.querySelector('select'), recognise = segments.querySelector('input');
    return {
        changes, recognise, select, last: () => changes.at(-1),
        options: select.children.map(option => option.textContent),
        summary: () => row.querySelectorAll('.doki-help')[1].textContent,
        recogniseHelp: () => segments.querySelector('.doki-help').textContent,
        title: row.querySelector('strong').textContent, help: row.querySelector('.doki-help').textContent,
        choose: value => { select.value = value; select.dispatchEvent(new Event('change')); },
        toggle: on => { recognise.checked = on; recognise.dispatchEvent(new Event('change')); }
    };
}

test('without a choice of their own a user sees the server’s defaults, marked as such', t => {
    const view = render(t, { value: follows });
    assert.deepEqual(view.options, ['Off', 'Relaxed • 40%', 'Balanced • 20% (Default)', 'Strict • 10%']);
    assert.equal(view.select.value, 'Balanced');
    assert.equal(view.summary(), 'Skipping up to 20% in all still counts: about 5 minutes of a 24-minute episode.');
    assert.equal(view.recognise.checked, true);
    const other = render(t, { value: follows, defaults: { protection: 'Off', recognise: false } });
    assert.deepEqual([other.options[0], other.select.value, other.recognise.checked], ['Off (Default)', 'Off', false]);
});

test('a choice is saved as the user’s own, and picking the default follows the server again', t => {
    const view = render(t, { value: follows });
    view.choose('Strict');
    assert.deepEqual(view.last(), { protection: 'Strict', recognise: null });
    assert.match(view.summary(), /up to 10% .* about 2 minutes/);
    view.toggle(false);
    assert.deepEqual(view.last(), { protection: 'Strict', recognise: false });
    view.toggle(true);
    view.choose('Balanced');
    assert.deepEqual(view.last(), follows);
});

test('Off explains itself and keeps the segment choice, which it does not use', t => {
    const view = render(t, { value: { ...follows, recognise: false } });
    view.choose('Off');
    assert.deepEqual(view.last(), { protection: 'Off', recognise: false });
    assert.equal(view.recognise.disabled, true);
    assert.equal('unavailable' in view.recognise.dataset, true, 'unlocking the page after a save leaves it disabled');
    assert.match(view.summary(), /Only the position counts/);
    assert.equal(view.recogniseHelp(), 'Not used while seek protection is off.');
    view.choose('Strict');
    assert.deepEqual([view.recognise.disabled, view.recognise.checked, 'unavailable' in view.recognise.dataset], [false, false, false]);
    assert.match(view.recogniseHelp(), /^Openings, endings/);
});

test('the admin’s defaults are always explicit, and their panel names the user', t => {
    const server = render(t, { server: true, value: balanced, defaults: undefined });
    assert.equal(server.title, 'Default seek protection');
    assert.ok(!server.options.some(option => option.includes('Default')));
    server.toggle(false); server.choose('Strict'); server.choose('Balanced');
    assert.deepEqual(server.last(), { protection: 'Balanced', recognise: false });
    assert.match(render(t, { value: follows, userName: 'test' }).help, /^How much test can skip .* the next thing they play\.$/);
});

test('seek settings save and merge like the others, and Off and false are not "no choice"', () => {
    const chosen = { SeekProtection: 'Off', RecogniseSegments: false };
    const pick = value => ({ SeekProtection: value.SeekProtection, RecogniseSegments: value.RecogniseSegments });
    assert.deepEqual(pick(userPreferences()), { SeekProtection: null, RecogniseSegments: null });
    assert.deepEqual(pick(userPreferences(chosen)), chosen);
    assert.deepEqual(pick(mergePreferences(userPreferences(), userPreferences(), { ...userPreferences(), ...chosen }).value), chosen);
    assert.deepEqual(mergePreferences(userPreferences({ SeekProtection: 'Strict' }), userPreferences(), userPreferences(chosen)).conflicts, ['SeekProtection']);

    const saved = { DefaultSeekProtection: 'Balanced', DefaultRecogniseSegments: true, SettingsVersion: 1, UserConfig: [{ UserId: 'u', ...userPreferences(chosen) }] };
    const draft = createDraft(saved); draft.DefaultSeekProtection = 'Strict'; draft.DefaultRecogniseSegments = false;
    assert.deepEqual(changedValues(createDraft(saved), draft).map(change => change.field), ['DefaultSeekProtection', 'DefaultRecogniseSegments']);
    const { value } = mergeChanges(saved, saved, draft);
    assert.deepEqual([value.DefaultSeekProtection, value.DefaultRecogniseSegments, value.SettingsVersion], ['Strict', false, 1]);
    assert.deepEqual(pick(value.UserConfig[0]), chosen, 'the user’s own choices stay');
});
