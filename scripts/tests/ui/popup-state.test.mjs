import test from 'node:test';
import assert from 'node:assert/strict';
import { importConfiguration } from './load-configuration.mjs';

const state = await importConfiguration('PopupStateJs.js');
const { toDisplay, toRaw, scoreScale, sameScale, scoreText, statusLabel, sharedStatusLabel, buildRows, defaultRow, rowTargets,
    editableTargets, pillSummary, allSummary, airedLabel, seriesStatusLabel, entryUrl } = state;

// Fixtures shaped like SeriesViewContract (Progress/ProgressContracts.cs).
const entry = (id, extra = {}) => ({ id, alternativeId: null, title: `Entry ${id}`, totalEpisodes: 12, firstEpisode: 1, lastEpisode: 12,
    status: 'Watching', progress: 3, score: null, rewatching: false, jellyfinProgress: 3, ...extra });
const seasonTracker = (provider, entries, extra = {}) => ({ provider, origin: 'Automatic', unresolved: null, error: null, entries, ...extra });
const season = (number, trackers, extra = {}) => ({ sourceKey: `series:s${number}`, season: number, episodes: [1, 2, 3], watched: [1, 2, 3],
    lastPlayedUtc: null, trackers, ...extra });
const account = (provider, scoreFormat = 'Point10Decimal') => ({ provider, supportsScore: scoreFormat !== null, scoreFormat });
const view = (seasons, accounts = [account('AniList')], extra = {}) => ({ id: 'series', name: 'Long Show', isMovie: false, year: 1998,
    endYear: 1999, communityRating: 8.4, officialRating: 'TV-14', status: 'Ended', overview: null, premiereDate: null, images: [],
    episodeCount: 26, defaultSeason: null, matchesLinkAvailable: true, trackers: accounts, seasons, ...extra });

test('score conversions match ScoreScale', () => {
    const table = [[85, 'Point10Decimal', 8.5], [85, 'Point10Half', 8.5], [83, 'Point10Half', 8.5], [5, 'Point10Half', 1], [85, 'Point10', 9],
        [85, 'Point5', 4], [35, 'Point3', 1], [36, 'Point3', 2], [61, 'Point3', 3], [85, 'Point100', 85]];
    for (const [raw, format, display] of table)
        assert.equal(toDisplay(raw, format), display, `${raw} as ${format}`);
    assert.equal(toDisplay(null, 'Point10'), null);
    assert.equal(toRaw(4, 'Point5'), 80);
    assert.equal(toRaw(2, 'Point3'), 60);
    assert.equal(toRaw(8.5, 'Point10Half'), 85);
    assert.equal(toRaw(7.3, 'Point10Decimal'), 73);
    assert.equal(toRaw(0.5, 'Point10Half'), null);
    assert.equal(toRaw(7.25, 'Point10Decimal'), null);
    assert.equal(toRaw(11, 'Point10'), null);
    assert.deepEqual(scoreScale('Point10Half'), { max: 10, step: 0.5, min: 1 });
    assert.deepEqual(scoreScale('Point100'), { max: 100, step: 1, min: 1 });
    assert.equal(sameScale('Point10Decimal', 'Point10Half'), true);
    assert.equal(sameScale('Point10', 'Point5'), false);
});

test('score text', () => {
    assert.equal(scoreText(85, 'Point10Decimal'), '8.5/10');
    assert.equal(scoreText(70, 'Point10Decimal'), '7/10');
    assert.equal(scoreText(null, 'Point10'), 'no rating');
    assert.equal(scoreText(85, 'Point3'), 'Liked');
    assert.equal(scoreText(80, 'Point5'), '4/5');
    assert.equal(scoreText(85, 'Point100'), '85/100');
});

test('status labels follow each tracker', () => {
    assert.equal(statusLabel('OnHold', 'AniList'), 'Paused');
    assert.equal(statusLabel('OnHold', 'Kitsu'), 'On hold');
    assert.equal(statusLabel('PlanToWatch', 'Kitsu'), 'Plan to watch');
    assert.equal(sharedStatusLabel('OnHold', ['AniList', 'Kitsu']), 'Paused or on hold');
    assert.equal(sharedStatusLabel('OnHold', ['AniList']), 'Paused');
    assert.equal(sharedStatusLabel('Watching', ['AniList', 'Kitsu']), 'Watching');
    assert.equal(statusLabel(null, 'Mal'), 'Not on your list');
});

test('one row per season, none split', () => {
    const rows = buildRows(view([season(1, [seasonTracker('AniList', [entry(1)])]), season(2, [seasonTracker('AniList', [entry(2)])])]));
    assert.deepEqual(rows.map(row => [row.label, row.split, row.season]), [['Season 1', false, 1], ['Season 2', false, 2]]);
    assert.equal(rows[0].key, 'series:s1:1');
});

const splitView = () => view([season(3, [
    seasonTracker('AniList', [entry(1, { title: 'Attack on Titan Season 3', lastEpisode: 12 }),
        entry(2, { title: 'Attack on Titan Season 3 Part 2', firstEpisode: 13, lastEpisode: 22, totalEpisodes: 10 })]),
    seasonTracker('Kitsu', [entry(9, { title: 'Attack on Titan Season 3', lastEpisode: 22, totalEpisodes: 22 })])
])], [account('AniList'), account('Kitsu', 'Point10Half')]);

test('rows follow the tracker that splits a season', () => {
    const data = splitView(), rows = buildRows(data);
    assert.deepEqual(rows.map(row => [row.label, row.split, row.group]), [['Ep 1–12', true, 'Season 3'], ['Ep 13–22', true, 'Season 3']]);
    assert.equal(rows[1].heading, 'Season 3, episodes 13–22: Attack on Titan Season 3 Part 2');
    const targets = rowTargets(data, rows[1]);
    assert.deepEqual(targets.map(target => [target.provider, target.entry.id, target.state]), [['AniList', 2, 'ok'], ['Kitsu', 9, 'ok']]);
});

// JoJo season 6 on AniList: 1st STAGE is episode 1, 2nd–3rd STAGE is episode 2 onward; the library has only 9–11.
const stagesView = () => view([season(6, [
    seasonTracker('AniList', [entry(1, { title: '1st STAGE', firstEpisode: 1, lastEpisode: 1, totalEpisodes: 1 }),
        entry(2, { title: '2nd - 3rd STAGE', firstEpisode: 2, lastEpisode: null, totalEpisodes: 0 })]),
    seasonTracker('Mal', [entry(3, { title: 'Steel Ball Run', firstEpisode: 1, lastEpisode: null, totalEpisodes: 0 })])
], { episodes: [9, 10, 11], watched: [9] })], [account('AniList'), account('Mal', 'Point10')], { defaultSeason: 'series:s6' });

test('an entry the library has no episodes of keeps its row, and an open range reads as onward', () => {
    const data = stagesView(), rows = buildRows(data);
    assert.deepEqual(rows.map(row => [row.label, row.firstEpisode, row.lastEpisode]), [['Ep 1', 1, 1], ['Ep 2+', 2, null]]);
    assert.equal(rows[1].heading, 'Season 6, episodes 2 onward: 2nd - 3rd STAGE');
    assert.deepEqual(rowTargets(data, rows[1]).map(target => [target.provider, target.entry.id]), [['AniList', 2], ['Mal', 3]],
        'episode 9 is in 2nd - 3rd STAGE, not 1st STAGE');
});

test('a split season opens on the row of the next library episode to watch', () => {
    const data = stagesView();
    assert.equal(defaultRow(data, buildRows(data)).label, 'Ep 2+');
});

test('an entry with no span covers no episode', () => {
    const data = view([season(1, [seasonTracker('AniList', [entry(1, { firstEpisode: null, lastEpisode: null }), entry(2, { firstEpisode: 1, lastEpisode: 12 })])])]);
    assert.equal(rowTargets(data, { sourceKey: 'series:s1', firstEpisode: 5 })[0].entry.id, 2);
});

test('a movie has one row and no seasons box', () => {
    const movie = view([season(null, [seasonTracker('AniList', [entry(5, { totalEpisodes: 1, firstEpisode: null, lastEpisode: null })])],
        { sourceKey: 'movie:m', episodes: [1] })], undefined, { isMovie: true });
    const rows = buildRows(movie);
    assert.equal(rows.length, 1);
    assert.equal(rows[0].label, 'Movie');
    assert.equal(rows[0].split, false);
});

test('default row is the opened season', () => {
    const data = view([season(1, [seasonTracker('AniList', [entry(1)])]), season(2, [seasonTracker('AniList', [entry(2)])])]);
    data.defaultSeason = 'series:s2';
    assert.equal(defaultRow(data, buildRows(data)).season, 2);
    data.defaultSeason = 'series:unknown';
    assert.equal(defaultRow(data, buildRows(data)).season, 1);
});

test('failed and unmatched trackers are not targets', () => {
    const data = view([season(1, [seasonTracker('AniList', [], { error: 'Transient' }), seasonTracker('Kitsu', [], { unresolved: 'No match' }),
        seasonTracker('Mal', [entry(4)])])], [account('AniList'), account('Kitsu'), account('Mal', 'Point10')]);
    const targets = rowTargets(data, buildRows(data)[0]);
    assert.deepEqual(targets.map(target => [target.provider, target.state]), [['AniList', 'error'], ['Kitsu', 'unmatched'], ['Mal', 'ok']]);
    assert.equal(targets[0].error, 'Transient');
    assert.deepEqual(editableTargets(targets).map(target => target.provider), ['Mal']);
    assert.equal(pillSummary(targets[0]).status, "Couldn't read AniList");
    assert.equal(pillSummary(targets[1]).status, 'No match for this season');
});

const target = (provider, extra = {}, format = 'Point10Decimal') => ({ provider, account: account(provider, format), entry: entry(1, extra), state: 'ok', error: null });

test('closed pill text', () => {
    assert.deepEqual(pillSummary(target('AniList', { totalEpisodes: 26 })), { status: 'Watching', progress: 3, total: 26, text: '3/26' });
    assert.equal(pillSummary(target('AniList', { totalEpisodes: 0, progress: 5 })).text, '5/?');
    const unlisted = pillSummary(target('AniList', { status: null, progress: null, totalEpisodes: 26 }));
    assert.equal(unlisted.status, 'Not on your list');
    assert.equal(unlisted.text, '0/26');
    assert.equal(pillSummary(target('AniList', { totalEpisodes: 26 }), { status: 'Completed', progress: 26, score: null, clearScore: false }).text, '26/26');
});

test('all trackers summary', () => {
    const same = [target('AniList', { totalEpisodes: 26 }), target('Kitsu', { totalEpisodes: 26 })];
    assert.deepEqual(allSummary(same, {}), { status: 'Watching', text: '3/26' });
    const differ = [target('AniList', { totalEpisodes: 26 }), target('Kitsu', { totalEpisodes: 26, status: 'Completed', progress: 4 })];
    assert.deepEqual(allSummary(differ, {}), { status: 'Mixed', text: '3–4/26' });
});

test('aired season', () => {
    assert.equal(airedLabel('1998-04-03T00:00:00Z'), 'Spring 1998');
    assert.equal(airedLabel('2016-07-01T00:00:00Z'), 'Summer 2016');
    assert.equal(airedLabel('2026-01-10T00:00:00Z'), 'Winter 2026');
    assert.equal(airedLabel('2026-10-05T00:00:00Z'), 'Fall 2026');
    assert.equal(airedLabel(null), null);
    assert.equal(seriesStatusLabel('Continuing'), 'Airing');
    assert.equal(seriesStatusLabel('Ended'), 'Finished');
    assert.equal(seriesStatusLabel(null), null);
});

test('entry urls', () => {
    assert.equal(entryUrl('AniList', { id: 1 }), 'https://anilist.co/anime/1');
    assert.equal(entryUrl('Mal', { id: 2 }), 'https://myanimelist.net/anime/2');
    assert.equal(entryUrl('Kitsu', { id: 3 }), 'https://kitsu.app/anime/3');
    assert.equal(entryUrl('Shikimori', { id: 4 }), 'https://shikimori.io/animes/4');
    assert.equal(entryUrl('Simkl', { id: 5 }), 'https://simkl.com/anime/5');
    assert.equal(entryUrl('Annict', { id: 6 }), 'https://annict.com/works/6');
});

// --- Task 3: editor drafts, notes and the sync buttons ---
const { editorModel, setProgress, setStatus, setScore, markCompleted, isDirty, syncButtons, planSyncUp, planSyncDown, syncTone } = state;
const one = (extra = {}, format = 'Point10Decimal', provider = 'AniList') => [target(provider, extra, format)];

test('raising progress from plan to watch starts watching', () => {
    const targets = one({ status: 'PlanToWatch', progress: 0 });
    const drafts = setProgress(targets, {}, 1);
    assert.equal(drafts.AniList.status, 'Watching');
    assert.equal(drafts.AniList.progress, 1);
    assert.equal(isDirty(targets[0], drafts.AniList), true);
});

test('completed fills progress and plan to watch empties it', () => {
    const targets = one({ progress: 5 });
    assert.equal(setStatus(targets, {}, 'Completed').AniList.progress, 12);
    assert.equal(setStatus(targets, {}, 'PlanToWatch').AniList.progress, 0);
    assert.equal(markCompleted(targets, {}).AniList.status, 'Completed');
});

test('an edit back to the saved state is no longer a draft', () => {
    const targets = one({ progress: 5 });
    assert.deepEqual(setProgress(targets, setProgress(targets, {}, 6), 5), {});
});

test('progress is clamped to the total', () => {
    const targets = one();
    assert.equal(setProgress(targets, {}, 15).AniList.progress, 12);
    assert.equal(setProgress(targets, {}, -1).AniList.progress, 0);
});

test('unknown totals accept any progress', () => {
    const targets = one({ totalEpisodes: 0, progress: 5 });
    const drafts = setProgress(targets, {}, 40);
    assert.equal(drafts.AniList.progress, 40);
    const model = editorModel(targets, drafts, { all: false });
    assert.equal(model.suggestComplete, false);
    assert.equal(model.fields.progress.max, null);
    assert.equal(setStatus(targets, drafts, 'Completed').AniList.progress, 40);
});

test('an unlisted entry becomes watching when progress rises', () => {
    const targets = one({ status: null, progress: null });
    assert.equal(setProgress(targets, {}, 2).AniList.status, 'Watching');
    const rated = setScore(targets, {}, 7);
    assert.equal(rated.AniList.status, 'PlanToWatch');
    assert.equal(rated.AniList.score, 70);
    const plan = planSyncUp(targets, rated, { isMovie: false, itemId: 'series' });
    assert.equal(plan.edit.edits[0].shown.status, null);
    assert.equal(plan.edit.edits[0].status, 'PlanToWatch');
});

test('clicking the current star clears the rating', () => {
    const stars = one({ score: 80 }, 'Point5');
    assert.deepEqual(pick(setScore(stars, {}, 4, { toggle: true }).AniList), { score: null, clearScore: true });
    const ten = one({ score: 70 }, 'Point10');
    assert.deepEqual(pick(setScore(ten, {}, 8).AniList), { score: 80, clearScore: false });
    assert.equal(setScore(ten, {}, 7).AniList, undefined, 'typing the saved value is no change');
    assert.deepEqual(pick(setScore(ten, {}, null).AniList), { score: null, clearScore: true });
});
const pick = draft => ({ score: draft.score, clearScore: draft.clearScore });

test('mark completed appears at the last episode', () => {
    const targets = one({ progress: 11 });
    assert.equal(editorModel(targets, setProgress(targets, {}, 12), { all: false }).suggestComplete, true);
    assert.equal(editorModel(targets, setStatus(targets, {}, 'Completed'), { all: false }).suggestComplete, false);
});

test('lowering is allowed with a warning', () => {
    const targets = [target('AniList', { progress: 8 }), target('Kitsu', { progress: 8 }, 'Point10Half')];
    assert.equal(editorModel(targets.slice(0, 1), setProgress(targets.slice(0, 1), {}, 5), { all: false }).lowerNote, 'Lowers AniList from 8 to 5');
    assert.equal(editorModel(targets, setProgress(targets, {}, 5), { all: true }).lowerNote, 'Lowers AniList from 8 to 5. Lowers Kitsu from 8 to 5');
});

const pair = (aniList = {}, kitsu = {}, kitsuFormat = 'Point10Half') => [target('AniList', aniList), target('Kitsu', kitsu, kitsuFormat)];

test('mixed note names one differing field', () => {
    assert.equal(editorModel(pair({}, { status: 'Completed' }), {}, { all: true }).mixedNote,
        'The trackers differ in status: AniList - Watching, Kitsu - Completed');
    assert.equal(editorModel(pair({ progress: 5 }, { progress: 8 }), {}, { all: true }).mixedNote,
        'The trackers differ in Episode Progress: AniList - 5 of 12, Kitsu - 8 of 12');
    assert.equal(editorModel(pair({ score: 70 }, { score: 80 }), {}, { all: true }).mixedNote,
        'The trackers differ in rating: AniList - 7/10, Kitsu - 8/10');
    assert.equal(editorModel(pair(), {}, { all: true }).mixedNote, '');
});

test('mixed note lists several fields', () => {
    assert.equal(editorModel(pair({ score: 70 }, { status: 'Completed', progress: 8, score: 80 }), {}, { all: true }).mixedNote,
        'The trackers differ in status, Episode Progress and rating');
});

test('all trackers hides rating when scales differ', () => {
    const model = editorModel(pair({ score: 70 }, { score: 80 }, 'Point5'), {}, { all: true });
    assert.equal(model.fields.rating, null);
    assert.equal(model.mixedNote, '');
});

test('all trackers rating uses the coarsest step', () => {
    const rating = editorModel(pair({ score: 70 }, { score: 80 }), {}, { all: true }).fields.rating;
    assert.deepEqual({ kind: rating.kind, step: rating.step, min: rating.min, max: rating.max, value: rating.value },
        { kind: 'number', step: 0.5, min: 1, max: 10, value: 'Mixed' });
    assert.equal(editorModel(one({}, 'Point5'), {}, { all: false }).fields.rating.kind, 'stars');
    assert.equal(editorModel(one({}, 'Point3'), {}, { all: false }).fields.rating.kind, 'faces');
    assert.equal(editorModel(one({}, null, 'Annict'), {}, { all: false }).fields.rating, null);
});

test('all trackers hides progress when totals differ', () => {
    const model = editorModel(pair({ totalEpisodes: 10 }, { totalEpisodes: 22 }), {}, { all: true });
    assert.equal(model.fields.progress, null);
    assert.equal(model.fields.status.value, 'Watching');
});

test('mixed status edits set every tracker', () => {
    const targets = pair({}, { status: 'Completed' });
    const model = editorModel(targets, {}, { all: true });
    assert.equal(model.fields.status.value, 'Mixed');
    assert.deepEqual(model.statuses[0], ['Mixed', 'Mixed']);
    assert.ok(model.statuses.some(([value, label]) => value === 'OnHold' && label === 'Paused or on hold'));
    const drafts = setStatus(targets, {}, 'Dropped');
    assert.deepEqual([drafts.AniList.status, drafts.Kitsu.status], ['Dropped', 'Dropped']);
    assert.deepEqual(setStatus(targets, {}, 'Mixed'), {});
});

test('Rewatching is the status and the ordinary fields work in the individual panel', () => {
    const targets = one({ status: 'Completed', rewatching: true, rewatchCount: 0 });
    const model = editorModel(targets, {}, { all: false });
    assert.equal(model.fields.status.value, 'Rewatching');
    assert.equal(model.fields.rewatchCount, 0);
    assert.equal(pillSummary(targets[0]).status, 'Rewatching');
    const changed = setProgress(targets, {}, 5);
    assert.equal(planSyncUp(targets, changed, { itemId: 'series' }).edit.edits[0].rewatch, 'continue');
    assert.deepEqual(setProgress(targets, changed, 3), {});
    assert.deepEqual(setProgress(targets, {}, 5, { all: true }), {});
    assert.equal(editorModel(targets, {}, { all: true }).readOnly, true);
    assert.equal(setScore(targets, {}, 8).AniList.score, 80);
});

test('status changes send the right rewatch action across the three trackers', () => {
    for (const provider of ['AniList', 'Kitsu', 'Mal']) {
        for (const [status, active, expected, episode] of [['Rewatching', false, 'start', 0], ['Completed', true, 'finish', 12], ['OnHold', true, 'stop', 5]]) {
            const targets = one({ status: 'Completed', rewatching: active, progress: active ? 5 : 12, alternativeId: 'target-slug' }, 'Point10Decimal', provider);
            const draft = setStatus(targets, {}, status);
            const plan = planSyncUp(targets, draft, { isMovie: true, itemId: 'movie' });
            assert.deepEqual(plan.syncs, []);
            const [request] = plan.edit.edits;
            assert.equal(request.alternativeId, 'target-slug');
            assert.equal(request.rewatch, expected);
            assert.equal(request.progress, episode);
            assert.deepEqual(planSyncUp(targets, draft, { all: true, itemId: 'series' }), { edit: null, syncs: [] });
        }
    }
});

test('the last episode stages completion with an editable count and keeps other edits', () => {
    const targets = one({ status: 'Completed', rewatching: true, rewatchCount: 3 });
    const rating = setScore(targets, {}, 8);
    const complete = setProgress(targets, rating, 12);
    const model = editorModel(targets, complete, { all: false });
    assert.equal(model.fields.status.value, 'Completed');
    assert.equal(model.fields.rewatchCount, 4);
    const backedDown = editorModel(targets, setProgress(targets, complete, 11), { all: false });
    assert.equal(backedDown.fields.status.value, 'Rewatching');
    assert.equal(backedDown.fields.rewatchCount, 3);
    const adjusted = state.setRewatchCount(targets[0], complete, 2);
    const [request] = planSyncUp(targets, adjusted, { itemId: 'series' }).edit.edits;
    assert.equal(request.rewatchCount, 2);
    assert.equal(request.score, 80);
    assert.ok(editorModel(one({ status: 'Completed', rewatchCount: 0 }, 'Point10', 'Mal'), {}, { all: false }).fields.rewatchCount === null);
});

test('stale rewatches can only load tracker state and unconfirmed writes discard the staged action', () => {
    const [target] = one({ status: 'Completed', rewatching: true, rewatchCount: 0 });
    const drafts = setStatus([target], {}, 'Completed');
    const current = { status: 'Completed', progress: 12, rewatching: false, rewatchCount: 1 };
    const stale = state.applyEditResults(drafts, [{ provider: 'AniList', result: 'Stale', current }], { AniList: target });
    assert.deepEqual(stale.cards[0].actions.map(action => action.id), ['load']);
    assert.match(stale.cards[0].body, /Rewatch count: 1/);
    assert.equal(state.forceDraft(drafts, 'AniList', current), drafts);
    const partial = state.applyEditResults(drafts, [{ provider: 'AniList', result: 'Unconfirmed' }], { AniList: target });
    assert.deepEqual(partial.drafts, {});
    assert.equal(partial.cards[0].kind, 'unconfirmed');
});

test('sync buttons', () => {
    const at = (progress, jellyfin, extra = {}) => one({ progress, jellyfinProgress: jellyfin, ...extra });
    let buttons = syncButtons(at(5, 5), {}, { all: false });
    assert.deepEqual([buttons.up.enabled, buttons.up.reason, buttons.down.enabled, buttons.down.reason], [false, 'Up to date', false, 'Up to date']);
    buttons = syncButtons(at(3, 5), {}, { all: false });
    assert.deepEqual([buttons.up.enabled, buttons.up.label, buttons.down.reason], [true, 'Sync to AniList', '']);
    buttons = syncButtons(at(7, 5), {}, { all: false });
    assert.deepEqual([buttons.up.enabled, buttons.up.reason, buttons.down.enabled], [false, 'AniList is ahead of Jellyfin. Use Sync to Jellyfin', true]);
    const behind = at(5, 5);
    buttons = syncButtons(behind, setProgress(behind, {}, 6), { all: false });
    assert.deepEqual([buttons.up.enabled, buttons.down.enabled, buttons.down.reason], [true, false, 'Sync your changes to AniList first']);
    const both = pair({ progress: 5, jellyfinProgress: 3 }, { progress: 7, jellyfinProgress: 3 });
    buttons = syncButtons(both, {}, { all: true });
    assert.deepEqual([buttons.up.enabled, buttons.up.label, buttons.up.reason, buttons.down.reason],
        [false, 'Sync to all trackers', 'Your trackers are ahead of Jellyfin. Use Sync to Jellyfin', 'Trackers differ. Open one tracker to sync from it']);
    buttons = syncButtons(both, setStatus(both, {}, 'Dropped'), { all: true });
    assert.deepEqual([buttons.up.enabled, buttons.down.reason], [true, 'Sync your changes to your trackers first']);
    assert.equal(syncButtons(one({ progress: 7, jellyfinProgress: 5 }, 'Point10', 'Mal'), {}, { all: false }).up.reason,
        'MyAnimeList is ahead of Jellyfin. Use Sync to Jellyfin');
});

test('only the enabled sync that fits the state is recommended, and sync up wins when both are enabled', () => {
    const at = (progress, jellyfinProgress) => one({ progress, jellyfinProgress });
    const recommended = buttons => [buttons.up.recommended, buttons.down.recommended];
    assert.deepEqual(recommended(syncButtons(at(5, 5), {}, { all: false })), [false, false]);
    assert.deepEqual(recommended(syncButtons(at(3, 5), {}, { all: false })), [true, false]);
    assert.deepEqual(recommended(syncButtons(at(7, 5), {}, { all: false })), [false, true]);
    const edited = at(7, 5);
    assert.deepEqual(recommended(syncButtons(edited, setProgress(edited, {}, 8), { all: false })), [true, false]);
});

test('a finished sync reads as done, done with something to check, or not done', () => {
    assert.deepEqual(['Succeeded', 'NoChange'].map(syncTone), ['success', 'success']);
    assert.deepEqual(['Partial', 'Unconfirmed', 'Unresolved', 'Skipped'].map(syncTone), ['caution', 'caution', 'caution', 'caution']);
    assert.deepEqual(['Failed', 'Cancelled', 'Interrupted'].map(syncTone), ['error', 'error', 'error']);
});

test('sync up plan', () => {
    const targets = pair({ score: 70 }, { progress: 3, jellyfinProgress: 5 });
    const drafts = setProgress(targets.slice(0, 1), {}, 4);
    const plan = planSyncUp(targets, drafts, { isMovie: false, itemId: 'series' });
    assert.deepEqual(plan.syncs, ['Kitsu']);
    assert.equal(plan.edit.itemId, 'series');
    assert.deepEqual(plan.edit.edits, [{ provider: 'AniList', entryId: 1, alternativeId: null, shown: { status: 'Watching', progress: 3, score: 70 },
        status: 'Watching', progress: 4, score: null, clearScore: false }]);
});

test('a movie raises through an edit', () => {
    const targets = [target('Kitsu', { status: 'PlanToWatch', progress: 0, totalEpisodes: 1, jellyfinProgress: 1 }, 'Point10Half')];
    const plan = planSyncUp(targets, {}, { isMovie: true, itemId: 'movie' });
    assert.deepEqual(plan.syncs, []);
    assert.deepEqual([plan.edit.edits[0].status, plan.edit.edits[0].progress], ['Completed', 1]);
});

test('sync down plan', () => {
    const targets = pair({ progress: 7, jellyfinProgress: 3 }, { progress: 7, jellyfinProgress: 3 });
    assert.equal(planSyncDown(targets, {}), 'AniList');
    assert.equal(planSyncDown(targets, setStatus(targets, {}, 'Dropped')), null);
});

// --- Task 4: results, cards and saved drafts ---
const { applyEditResults, forceDraft, draftStore, anyDirty, dirtyRows } = state;
const listTarget = (extra = {}) => target('AniList', { totalEpisodes: 28, progress: 12, ...extra });
const result = (kind, extra = {}) => ({ provider: 'AniList', entryId: '1', result: kind, current: null, failure: null, ...extra });

test('saved results drop the draft', () => {
    const targets = [listTarget()], drafts = setProgress(targets, {}, 14);
    const outcome = applyEditResults(drafts, [result('Saved')], { AniList: targets[0] });
    assert.deepEqual(outcome.drafts, {});
    assert.deepEqual(outcome.cards, []);
});

test('a stale result keeps the draft and explains', () => {
    const targets = [listTarget({ progress: 10 })], drafts = setProgress(targets, {}, 12);
    const current = { status: 'Watching', progress: 14, score: null };
    const outcome = applyEditResults(drafts, [result('Stale', { current })], { AniList: targets[0] });
    assert.equal(outcome.drafts.AniList.progress, 12);
    const [card] = outcome.cards;
    assert.equal(card.kind, 'stale');
    assert.equal(card.heading, 'AniList changed while this was open');
    assert.equal(card.body, 'It now shows Watching, 14 of 28. Saving would set it back to 12.');
    assert.deepEqual(card.actions, [{ id: 'load', label: "Load AniList's" }, { id: 'force', label: 'Save 12 anyway' }]);
    assert.deepEqual(card.current, current);

    const statusOnly = setStatus([listTarget({ progress: 14 })], {}, 'Completed');
    statusOnly.AniList.progress = 14;
    const second = applyEditResults(statusOnly, [result('Stale', { current })], { AniList: listTarget({ progress: 14 }) }).cards[0];
    assert.match(second.body, /Saving would change it to Completed, 14 of 28\.$/);
    assert.equal(second.actions[1].label, 'Save anyway');
});

test('saving anyway resends against what the tracker now shows', () => {
    const targets = [listTarget({ progress: 10 })], drafts = setProgress(targets, {}, 12);
    const forced = forceDraft(drafts, 'AniList', { status: 'Watching', progress: 14, score: null });
    assert.deepEqual(forced.AniList.shown, { status: 'Watching', progress: 14, score: null });
    assert.equal(forced.AniList.progress, 12);
});

test('a failed result keeps the draft', () => {
    const targets = [listTarget({ progress: 27, totalEpisodes: 28 })], drafts = setStatus(targets, {}, 'Completed');
    const failed = kind => applyEditResults(drafts, [result('Failed', { failure: kind })], { AniList: targets[0] });
    const outcome = failed('transient'), [card] = outcome.cards;
    assert.equal(outcome.drafts.AniList.status, 'Completed');
    assert.equal(card.heading, "Couldn't reach AniList");
    assert.equal(card.body, "Completed, 28 of 28 isn't saved yet. AniList still shows Watching, 27 of 28.");
    assert.deepEqual(card.actions, [{ id: 'retry', label: 'Try again' }, { id: 'undo', label: 'Undo' }]);
    assert.equal(failed('rate-limited').cards[0].heading, 'AniList is busy. Try again in a minute');
    assert.equal(failed('unauthorized').cards[0].heading, 'AniList needs you to sign in again');
    assert.equal(failed('rejected').cards[0].heading, 'AniList refused the change');
    const gone = applyEditResults(drafts, [result('NotFound')], { AniList: targets[0] }).cards[0];
    assert.equal(gone.heading, 'AniList no longer has this entry');
    assert.deepEqual(gone.actions, [{ id: 'undo', label: 'Undo' }]);
});

test('unconfirmed drops the draft with a note', () => {
    const targets = [listTarget()], drafts = setProgress(targets, {}, 14);
    const outcome = applyEditResults(drafts, [result('Unconfirmed')], { AniList: targets[0] });
    assert.deepEqual(outcome.drafts, {});
    assert.deepEqual(outcome.cards.map(card => [card.kind, card.heading, card.body, card.actions.length]),
        [['unconfirmed', "AniList didn't confirm the change", 'Check it on AniList.', 0]]);
});

const memoryStorage = () => { const items = new Map(); return { getItem: key => items.get(key) ?? null, setItem: (key, value) => items.set(key, String(value)), removeItem: key => items.delete(key), items }; };

test('restored drafts keep what was shown', () => {
    const storage = memoryStorage(), targets = [listTarget({ progress: 10 })];
    draftStore(storage, 'user', 'series').save({ 'series:s1:1': setProgress(targets, {}, 12) });
    const restored = draftStore(storage, 'user', 'series').load();
    assert.deepEqual(restored['series:s1:1'].AniList.shown, { status: 'Watching', progress: 10, score: null });
    assert.ok(storage.items.has('anidoki:drafts:user:series'));
    assert.equal(anyDirty(restored), true);
    assert.deepEqual([...dirtyRows(restored)], ['series:s1:1']);
    draftStore(storage, 'user', 'series').save({ 'series:s1:1': {} });
    assert.equal(storage.items.has('anidoki:drafts:user:series'), false);
    assert.equal(anyDirty({ 'series:s1:1': {} }), false);
});

test('storage failures are ignored', () => {
    const broken = { getItem() { throw new Error('denied'); }, setItem() { throw new Error('denied'); }, removeItem() { throw new Error('denied'); } };
    const store = draftStore(broken, 'user', 'series');
    assert.deepEqual(store.load(), {});
    assert.doesNotThrow(() => store.save({ row: { AniList: { status: 'Watching' } } }));
    assert.doesNotThrow(() => store.clear());
    assert.deepEqual(draftStore(null, 'user', 'series').load(), {});
    const garbled = memoryStorage();
    garbled.setItem('anidoki:drafts:user:series', '{not json');
    assert.deepEqual(draftStore(garbled, 'user', 'series').load(), {});
});

test('drafts are per user', () => {
    const storage = memoryStorage();
    draftStore(storage, 'alice', 'series').save({ row: { AniList: { status: 'Watching' } } });
    assert.deepEqual(draftStore(storage, 'bob', 'series').load(), {});
});

test('date drafts keep an untouched partial date and distinguish set, clear and revert', () => {
    const target = { provider: 'AniList', state: 'ok',
        account: { ...account('AniList'), supportsDates: true, canClearStartedOn: true, canClearFinishedOn: true },
        entry: entry(1, { startedOn: '2024-05', finishedOn: '2024-06-07' }) };
    const plan = drafts => state.planSyncUp([target], drafts, { isMovie: false, itemId: 'series' }).edit?.edits[0];
    const rating = state.setScore([target], {}, 8);
    assert.equal(plan(rating).shown.startedOn, '2024-05');
    assert.equal(Object.hasOwn(plan(rating), 'startedOn'), false);

    const set = state.setDate(target, {}, 'startedOn', '2024-05-09', false);
    assert.equal(plan(set).startedOn, '2024-05-09');
    assert.equal(Object.hasOwn(plan(set), 'finishedOn'), false);
    const clear = state.setDate(target, {}, 'finishedOn', null, true);
    assert.equal(plan(clear).clearFinishedOn, true);
    assert.equal(Object.hasOwn(plan(clear), 'finishedOn'), false);
    const reverted = state.setDate(target, clear, 'finishedOn', '2024-06-07', false);
    assert.equal(plan(reverted), undefined);
});

test('retry uses fresh tracker dates without modifying the draft mutation', () => {
    const target = { provider: 'AniList', state: 'ok',
        account: { ...account('AniList'), supportsDates: true, canClearFinishedOn: true },
        entry: entry(1, { startedOn: '2024-05', finishedOn: '2024-06-07' }) };
    const drafts = state.setDate(target, {}, 'finishedOn', null, true);
    const current = { ...drafts.AniList.shown, startedOn: '2024-05-09', progress: 5, status: 'Completed' };
    const result = state.applyEditResults(drafts, [{ provider: 'AniList', result: 'Stale', current }], { AniList: target });
    assert.match(result.cards[0].body, /Tracker dates: Started: 2024-05-09\. Finished: 2024-06-07\./);
    assert.match(result.cards[0].body, /After saving: Started: 2024-05-09\. Finished: No date\./);
    const force = state.forceDraft(drafts, 'AniList', current).AniList;
    assert.equal(force.shown.startedOn, '2024-05-09');
    assert.equal(force.clearFinishedOn, true);
    assert.equal(force.progress, 5);
    assert.equal(force.status, 'Completed');
    const legacy = { AniList: { ...drafts.AniList, shown: { status: 'Watching', progress: 3, score: null } } };
    assert.deepEqual(state.setDate(target, legacy, 'startedOn', '2024-05-09', false), legacy);
});

test('a merged view keeps the tracker order, marks who is still loading and says who failed', () => {
    const only = (provider, entries) => view([season(1, [seasonTracker(provider, entries)])], [account(provider)]);
    const providers = ['AniList', 'Mal', 'Kitsu'];
    assert.equal(state.mergeViews(providers, new Map()), null);
    assert.equal(state.mergeViews(providers, new Map([['Mal', null]])), null, 'a failure alone is no view');

    const merged = state.mergeViews(providers, new Map([['Kitsu', only('Kitsu', [entry(3)])], ['Mal', null]]));
    assert.deepEqual(merged.trackers.map(item => [item.provider, Boolean(item.pending)]), [['AniList', true], ['Mal', false], ['Kitsu', false]]);
    const [row] = buildRows(merged);
    assert.deepEqual(rowTargets(merged, row).map(target => target.state), ['loading', 'error', 'ok']);
    assert.equal(pillSummary(rowTargets(merged, row)[0]).status, 'Loading…');
});

test('drafts follow their entry when a view splits the season differently, and never reach another entry', () => {
    const build = entries => { const made = view([season(1, [seasonTracker('AniList', [entry(1, { lastEpisode: 24 })]), ...(entries ? [seasonTracker('Kitsu', entries)] : [])],
        { episodes: [5, 6, 13, 14] })], [account('AniList'), account('Kitsu')]); return { view: made, rows: buildRows(made) }; };
    const before = build(null), after = build([entry(8), entry(9, { firstEpisode: 13, lastEpisode: 24 })]);
    assert.deepEqual(before.rows.map(row => row.key), ['series:s1:5']);
    const moved = state.carryDrafts({ 'series:s1:5': { AniList: { status: 'Watching' } } }, before, after);
    assert.deepEqual(moved, { 'series:s1:1': { AniList: { status: 'Watching' } } });

    const other = { view: view([season(1, [seasonTracker('AniList', [entry(2)])], { episodes: [6] })]), rows: null };
    other.rows = buildRows(other.view);
    const kept = { 'series:s1:5': { AniList: { status: 'Watching' } } };
    assert.deepEqual(state.carryDrafts(kept, before, other), kept);
});
