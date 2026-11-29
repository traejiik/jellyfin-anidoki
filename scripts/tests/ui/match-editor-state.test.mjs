import test from 'node:test';
import assert from 'node:assert/strict';
import * as editor from '../../../jellyfin-anidoki/Web/MatchEditorStateJs.js';

const entry = id => ({ id, title: `Entry ${id}` });
const range = (sourceStart, sourceEnd, id, targetStart = 1) => ({ sourceStart, sourceEnd, target: entry(id), targetStart });
const saved = (ranges, exceptions = [], revision = 3) => ({ revision, mapping: { ranges, exceptions }, note: 'split by AniList' });
const fourByTwelve = () => saved([range(1, 12, 101), range(13, 24, 102), range(25, 36, 103), range(37, 48, 104)]);
const rules = state => editor.check(state.draft).map(issue => issue.rule);
const messages = state => editor.check(state.draft).map(issue => issue.message);

test('a saved match opens as a clean draft that expects its revision', () => {
    const state = editor.createEditor(fourByTwelve());
    assert.equal(editor.isDirty(state), false);
    assert.deepEqual(editor.check(state.draft), []);
    assert.deepEqual(editor.saveRequest(state), { expectedRevision: 3, ...fourByTwelve().mapping, note: 'split by AniList' });
});

test('nothing saved expects revision 0', () => {
    const state = editor.createEditor(null);
    assert.equal(editor.saveRequest(state).expectedRevision, 0);
    assert.deepEqual(state.draft.ranges, []);
});

test('a new range continues from the last one', () => {
    let state = editor.addRange(editor.createEditor(null));
    assert.equal(state.draft.ranges[0].sourceStart, '1');
    state = editor.updateRow(state, state.draft.ranges[0].key, 'sourceEnd', '12');
    state = editor.addRange(state);
    assert.deepEqual([state.draft.ranges[1].sourceStart, state.draft.ranges[1].sourceEnd, state.draft.ranges[1].targetStart], ['13', '', '1']);
});

test('adding and removing a range makes the draft dirty, and putting it back makes it clean', () => {
    const start = editor.createEditor(fourByTwelve());
    const removed = editor.removeRow(start, start.draft.ranges[3].key);
    assert.equal(removed.draft.ranges.length, 3);
    assert.equal(editor.isDirty(removed), true);
    let back = editor.addRange(removed);
    const row = back.draft.ranges[3].key;
    back = editor.updateRow(back, row, 'sourceEnd', '48');
    back = editor.updateRow(back, row, 'target', entry(104));
    assert.equal(editor.isDirty(back), false, 'same numbers and entry, so nothing to save');
});

test('typing a number the same as the saved one is not a change, and a title alone is not either', () => {
    let state = editor.createEditor(fourByTwelve());
    state = editor.updateRow(state, state.draft.ranges[0].key, 'sourceEnd', ' 12 ');
    state = editor.updateRow(state, state.draft.ranges[1].key, 'target', { id: 102, title: 'Renamed' });
    assert.equal(editor.isDirty(state), false);
    assert.equal(editor.isDirty(editor.setNote(state, 'changed')), true);
});

test('only known fields of a row can be changed', () => {
    const state = editor.createEditor(fourByTwelve());
    const row = state.draft.ranges[0].key;
    assert.equal(editor.updateRow(state, row, 'key', 'other').draft.ranges[0].key, row);
    assert.equal('bogus' in editor.updateRow(state, row, 'bogus', 1).draft.ranges[0], false);
});

test('discard returns to the saved match and clears a conflict', () => {
    let state = editor.createEditor(fourByTwelve());
    state = editor.markConflict(editor.removeRow(state, state.draft.ranges[0].key), 4);
    assert.deepEqual(state.conflict, { currentRevision: 4 });
    state = editor.discard(state);
    assert.equal(editor.isDirty(state), false);
    assert.equal(state.conflict, null);
});

test('a conflict keeps the draft until the user reloads, and a reload starts from the new revision', () => {
    let state = editor.createEditor(fourByTwelve());
    state = editor.markConflict(editor.removeRow(state, state.draft.ranges[0].key), 4);
    assert.equal(state.draft.ranges.length, 3, 'the user’s draft is not thrown away by the 409');
    const reloaded = editor.createEditor(saved([range(1, 48, 101)], [], 4));
    assert.equal(editor.saveRequest(reloaded).expectedRevision, 4);
    assert.equal(reloaded.conflict, null);
});

test('saving keeps the draft and makes it the saved match', () => {
    let state = editor.setNote(editor.createEditor(null), '  ');
    state = editor.addRange(state);
    state = editor.updateRow(state, state.draft.ranges[0].key, 'sourceEnd', '12');
    state = editor.updateRow(state, state.draft.ranges[0].key, 'target', entry(101));
    assert.equal(editor.saveRequest(state).note, null, 'a blank note is not saved');
    state = editor.markSaved(state, 1);
    assert.equal(editor.isDirty(state), false);
    assert.equal(editor.saveRequest(state).expectedRevision, 1);
});

test('replacing the draft with the automatic answer keeps the revision to expect', () => {
    const state = editor.replaceDraft(editor.createEditor(fourByTwelve()), { ranges: [range(1, 48, 101)], exceptions: [] });
    assert.equal(editor.saveRequest(state).expectedRevision, 3);
    assert.equal(state.draft.ranges.length, 1);
    assert.equal(editor.isDirty(state), true);
});

test('blank numbers and missing entries are named by row before anything else', () => {
    let state = editor.addException(editor.addRange(editor.createEditor(null)));
    state = editor.updateRow(state, state.draft.exceptions[0].key, 'kind', 'target');
    const issues = editor.check(state.draft);
    assert.deepEqual(issues.map(issue => issue.rule), ['input', 'input', 'input', 'input']);
    assert.deepEqual(issues.map(issue => issue.message), [
        'Range 1: choose an entry.', 'An exception: enter the episode.', 'An exception: choose an entry.', 'An exception: enter the entry\'s episode.'
    ]);
    assert.equal(issues[0].row, state.draft.ranges[0].key);
});

test('an ignore exception needs only its episode', () => {
    let state = editor.addException(editor.createEditor(fourByTwelve()));
    state = editor.updateRow(state, state.draft.exceptions[0].key, 'sourceEpisode', '5');
    assert.deepEqual(editor.check(state.draft), []);
    assert.deepEqual(editor.toMapping(state.draft).exceptions, [{ sourceEpisode: 5, kind: 'ignore' }]);
});

// V2

test('V2: a range must run forwards, and only the last may be open', () => {
    assert.deepEqual(messages(editor.createEditor(saved([range(12, 1, 101)]))), ['Range 1 must run forwards from episode 0 or later.']);
    assert.deepEqual(messages(editor.createEditor(saved([range(1, null, 101), range(13, 24, 102)]))), ['Range 1 is open, but only the last range can be.']);
    assert.deepEqual(rules(editor.createEditor(saved([range(1, 12, 101), range(13, null, 102)]))), []);
});

test('V2: episode numbers stop at a million, as on the server', () => {
    assert.deepEqual(rules(editor.createEditor(saved([range(1, 1_000_001, 101)]))), ['V2']);
    assert.deepEqual(rules(editor.createEditor(saved([range(1, 1_000_000, 101)]))), []);
    assert.deepEqual(rules(editor.createEditor(saved([], [{ sourceEpisode: 2_000_000, kind: 'ignore' }]))), ['V2']);
});

test('V2 is reported alone, as the server does, since the later checks rely on it', () => {
    assert.deepEqual(rules(editor.createEditor(saved([range(1, null, 101), range(1, 12, 101)]))), ['V2']);
});

// V3

test('V3: ranges may not share a source episode, in any order', () => {
    assert.deepEqual(messages(editor.createEditor(saved([range(13, 24, 102), range(1, 13, 101)]))), ['The ranges starting at episodes 1 and 13 overlap.']);
    assert.deepEqual(rules(editor.createEditor(saved([range(1, 12, 101), range(13, 24, 102)]))), []);
});

test('V3: one exception per episode', () => {
    const state = editor.createEditor(saved([range(1, 12, 101)], [{ sourceEpisode: 5, kind: 'ignore' }, { sourceEpisode: 5, kind: 'target', target: entry(900), targetEpisode: 1 }]));
    assert.deepEqual(messages(state), ['Episode 5 has more than one exception.']);
});

// V5

test('V5: two ranges sending episodes to the same entry episodes', () => {
    const state = editor.createEditor(saved([range(1, 12, 101), range(13, 24, 101)]));
    assert.deepEqual(messages(state), ['More than one episode goes to episode 1 of "Entry 101".']);
});

test('V5: the same entry, carried on further, is fine', () => {
    assert.deepEqual(rules(editor.createEditor(saved([range(1, 12, 101), range(13, 24, 101, 13)]))), []);
});

test('V5: an exception landing where a range already lands', () => {
    const state = editor.createEditor(saved([range(1, 12, 101)], [{ sourceEpisode: 13, kind: 'target', target: entry(101), targetEpisode: 5 }]));
    assert.deepEqual(messages(state), ['More than one episode goes to episode 5 of "Entry 101".']);
});

test('V5: an exception taking over the episode that would have landed there is fine', () => {
    const state = editor.createEditor(saved([range(1, 12, 101)], [{ sourceEpisode: 5, kind: 'target', target: entry(101), targetEpisode: 5 }]));
    assert.deepEqual(rules(state), []);
});

test('V5: an exception moving the colliding episode out of the way clears it, as on the server', () => {
    // Episode 13 would land on 101 ep 1 like episode 1, but an exception sends 13 elsewhere; 14 still collides with 2.
    const state = editor.createEditor(saved([range(1, 12, 101), range(13, 14, 101)], [{ sourceEpisode: 13, kind: 'ignore' }]));
    assert.deepEqual(messages(state), ['More than one episode goes to episode 2 of "Entry 101".']);
    const cleared = editor.createEditor(saved([range(1, 12, 101), range(13, 14, 101)], [{ sourceEpisode: 13, kind: 'ignore' }, { sourceEpisode: 14, kind: 'ignore' }]));
    assert.deepEqual(rules(cleared), []);
});

test('V5: two exceptions on one entry episode', () => {
    const state = editor.createEditor(saved([], [
        { sourceEpisode: 0, kind: 'target', target: entry(900), targetEpisode: 1 }, { sourceEpisode: 1, kind: 'target', target: entry(900), targetEpisode: 1 }
    ]));
    assert.deepEqual(rules(state), ['V5']);
});

test('V5: different entries never collide, and an open range is checked to its start', () => {
    assert.deepEqual(rules(editor.createEditor(saved([range(1, 12, 101), range(13, 24, 102)]))), []);
    assert.deepEqual(rules(editor.createEditor(saved([range(1, 12, 101), range(13, null, 101, 10)]))), ['V5']);
});

test('V5 stays quick on wide ranges', () => {
    const start = Date.now();
    editor.check(editor.createEditor(saved([range(0, 999_999, 101), range(1_000_000, 1_000_000, 101, 2)])).draft);
    assert.ok(Date.now() - start < 500);
});

// The source list

test('a search or filter starts from the first page, and unknown filters are ignored', () => {
    let list = editor.setPage(editor.createList(), 3, 5);
    assert.equal(list.page, 3);
    assert.equal(editor.setSearch(list, 'flcl').page, 1);
    assert.equal(editor.setFilter(list, 'corrections').page, 1);
    assert.equal(editor.setFilter(list, 'needs-everything'), list, 'an unknown filter is refused');
});

test('the page stays between the first and the last', () => {
    assert.equal(editor.setPage(editor.createList(), 0, 4).page, 1);
    assert.equal(editor.setPage(editor.createList(), 9, 4).page, 4);
    assert.equal(editor.pageCount({ total: 101, pageSize: 50 }), 3);
    assert.equal(editor.pageCount({ total: 0, pageSize: 50 }), 1);
});

test('the list path leaves out what is not set', () => {
    assert.equal(editor.listPath('AniDoki/matches', editor.createList()), 'AniDoki/matches/sources');
    const list = editor.setPage(editor.setFilter(editor.setSearch(editor.createList(), ' Steel Ball '), 'matched'), 2, 3);
    assert.equal(editor.listPath('AniDoki/matches', list), 'AniDoki/matches/sources?search=Steel+Ball&filter=matched&page=2');
});

test('source keys are encoded one segment at a time', () => {
    assert.equal(editor.routePath('AniDoki/matches', 'season:3b69:1', 'AniList', 'preview'), 'AniDoki/matches/season%3A3b69%3A1/AniList/preview');
});

test('provider states and rows read as words', () => {
    assert.equal(editor.stateLabel({ provider: 'AniList', sharedRevision: 2, corrections: 3 }), 'Shared match · 3 corrections');
    assert.equal(editor.stateLabel({ provider: 'AniList', personalRevision: 1 }), 'Your correction');
    assert.equal(editor.stateLabel({ provider: 'AniList' }), 'Automatic');
    assert.equal(editor.resolutionBadge(null), 'Automatic');
    assert.equal(editor.resolutionBadge({ revision: 4 }), 'Shared match');
});

const mapRow = (sourceEpisode, id, targetEpisode, outcome = 'mapped', entryEpisodes = 12) =>
    ({ sourceEpisode, outcome, target: id ? entry(id) : null, targetEpisode, entryEpisodes });

test('the episode map joins episodes that sync alike into runs', () => {
    const rows = [
        ...[1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12].map(n => mapRow(n, 101, n)),
        ...[13, 14, 15].map(n => mapRow(n, 102, n - 12)),
        mapRow(16, null, null, 'ignored'),
        mapRow(18, 102, 6), // the library has no episode 17
        mapRow(19, 102, 7, 'past-entry-end')
    ];
    const runs = editor.episodeRuns(rows);
    assert.deepEqual(runs.map(run => [run.from, run.to, run.outcome, run.target?.id ?? null, run.targetFrom, run.targetTo]), [
        [1, 12, 'mapped', 101, 1, 12], [13, 15, 'mapped', 102, 1, 3], [16, 16, 'ignored', null, null, null],
        [18, 18, 'mapped', 102, 6, 6], [19, 19, 'past-entry-end', 102, 7, 7]
    ]);
    assert.equal(editor.episodeRuns(rows, { each: true }).length, rows.length, 'every episode, one run each');
});

test('an entry episode that does not count up by one starts a new run', () => {
    const runs = editor.episodeRuns([mapRow(1, 101, 1), mapRow(2, 101, 5), mapRow(3, 101, 6)]);
    assert.deepEqual(runs.map(run => [run.from, run.to, run.targetFrom, run.targetTo]), [[1, 1, 1, 1], [2, 3, 5, 6]]);
});

test('a run reads as its episodes, its entry and the entry’s own numbers', () => {
    const [whole] = editor.episodeRuns([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12].map(n => mapRow(n, 101, n)));
    assert.deepEqual(editor.describeRun(whole, 'AniList'), { episodes: '1–12', entry: 'Entry 101', entryNote: 'AniList · 12 episodes',
        numbers: '1–12', tone: '' });
    const [part] = editor.episodeRuns([mapRow(13, 102, 1, 'mapped', 0), mapRow(14, 102, 2, 'mapped', 0)].map(row => ({ ...row, entryEpisodes: null })));
    assert.deepEqual(editor.describeRun(part, 'AniList'), { episodes: '13–14', entry: 'Entry 102', entryNote: 'AniList', numbers: '1–2', tone: '' });
    const [past] = editor.episodeRuns([mapRow(19, 102, 13, 'past-entry-end'), mapRow(20, 102, 14, 'past-entry-end')]);
    assert.deepEqual(editor.describeRun(past), { episodes: '19–20', entry: 'Past the entry’s last episode',
        entryNote: 'Would go to Entry 102, episodes 13–14, but sync skips them.', numbers: '—', tone: 'attention' });
    const [missing] = editor.episodeRuns([mapRow(7, null, null, 'not-in-match')]);
    assert.equal(editor.describeRun(missing).entryNote, 'Sync skips it. Create a match to choose an entry.');
    assert.equal(editor.describeRun(editor.episodeRuns([mapRow(3, null, null, 'ignored')])[0]).tone, 'muted');
});

test('an orphan reads as what was saved and when', () => {
    const orphan = { kind: 'Season', providers: [{ provider: 'AniList', sharedRevision: 2, corrections: 1 }], updatedUtc: '2026-11-07T10:00:00Z' };
    assert.match(editor.orphanSummary(orphan, name => name === 'AniList' ? 'AniList' : name), /^Season · AniList: Shared match · 1 correction · last saved /);
    assert.equal(editor.orphanSummary({ kind: 'Movie' }), 'Movie · Only history is left');
});

test('both lists offer the problem chips, and the user list only its own filters', () => {
    assert.deepEqual(editor.filters.map(filter => filter.key), ['', 'needs-match', 'needs-review', 'matched', 'corrections']);
    assert.deepEqual(editor.userFilters.map(filter => filter.key), ['', 'needs-match', 'needs-review', 'corrections']);
    const list = editor.createList();
    assert.equal(editor.setFilter(list, 'needs-match').filter, 'needs-match');
    assert.equal(editor.setFilter(list, 'matched', editor.userFilters), list, 'a user has no Saved chip');
    assert.equal(editor.setFilter({ ...list, page: 3 }, 'needs-review', editor.userFilters).page, 1);
});

test('automatic matching’s reasons read the same on both pages, with the link named for its reader', () => {
    assert.equal(editor.automaticReason('no-linked-account'), 'no user has linked this tracker');
    assert.equal(editor.automaticReason('no-linked-account', { own: true }), 'this tracker is not linked');
    assert.equal(editor.automaticReason('sequel-fetch-failed'), 'a sequel could not be read');
    assert.equal(editor.automaticReason('something-new'), 'something-new');
    assert.equal(editor.automaticReason(undefined), 'it found no entry');
});

test('a refused save says why, and a conflict carries the revision now saved', () => {
    assert.deepEqual(editor.saveFailure(409, { currentRevision: 4 }), { conflict: 4, message: 'Not saved.' });
    assert.deepEqual(editor.saveFailure(409, null), { conflict: 0, message: 'Not saved.' });
    assert.deepEqual(editor.saveFailure(422, { errors: [{ message: 'Range 1 is past the entry.' }] }), { conflict: null, message: 'Not saved. Range 1 is past the entry.' });
    assert.deepEqual(editor.saveFailure(503, null), { conflict: null, message: null });
    assert.match(editor.conflictMessage(4), /^Someone else saved this match while you were editing\./);
    assert.match(editor.conflictMessage(0, 'your correction'), /^Someone deleted your correction while you were editing\./);
});

test('a progress line names the entry, the episode and the list', () => {
    const target = { title: 'Entry 101' };
    assert.equal(editor.progressLine({ target, progress: 6, listStatus: 'Watching', listProgress: 4 }), 'Entry 101: episode 6 watched (list: Watching, 4)');
    assert.equal(editor.progressLine({ target, progress: 2 }, 'your'), 'Entry 101: episode 2 watched (not on your list)');
});

test('a user’s badge is their correction, else the shared match, else automatic', () => {
    assert.equal(editor.effectiveBadge({ personal: { revision: 2 }, shared: { revision: 5 } }), 'Your correction');
    assert.equal(editor.effectiveBadge({ shared: { revision: 5 } }), 'Shared match');
    assert.equal(editor.effectiveBadge({}), 'Automatic');
});

const listed = (sourceKey, name, season, providers = []) =>
    ({ sourceKey, kind: season == null ? 'Movie' : 'Season', title: season == null ? name : `${name} · season ${season}`, name, season, providers });

test('the list groups a series’ seasons under one heading, and gives each movie its own', () => {
    const groups = editor.groupSources([
        listed('season:aa:0', 'Adventure Time', 0), listed('season:aa:1', 'Adventure Time', 1, [{ provider: 'AniList', sharedRevision: 2 }]),
        listed('movie:bb', 'Black Panther', null), listed('season:cc:1', 'Blue Box', 1)
    ]);
    assert.deepEqual(groups.map(group => [group.key, group.title, group.items.length, group.summary]), [
        ['season:aa', 'Adventure Time', 2, '2 seasons · 1 saved'], ['movie:bb', 'Black Panther', 1, 'Movie'], ['season:cc', 'Blue Box', 1, '1 season']
    ]);
});

test('two series with the same name stay apart, since the series ID groups them', () => {
    const groups = editor.groupSources([listed('season:aa:1', 'Adventure Time', 1), listed('season:dd:1', 'Adventure Time', 1)]);
    assert.equal(groups.length, 2);
});

test('the Season column names specials and movies, and falls back to the title from an older server', () => {
    assert.equal(editor.seasonLabel(listed('season:aa:0', 'Adventure Time', 0)), 'Specials');
    assert.equal(editor.seasonLabel(listed('season:aa:3', 'Adventure Time', 3)), 'Season 3');
    assert.equal(editor.seasonLabel(listed('movie:bb', 'Black Panther', null)), 'Movie');
    assert.equal(editor.seasonLabel({ sourceKey: 'season:aa:1', kind: 'Season', title: 'Adventure Time · season 1' }), 'Adventure Time · season 1');
    assert.equal(editor.groupSources([{ sourceKey: 'season:aa:1', kind: 'Season', title: 'Adventure Time · season 1' }])[0].title, 'Adventure Time · season 1');
});

test('the Saved column lists each tracker with something saved, or says Automatic', () => {
    const name = provider => provider === 'AniList' ? 'AniList' : provider;
    assert.equal(editor.savedLabel(listed('season:aa:1', 'A', 1, [{ provider: 'AniList', sharedRevision: 2 }]), name), 'AniList: Shared match');
    assert.equal(editor.savedLabel(listed('season:aa:1', 'A', 1), name), 'Automatic');
});

test('the pager counts titles on one page, and gives the range once there are more', () => {
    assert.equal(editor.pageLabel({ total: 2, page: 1, pageSize: 25 }), '2 titles');
    assert.equal(editor.pageLabel({ total: 1, page: 1, pageSize: 25 }), '1 title');
    assert.equal(editor.pageLabel({ total: 43, page: 1, pageSize: 25 }), 'Titles 1–25 of 43');
    assert.equal(editor.pageLabel({ total: 43, page: 2, pageSize: 25 }), 'Titles 26–43 of 43');
});

test('the type filter narrows the list to series or movies, from the first page', () => {
    const list = editor.setKind({ ...editor.createList(), page: 3 }, 'movies');
    assert.deepEqual(list, { search: '', filter: '', kind: 'movies', page: 1 });
    assert.equal(editor.listPath('AniDoki/matches', list), 'AniDoki/matches/sources?kind=movies');
    assert.equal(editor.setKind(list, 'books'), list, 'an unknown type changes nothing');
    assert.equal(editor.opensGroups(list), false, 'movies have no headings, and the type alone opens no series');
    assert.equal(editor.opensGroups({ ...list, filter: 'matched' }), true);
});

test('revisions read as words: how often a correction was saved, and numbered versions only in History', () => {
    assert.deepEqual([1, 2, 5].map(editor.savedTimes), ['Saved once', 'Saved twice', 'Saved 5 times']);
    assert.equal(editor.historyHeading({ revision: 3, action: 'Save' }, true), 'Version 3 (current) · saved');
    assert.equal(editor.historyHeading({ revision: 2, action: 'Promote' }, false), 'Version 2 · promoted from a correction');
    assert.equal(editor.historyHeading({ revision: 4, action: 'Delete' }, false), 'Version 4 · deleted');
});
