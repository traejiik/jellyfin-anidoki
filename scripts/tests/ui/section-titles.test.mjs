// Phase 8 D7: the settings pages' section titles, in title case, with every anchor and section id unchanged, so links and
// the popup's dokiSection parameter still land.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const page = name => readFileSync(new URL(`../../../jellyfin-anidoki/Web/${name}`, import.meta.url), 'utf8');

/** The tab row's [label, href, section id], in order. */
const tabs = html => [...html.matchAll(/<a href="(#[a-z]+)" data-section="#([a-z-]+)">([^<]+)<\/a>/g)].map(([, href, id, label]) => [label, href, id]);

/** The text of the first h2 inside the element with this id. */
const heading = (html, id) => {
    const start = html.indexOf(`id="${id}"`);
    assert.notEqual(start, -1, `section ${id} exists`);
    const match = /<h2[^>]*>([^<]+)<\/h2>/.exec(html.slice(start));
    return match?.[1];
};

for (const [file, expected] of [
    ['ConfigPageUser.html', [
        ['Linked Trackers', '#accounts', 'doki-accounts'],
        ['Sync Behaviour', '#watch', 'doki-watch'],
        ['Notifications', '#notifications', 'doki-notifications'],
        ['Sync History', '#history', 'doki-history'],
        ['Advanced Settings', '#advanced', 'doki-advanced']
    ]],
    ['ConfigPage.html', [
        ['Server Address', '#server', 'doki-server'],
        ['Providers', '#providers', 'doki-providers'],
        ['Sync Behaviour', '#behaviour', 'doki-behaviour'],
        ['Notifications and Toasts', '#messages', 'doki-messages'],
        ['User Management', '#users', 'doki-users'],
        ['Sync History', '#history', 'doki-history'],
        ['Advanced Settings', '#advanced', 'doki-advanced']
    ]]
]) {
    test(`${file}: each tab has its new title and its old anchor, and its section's heading matches`, () => {
        const html = page(file);
        assert.deepEqual(tabs(html), expected);
        for (const [label, , id] of expected) assert.equal(heading(html, id), label, `${id}'s heading`);
    });
}
