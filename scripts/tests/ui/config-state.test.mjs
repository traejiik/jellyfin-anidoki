import test from 'node:test';
import assert from 'node:assert/strict';
import { animeLibraryChoices, animeLibraryMode, createDraft, changedValues, describeAnimeLibraries, mergeChanges, mergePreferences, orderByReadiness, providerStatus, seededLibraryNames, thresholdChoices, thresholdFallsBack, userPreferences, withAnimeLibraryMode, secretChanges, withoutSecrets } from '../../../jellyfin-anidoki/Web/ConfigStateJs.js';

const saved = () => ({ callbackUrl: '', updateNsfw: true, ProviderApiAuth: [
    { Name: 'AniList', ClientId: 'one', ClientSecret: 'keep' },
    { Name: 'Mal', ClientId: 'two', ClientSecret: 'other' }
], UserConfig: [
    { UserId: 'u1', PlanToWatchOnly: true, RewatchCompleted: true, LibraryToCheck: [], UserApiAuth: [{ Name: 'AniList', AccessToken: 'old' }], KeyPairs: [{ Key: 'future', Value: 'keep' }] },
    { UserId: 'u2', PlanToWatchOnly: true, RewatchCompleted: false, LibraryToCheck: ['missing'] }
] });

test('draft is independent and excludes auth records and unknown settings', () => {
    const baseline = saved(); baseline.FutureOption = 'keep';
    const draft = createDraft(baseline);
    draft.ProviderApiAuth[0].ClientId = 'edited';
    assert.equal(baseline.ProviderApiAuth[0].ClientId, 'one');
    assert.equal(draft.UserConfig[0].UserApiAuth, undefined);
    assert.equal(draft.FutureOption, undefined);
});
test('no-op edits and presentation state do not make a draft dirty', () => {
    const baseline = createDraft(saved()); const draft = structuredClone(baseline);
    draft.openProvider = 'Mal'; draft.selectedUser = 'u2';
    assert.deepEqual(changedValues(baseline, draft), []);
});
test('a changed option preserves refreshed tokens, key pairs and unknown settings', () => {
    const baseline = saved(); const draft = createDraft(baseline); draft.updateNsfw = false;
    const latest = saved(); latest.UserConfig[0].UserApiAuth[0].AccessToken = 'new'; latest.FutureOption = 'retained';
    const result = mergeChanges(latest, baseline, draft);
    assert.deepEqual(result.conflicts, []);
    assert.equal(result.value.updateNsfw, false);
    assert.equal(result.value.UserConfig[0].UserApiAuth[0].AccessToken, 'new');
    assert.deepEqual(result.value.UserConfig[0].KeyPairs, latest.UserConfig[0].KeyPairs);
    assert.equal(result.value.FutureOption, 'retained');
});
test('two collapsed provider drafts save while untouched secrets stay intact', () => {
    const baseline = saved(); const draft = createDraft(baseline);
    draft.ProviderApiAuth[0].ClientId = 'edited1'; draft.ProviderApiAuth[1].ClientId = 'edited2';
    const result = mergeChanges(baseline, baseline, draft);
    assert.equal(result.value.ProviderApiAuth[0].ClientId, 'edited1');
    assert.equal(result.value.ProviderApiAuth[1].ClientId, 'edited2');
    assert.equal(result.value.ProviderApiAuth[0].ClientSecret, 'keep');
});
// What the server sends now: no client secrets.
const server = () => withoutSecrets(saved());

test('secrets never enter the draft from the server and never reach the posted configuration', () => {
    const draft = createDraft(server());
    assert.equal(draft.ProviderApiAuth[0].ClientSecret, '');
    assert.equal(draft.ProviderApiAuth[0].ClearClientSecret, false);
    draft.ProviderApiAuth[0].ClientSecret = 'typed';
    const merged = mergeChanges(server(), server(), draft);
    assert.deepEqual(merged.conflicts, []);
    const posted = withoutSecrets(merged.value);
    assert.equal(posted.ProviderApiAuth[0].ClientSecret, undefined);
    assert.equal(posted.ProviderApiAuth[0].ClearClientSecret, undefined);
});
test('a typed secret is a replacement and marks the draft dirty', () => {
    const baseline = createDraft(server()); const draft = createDraft(baseline);
    draft.ProviderApiAuth[1].ClientSecret = 'new';
    assert.equal(changedValues(baseline, draft).length, 1);
    assert.deepEqual(secretChanges(draft), [{ Provider: 'Mal', Secret: 'new', Clear: false }]);
});
test('explicit secret clearing is a clear request', () => {
    const baseline = createDraft(server()); const draft = createDraft(baseline);
    draft.ProviderApiAuth[0].ClearClientSecret = true;
    assert.equal(changedValues(baseline, draft).length, 1);
    assert.deepEqual(secretChanges(draft), [{ Provider: 'AniList', Clear: true }]);
});
test('untouched secrets produce no secret requests', () => {
    assert.deepEqual(secretChanges(createDraft(server())), []);
});
test('two user drafts preserve other-user preferences and auth', () => {
    const baseline = saved(); const draft = createDraft(baseline);
    draft.UserConfig[0].PlanToWatchOnly = false; draft.UserConfig[1].RewatchCompleted = true;
    const result = mergeChanges(baseline, baseline, draft);
    assert.equal(result.value.UserConfig[0].PlanToWatchOnly, false);
    assert.equal(result.value.UserConfig[1].RewatchCompleted, true);
    assert.deepEqual(result.value.UserConfig[1].LibraryToCheck, ['missing']);
    assert.deepEqual(result.value.UserConfig[0].UserApiAuth, baseline.UserConfig[0].UserApiAuth);
});
test('discard copies confirmed values including false values', () => {
    const baseline = createDraft(saved()); const draft = structuredClone(baseline); draft.updateNsfw = false;
    const discarded = createDraft(baseline);
    assert.equal(discarded.updateNsfw, true);
    assert.equal(discarded.UserConfig[1].RewatchCompleted, false);
    assert.deepEqual(changedValues(baseline, discarded), []);
});
test('a remote edit to the same field names a conflict and keeps latest value', () => {
    const baseline = saved(); const draft = createDraft(baseline); draft.callbackUrl = 'https://mine';
    const latest = saved(); latest.callbackUrl = 'https://theirs';
    const result = mergeChanges(latest, baseline, draft);
    assert.deepEqual(result.conflicts, ['callbackUrl']);
    assert.equal(result.value.callbackUrl, 'https://theirs');
});
test('identical remotely applied draft is not a conflict', () => {
    const baseline = saved(); const draft = createDraft(baseline); draft.callbackUrl = 'https://same';
    const latest = saved(); latest.callbackUrl = 'https://same';
    assert.deepEqual(mergeChanges(latest, baseline, draft).conflicts, []);
});
test('provider conflicts and unrelated newly added providers are preserved', () => {
    const baseline = saved(); const draft = createDraft(baseline); draft.ProviderApiAuth[0].ClientId = 'mine';
    const latest = saved(); latest.ProviderApiAuth[0].ClientId = 'theirs'; latest.ProviderApiAuth.push({ Name: 'Simkl', ClientId: 'new', ClientSecret: 'fresh' });
    const result = mergeChanges(latest, baseline, draft);
    assert.deepEqual(result.conflicts, ['AniList.ClientId']);
    assert.deepEqual(result.value.ProviderApiAuth[2], latest.ProviderApiAuth[2]);
});
test('new user preference record uses effective defaults', () => {
    const baseline = { UserConfig: [{ UserId: 'new', ...userPreferences() }] };
    const draft = createDraft(baseline); draft.UserConfig[0].PlanToWatchOnly = false;
    const result = mergeChanges({}, baseline, draft);
    assert.deepEqual(result.conflicts, []);
    assert.equal(result.value.UserConfig[0].PlanToWatchOnly, false);
    assert.equal(result.value.UserConfig[0].RewatchCompleted, true);
});
test('old user preferences default on but explicit false stays false', () => {
    assert.deepEqual(userPreferences(), { PlanToWatchOnly: true, AddUnlistedAnime: false, RewatchCompleted: true, ShowLogNotifications: true, ShowAttentionNotifications: true, TrackerThresholdPercent: null, SeekProtection: null, CustomSkipPercent: null, RecogniseSegments: null, DefaultTracker: null });
    assert.equal(userPreferences({ DefaultTracker: 'AniList' }).DefaultTracker, 'AniList');
    assert.equal(userPreferences({ ShowLogNotifications: false }).ShowLogNotifications, false);
});
test('preference save preserves a remotely changed untouched option', () => {
    const baseline = userPreferences(); const draft = { ...baseline, PlanToWatchOnly: false };
    const latest = { ...baseline, RewatchCompleted: false, ConnectedProviders: ['Kitsu'] };
    const result = mergePreferences(latest, baseline, draft);
    assert.deepEqual(result.conflicts, []);
    assert.equal(result.value.PlanToWatchOnly, false);
    assert.equal(result.value.RewatchCompleted, false);
    assert.equal(result.value.ConnectedProviders, undefined);
});
test('libraries are no longer a user preference: the admin chooses them (2.0.0)', () => {
    assert.equal('LibraryToCheck' in userPreferences({ LibraryToCheck: ['old'] }), false);
    assert.equal('LibraryToCheck' in mergePreferences({ LibraryToCheck: ['old'] }, userPreferences(), userPreferences()).value, false);
});

test('seeded libraries name who chose them until the note is settled', () => {
    const seeds = [{ LibraryId: 'aaaa-bbbb', ChosenBy: ['test', 'family', 'guest'] }, { LibraryId: 'cccc', ChosenBy: ['test'] }];
    assert.equal(seededLibraryNames(seeds, 'AAAABBBB'), 'test, family and guest', 'ids compare with or without dashes');
    assert.equal(seededLibraryNames(seeds, 'cccc'), 'test');
    assert.equal(seededLibraryNames(seeds, 'dddd'), '');
    assert.equal(seededLibraryNames(undefined, 'cccc'), '');
    assert.deepEqual(createDraft({}).AnimeLibrarySeeds, []);
    const saved = { AnimeLibrarySeeds: seeds, AnimeLibraries: [] };
    const draft = createDraft(saved); draft.AnimeLibrarySeeds = [];
    assert.deepEqual(changedValues(createDraft(saved), draft).map(change => change.field), ['AnimeLibrarySeeds'], 'a library change clears them on save');
});
test('a draft always has an anime library list, copied from the saved one', () => {
    assert.deepEqual(createDraft({}).AnimeLibraries, []);
    const saved = { AnimeLibraries: [{ LibraryId: 'a', Mode: 'Dedicated' }] };
    const draft = createDraft(saved); draft.AnimeLibraries[0].Mode = 'Off';
    assert.equal(saved.AnimeLibraries[0].Mode, 'Dedicated');
});
test('anime library changes save onto the latest configuration and conflict like other server fields', () => {
    const baseline = createDraft({ AnimeLibraries: [] });
    const draft = { ...createDraft(baseline), AnimeLibraries: [{ LibraryId: 'a', Mode: 'Dedicated' }] };
    assert.deepEqual(changedValues(baseline, draft).map(change => change.field), ['AnimeLibraries']);
    assert.deepEqual(mergeChanges({ AnimeLibraries: [] }, baseline, draft).value.AnimeLibraries, [{ LibraryId: 'a', Mode: 'Dedicated' }]);
    assert.deepEqual(mergeChanges({ AnimeLibraries: [{ LibraryId: 'b', Mode: 'Mixed' }] }, baseline, draft).conflicts, ['AnimeLibraries']);
});
test('a library with no entry is unset until any library is chosen, then Off', () => {
    assert.equal(animeLibraryMode([], 'a'), '');
    assert.equal(animeLibraryMode([{ LibraryId: 'b', Mode: 'Dedicated' }], 'a'), 'Off');
    assert.equal(animeLibraryMode([{ LibraryId: '0F8B-AA', Mode: 'Mixed' }], '0f8baa'), 'Mixed');
});
test('choosing a mode replaces the entry in place or adds one, without changing the old list', () => {
    const list = [{ LibraryId: 'a', Mode: 'Dedicated' }, { LibraryId: 'b', Mode: 'Off' }];
    assert.deepEqual(withAnimeLibraryMode(list, 'a', 'Mixed'), [{ LibraryId: 'a', Mode: 'Mixed' }, { LibraryId: 'b', Mode: 'Off' }]);
    assert.deepEqual(withAnimeLibraryMode(list, 'c', 'Dedicated').at(-1), { LibraryId: 'c', Mode: 'Dedicated' });
    assert.equal(list[0].Mode, 'Dedicated');
});
test('the count says not chosen, how many libraries are scanned, or that nothing will sync', () => {
    const libraries = [{ Id: 'a' }, { Id: 'b' }, { Id: 'c' }];
    assert.equal(describeAnimeLibraries([], libraries), 'Not chosen yet');
    assert.equal(describeAnimeLibraries([{ LibraryId: 'a', Mode: 'Dedicated' }, { LibraryId: 'b', Mode: 'Mixed' }], libraries), '2 of 3 libraries scanned');
    assert.equal(describeAnimeLibraries([{ LibraryId: 'a', Mode: 'Dedicated' }], [{ Id: 'a' }]), '1 of 1 library scanned');
    assert.equal(describeAnimeLibraries([{ LibraryId: 'a', Mode: 'Off' }], libraries), 'Nothing will sync');
});
test('only libraries that can hold shows or movies are listed, with a readable type', () => {
    const listed = animeLibraryChoices([
        { Id: 's', Name: 'Anime', Type: 'tvshows' }, { Id: 'm', Name: 'Films', Type: 'movies' },
        { Id: 'x', Name: 'Everything', Type: 'mixed' }, { Id: 'n', Name: 'Untyped', Type: null },
        { Id: 'u', Name: 'Music', Type: 'music' }, { Id: 'p', Name: 'Photos', Type: 'homevideos' }, { Id: 'b', Name: 'Books', Type: 'books' }
    ]);
    assert.deepEqual(listed.map(library => [library.Name, library.kind]),
        [['Anime', 'Shows'], ['Films', 'Movies'], ['Everything', 'Mixed content'], ['Untyped', 'Mixed content']]);
});

const ready = { clientId: 'id', hasSecret: true, appName: 'AniDoki' };
for (const [name, key, values, text, tone] of [
    ['a complete app', 'AniList', ready, 'Configured', 'success'],
    ['a complete Shikimori app', 'Shikimori', ready, 'Configured', 'success'],
    ['an app without a client ID', 'Simkl', { ...ready, clientId: '' }, 'Missing client ID', 'missing'],
    ['an app without a secret', 'Mal', { ...ready, hasSecret: false }, 'Missing secret', 'warning'],
    ['Shikimori without an app name', 'Shikimori', { ...ready, appName: '  ' }, 'Missing app name', 'warning'],
    ['an app name on a tracker that needs none', 'AniList', { ...ready, appName: '' }, 'Configured', 'success'],
    ['Kitsu, whatever is filled in', 'Kitsu', {}, 'Per-user sign-in', 'neutral'],
    ['Annict, whatever is filled in', 'Annict', {}, 'Personal token under User Management', 'neutral']
]) {
    test(`provider status: ${name} reads ${text} (${tone})`, () => {
        assert.deepEqual(providerStatus(key, values), { text, tone, unsaved: false });
    });
}

test('provider status carries the unsaved flag without changing the words or tone', () => {
    assert.deepEqual(providerStatus('Mal', { clientId: 'id', unsaved: true }), { text: 'Missing secret', tone: 'warning', unsaved: true });
});

test('completion percentages run from 60% to the server’s own in steps of 5', () => {
    assert.deepEqual(thresholdChoices(90), [60, 65, 70, 75, 80, 85, 90]);
    assert.deepEqual(thresholdChoices(80), [60, 65, 70, 75, 80]);
    assert.deepEqual(thresholdChoices(), [60, 65, 70, 75, 80, 85, 90], 'Jellyfin’s default when the server’s value is unknown');
});

test('a saved percentage above the server’s own falls back to the default; none never does', () => {
    assert.equal(thresholdFallsBack(85, 80), true);
    assert.equal(thresholdFallsBack(80, 80), false);
    assert.equal(thresholdFallsBack(null, 80), false);
});

test('a changed completion percentage is a preference change that saves and merges like the others', () => {
    const saved = { UserConfig: [{ UserId: 'u', ...userPreferences() }] };
    const draft = createDraft(saved);
    draft.UserConfig[0].TrackerThresholdPercent = 75;
    assert.deepEqual(changedValues(createDraft(saved), draft).map(change => [change.field, change.value]), [['TrackerThresholdPercent', 75]]);
    assert.equal(userPreferences({ TrackerThresholdPercent: 70 }).TrackerThresholdPercent, 70);
    const merged = mergePreferences({ ...userPreferences(), PlanToWatchOnly: false }, userPreferences(), { ...userPreferences(), TrackerThresholdPercent: 60 });
    assert.deepEqual([merged.value.TrackerThresholdPercent, merged.value.PlanToWatchOnly, merged.conflicts], [60, false, []]);
});

test('adding unlisted anime is off by default, and saves and merges like the other switches', () => {
    assert.equal(userPreferences().AddUnlistedAnime, false);
    assert.equal(userPreferences({ AddUnlistedAnime: true }).AddUnlistedAnime, true);
    const saved = { UserConfig: [{ UserId: 'u', ...userPreferences() }] };
    const draft = createDraft(saved);
    draft.UserConfig[0].AddUnlistedAnime = true;
    assert.deepEqual(changedValues(createDraft(saved), draft).map(change => [change.field, change.value]), [['AddUnlistedAnime', true]]);
    const merged = mergePreferences(userPreferences(), userPreferences(), { ...userPreferences(), AddUnlistedAnime: true });
    assert.deepEqual([merged.value.AddUnlistedAnime, merged.conflicts], [true, []]);
});

test('the not-updated switch is on by default, and saves and merges like the other switches', () => {
    assert.equal(userPreferences({ ShowAttentionNotifications: false }).ShowAttentionNotifications, false);
    const saved = { UserConfig: [{ UserId: 'u', ...userPreferences() }] };
    const draft = createDraft(saved); draft.UserConfig[0].ShowAttentionNotifications = false;
    assert.equal(mergeChanges(saved, saved, draft).value.UserConfig[0].ShowAttentionNotifications, false);
    const merged = mergePreferences({ ...userPreferences(), RewatchCompleted: false }, userPreferences(), { ...userPreferences(), ShowAttentionNotifications: false });
    assert.deepEqual([merged.value.ShowAttentionNotifications, merged.value.RewatchCompleted], [false, false]);
});
test('provider apps are listed configured first, then problems, then no app needed, then not set up; ties keep their order', () => {
    const tones = { AniList: 'missing', Mal: 'success', Kitsu: 'neutral', Annict: 'neutral', Shikimori: 'warning', Simkl: 'success' };
    const order = orderByReadiness(Object.keys(tones).map(key => ({ key })), provider => tones[provider.key]).map(provider => provider.key);
    assert.deepEqual(order, ['Mal', 'Simkl', 'Shikimori', 'Kitsu', 'Annict', 'AniList']);
});

test('a chosen player exit (0) is not above the server’s percentage', () => {
    assert.equal(thresholdFallsBack(0, 85), false);
    assert.equal(thresholdFallsBack(90, 85), true);
});

test('the admin’s notification permission is saved with the page and defaults to letting users choose (Phase 8 D8)', async () => {
    const { usersChooseNotifications } = await import('../../../jellyfin-anidoki/Web/ConfigStateJs.js');
    assert.equal(createDraft({ AllowUserNotifications: false }).AllowUserNotifications, false);
    assert.equal(changedValues(createDraft({ AllowUserNotifications: true }), { ...createDraft({ AllowUserNotifications: true }), AllowUserNotifications: false })
        .find(change => change.field === 'AllowUserNotifications')?.value, false);
    assert.equal(createDraft({}).AllowUserNotifications, true, 'a configuration from before 2.4.0 lets users choose');
    assert.equal(usersChooseNotifications({ AllowUserNotifications: false }), false);
    assert.equal(usersChooseNotifications({}), true);
    assert.equal(usersChooseNotifications({ userNotifications: false }), false, 'the user page reads the same answer from its parameters');
    assert.equal(usersChooseNotifications(undefined), true);
});
