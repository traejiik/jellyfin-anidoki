// Tracker matches, under Advanced on the user's own settings page: a popup listing which entry each of their seasons
// syncs to on each tracker they linked, and their own corrections (D1, D2). Saves take effect at once, apart from the page's Save changes.
// Every read goes through the user's own links (match API, Differences item 3). Nothing here writes to a tracker.

const base = 'AniDoki/user/matches';

// The section sits inside the settings form, whose submit saves preferences. Its picker's form, and Enter in its
// fields, must not reach that form. The picker and the note keep Enter.
export function guardSettingsForm(section, signal) {
    section.addEventListener('submit', event => { event.preventDefault(); event.stopPropagation(); }, { signal });
    section.addEventListener('keydown', event => {
        if (event.key === 'Enter' && event.target?.tagName === 'INPUT' && !event.target.closest?.('#entryPicker')) event.preventDefault();
    }, { signal });
}

// cache is the settings page's per-view cache: the list's search, filter and page survive Plugin Pages showing the page
// again. The popup does not: it closes when the page goes.
export default async function (section, common, cache, signal) {
    const [editor, state] = await Promise.all([import(common.assetUrl('match-editor.js')), import(common.assetUrl('match-editor-state.js'))]);
    if (signal.aborted) return;
    const find = selector => section.querySelector(selector);
    const memory = cache.matches ??= { list: null };
    let page, detail, provider, match = null, automatic, showIncomplete = false, fixPending = false;
    let sourceRead = 0, providerRead = 0;
    const mapReads = new WeakMap();
    // shown: the popup is open. problems: how many seasons need a match. The openers get focus back.
    let shown = false, problems = 0, listOpener = null, sourceOpener = null;
    const editing = () => match != null;
    // dirty: differs from what is saved, so Save applies. edited: changed since the dialog opened, so closing asks first;
    // a first correction starts from what applies now, which is dirty but not yet edited.
    let opened = null;
    const dirty = () => editing() && state.isDirty(match);
    const edited = () => editing() && JSON.stringify(match.draft) !== opened;
    // true, or a promise of the answer when there are changes to lose.
    const confirmLeave = () => !edited() || ask({ title: 'Discard your changes?', message: 'Your changes to this match are not saved.', confirm: 'Discard', cancel: 'Keep editing', danger: true });
    const ask = options => common.confirmDialog(section.closest('.anidoki') ?? section, options);
    // Runs leave once the user has agreed to lose their changes; returns true at once when there are none.
    const afterLeave = (force, leave) => force || !edited() ? leave() : Promise.resolve(confirmLeave()).then(agreed => agreed && leave());
    const current = () => (detail?.providers ?? []).find(entry => entry.provider === provider);
    const entryPicker = editor.createEntryPicker(find('#entryPicker'), {
        search: query => common.json(`${base}/entries?${new URLSearchParams({ provider, query })}`, { signal }),
        providerName: () => common.providerName(provider),
        errorMessage: common.errorMessage
    });
    cache.matchesDirty = edited;
    // The settings page enables every button again after its own actions; put Save, Discard and the pager back as they were.
    cache.matchesRefresh = () => { updateButtons(); updatePager(); };
    // A draft does not outlive its fragment, so the next showing must not warn about it before its own section loads.
    signal.addEventListener('abort', () => {
        if (cache.matchesDirty === edited) { cache.matchesDirty = null; cache.matchesRefresh = null; }
    }, { once: true });

    // The row says when seasons need a match, so problems show without opening the list.
    async function countProblems() {
        try {
            problems = (await common.json(state.listPath(base, state.setFilter(state.createList(), 'needs-match', state.userFilters)), { signal }))?.total ?? 0;
        } catch {
            problems = 0;
        }
        if (signal.aborted) return;
        const alert = find('#matchesProblems');
        alert.hidden = problems === 0;
        alert.textContent = `${problems} ${problems === 1 ? 'season needs' : 'seasons need'} a match`;
    }

    // Problems first: the list opens on Needs a match while there are any, else as it was left.
    function openMatches(button, sourceKey = null) {
        listOpener = button;
        memory.list = problems ? state.setFilter(state.createList(), 'needs-match', state.userFilters) : memory.list ?? state.createList();
        find('#userSourceSearch').value = memory.list.search;
        renderFilters();
        showList();
        shown = true;
        common.showThemedDialog(find('#userMatchDialog'));
        find('#userSourceSearch').focus();
        if (sourceKey) {
            common.status(find('#userPageStatus'), 'Loading…');
            return openSource(sourceKey, null, { force: true, fromShortcut: true });
        }
        loadList();
    }

    function showList() {
        showView('list');
        find('#userDialogTitle').textContent = 'Tracker matches';
        find('#userDialogSummary').textContent = 'Which tracker entry each of your seasons syncs to.';
    }

    // Back from a season to the list. Returns false (or a promise of it) when the user keeps their unsaved changes.
    function backToList({ force = false } = {}) {
        return afterLeave(force, () => {
            leaveEditor();
            sourceRead++;
            detail = null;
            showList();
            find('#userSourceRows').querySelectorAll('tr[aria-current]').forEach(row => row.removeAttribute('aria-current'));
            loadList().then(() => {
                const again = sourceOpener && find(`#userSourceRows button[data-source="${CSS.escape(sourceOpener.dataset.source)}"]`);
                (again ?? find('#userSourceSearch')).focus();
                sourceOpener = null;
            });
            return true;
        });
    }

    // Breadcrumbs: every level but the last goes back to it.
    function drawCrumbs(levels) {
        find('#userCrumbs').replaceChildren(...levels.map(([label, action], index) => {
            const item = common.element('li');
            if (index === levels.length - 1) {
                const here = common.element('span', '', label);
                here.setAttribute('aria-current', 'page');
                item.append(here);
            } else {
                const go = common.element('button', '', label);
                go.type = 'button';
                go.dataset.action = action;
                item.append(go);
            }
            return item;
        }));
    }

    function bind() {
        const search = () => { memory.list = state.setSearch(memory.list, find('#userSourceSearch').value); loadList(); };
        find('#userSourceSearch').addEventListener('keydown', event => { if (event.key === 'Enter') search(); }, { signal });
        find('#userSourceFilters').addEventListener('change', event => {
            memory.list = state.setFilter(memory.list, event.target.value, state.userFilters);
            loadList();
        }, { signal });
        find('#userSourceKinds').addEventListener('change', event => {
            memory.list = state.setKind(memory.list, event.target.value);
            loadList();
        }, { signal });
        find('#userSourceRows').addEventListener('click', event => {
            const button = editor.sourceButton(event);
            if (!button) return;
            sourceOpener = button;
            openSource(button.dataset.source, null, { force: true }).then(() => { if (detail) find('#userDialogTitle').focus(); });
        }, { signal });
        find('#userProviderTabs').addEventListener('click', event => {
            const tab = event.target.closest?.('[role="tab"]');
            if (!tab || tab.dataset.provider === provider) return;
            Promise.resolve(confirmLeave()).then(leave => { if (leave && !signal.aborted) selectProvider(tab.dataset.provider); });
        }, { signal });
        find('#userProviderTabs').addEventListener('keydown', event => {
            // Arrow keys move between tabs, as the ARIA tabs pattern expects.
            const tabs = [...find('#userProviderTabs').querySelectorAll('[role="tab"]')];
            const index = tabs.indexOf(event.target);
            if (index < 0 || !['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
            event.preventDefault();
            const next = event.key === 'Home' ? 0 : event.key === 'End' ? tabs.length - 1 : (index + (event.key === 'ArrowRight' ? 1 : -1) + tabs.length) % tabs.length;
            tabs[next].focus();
        }, { signal });
        editor.bindEditor(find('#matchEditor'), find('#entryPicker'), {
            change: (row, field, value) => {
                match = field === 'note' ? state.setNote(match, value) : state.updateRow(match, row, field, value);
                refreshChecks();
            },
            edit: (action, row, value) => {
                if (action === 'add-range') match = state.addRange(match);
                else if (action === 'add-exception') match = state.addException(match);
                else if (action === 'remove-row') {
                    // The picker would otherwise go on serving a row that is gone.
                    if (entryPicker.row === row) entryPicker.close();
                    match = state.removeRow(match, row);
                }
                else if (action === 'kind') match = state.updateRow(match, row, 'kind', value);
                else if (action === 'choose-entry') return openPicker(row);
                else return;
                drawEditor();
            },
            search: query => entryPicker.search(query, signal),
            pick: index => {
                const chosen = entryPicker.result(index);
                if (!chosen) return;
                const row = entryPicker.row;
                match = state.updateRow(match, row, 'target', chosen.entry);
                entryPicker.close();
                drawEditor();
                find(`#matchEditor [data-action="choose-entry"][data-row="${row}"]`)?.focus();
            },
            close: () => { const row = entryPicker.row; entryPicker.close(); find(`#matchEditor [data-action="choose-entry"][data-row="${row}"]`)?.focus(); }
        }, signal);
        // Escape steps back a level: editor to season, season to list, list to closed.
        editor.bindDialog(find('#userMatchDialog'), () => (editing() ? cancelCorrection() : detail ? backToList() : closeDialog()), () => { if (shown) closeDialog({ force: true }); }, signal);
        editor.bindPageActions(section, {
            'search-sources': search,
            'previous-page': () => { memory.list = state.setPage(memory.list, memory.list.page - 1, state.pageCount(page)); loadList(); },
            'next-page': () => { memory.list = state.setPage(memory.list, memory.list.page + 1, state.pageCount(page)); loadList(); },
            correct: startCorrection,
            'use-shared': useShared,
            preview: previewDraft,
            save,
            'open-matches': button => openMatches(button),
            back: () => (editing() ? cancelCorrection() : backToList()),
            'back-to-season': cancelCorrection,
            'back-to-list': () => backToList(),
            'close-dialog': () => closeDialog(),
            reload: () => { leaveEditor(); openSource(detail.sourceKey, provider, { force: true }).then(() => { if (!signal.aborted) startCorrection(); }); }
        }, signal);
    }

    function renderFilters(counts) {
        editor.renderSegmented(find('#userSourceFilters'), 'userMatchFilter', state.userFilters, memory.list.filter, counts?.filters);
        editor.renderSegmented(find('#userSourceKinds'), 'userMatchKind', state.kinds, memory.list.kind ?? '', counts?.kinds);
    }

    async function loadList() {
        common.status(find('#userPageStatus'), 'Loading…');
        try {
            page = await common.json(state.listPath(base, memory.list), { signal });
        } catch (error) {
            if (!signal.aborted) common.status(find('#userPageStatus'), await common.errorMessage(error), 'error');
            return;
        }
        if (signal.aborted) return;
        const items = page.items ?? [];
        renderFilters(page.counts);
        // Headings start closed on the full list, and open once a search or filter has narrowed it.
        editor.renderSourceRows(find('#userSourceRows'), state.groupSources(items), {
            opened: memory.opened ??= new Map(), open: state.opensGroups(memory.list), current: detail?.sourceKey,
            icon: common.icon, season: state.seasonLabel, saved: item => state.savedLabel(item, common.providerName)
        });
        // An empty list says so in the space the table would fill, rather than as a lone row.
        find('#userSourceEmpty').textContent = memory.list.search ? 'Nothing matches this search.'
            : memory.list.filter === 'needs-match' ? 'Every season you synced recently found its entry.'
                : memory.list.filter || memory.list.kind ? 'Nothing to show here.' : 'No seasons or movies in the libraries you sync.';
        find('#userSourceEmpty').hidden = items.length > 0;
        find('#userSourceRows').closest('.doki-table-shell').hidden = items.length === 0;
        common.status(find('#userPageStatus'), state.pageLabel(page));
        updatePager();
    }

    function updatePager() {
        if (!memory.list) return;
        const count = state.pageCount(page);
        // One page needs no buttons; the label alone counts the items.
        for (const [action, icon] of [['previous-page', 'chevron-left'], ['next-page', 'chevron-right']]) {
            const button = find(`[data-action="${action}"]`);
            if (!button.firstChild) button.append(common.icon(icon));
            button.hidden = count <= 1;
        }
        find('[data-action="previous-page"]').disabled = memory.list.page <= 1;
        find('[data-action="next-page"]').disabled = memory.list.page >= count;
    }

    async function openSource(sourceKey, selected, { force = false, fromShortcut = false } = {}) {
        const reading = ++sourceRead;
        const stillReading = () => !signal.aborted && shown && sourceRead === reading;
        let loaded;
        try {
            loaded = await common.json(state.routePath(base, sourceKey), { signal });
        } catch (error) {
            if (!stillReading()) return;
            const failure = await editor.problem(error);
            const text = failure.status === 404 ? 'That season or movie is no longer in your libraries.' : await common.errorMessage(error);
            if (fromShortcut && stillReading())
                await loadList();
            if (stillReading())
                common.status(find(detail ? '#userEditorStatus' : '#userPageStatus'), text, 'error');
            return;
        }
        if (!stillReading()) return;
        detail = loaded;
        showView('detail');
        showSourceHeading();
        if (fromShortcut)
            find('#userDialogTitle').focus();
        find('#userSourceRows').querySelectorAll('tr[data-source]').forEach(row => row.toggleAttribute('aria-current', row.dataset.source === sourceKey));
        // The user's default tracker first, then the order Settings lists them; open the one asked for, else one with a
        // correction, else the default.
        const linked = cache.saved?.ConnectedProviders ?? cache.saved?.connectedProviders ?? [];
        const first = common.trackerComparer(common.preferredTracker(cache.saved?.DefaultTracker, linked));
        detail.providers = [...(detail.providers ?? [])].sort((a, b) => first(a.provider, b.provider));
        const next = detail.providers.find(entry => entry.provider === selected) ?? detail.providers.find(entry => entry.personal) ?? detail.providers[0];
        await selectProvider(next?.provider ?? null, { force });
    }

    async function selectProvider(name, { force = false } = {}) {
        const changed = force || name !== provider;
        const reading = ++providerRead;
        const source = detail;
        const stillReading = () => !signal.aborted && shown && detail === source && providerRead === reading;
        provider = name;
        find('#userProviderTabs').replaceChildren(...(detail.providers ?? []).map(entry => {
            const tab = common.element('button', 'doki-provider-tab', common.providerName(entry.provider));
            tab.type = 'button';
            tab.setAttribute('role', 'tab');
            tab.dataset.provider = entry.provider;
            tab.setAttribute('aria-selected', String(entry.provider === provider));
            tab.tabIndex = entry.provider === provider ? 0 : -1;
            // A dot marks a tracker where your correction applies, as the admin's tabs mark a saved shared match.
            if (entry.personal) {
                const dot = common.element('span', 'doki-tab-dot');
                dot.append(common.element('span', 'doki-sr-only', ', your correction applies'));
                tab.append(dot);
            }
            return tab;
        }));
        const entry = current();
        // A draft belongs to one season and tracker: it goes when either changes, or when there is no tracker to show.
        if (changed || !entry) leaveEditor();
        find('#userProviderPanel').hidden = !entry;
        find('#userNoProviders').hidden = !!entry;
        if (!entry) return;
        find('#userResolutionBadge').textContent = state.effectiveBadge(entry);
        find('#userResolutionNote').textContent = entry.personal ? `Your correction, saved ${new Date(entry.personal.updatedUtc).toLocaleString()}.`
            : entry.shared ? `Saved by ${entry.shared.updatedBy}, ${new Date(entry.shared.updatedUtc).toLocaleString()}.`
                : 'Sync finds the entry itself.';
        find('#userStaleNotice').hidden = !entry.personal?.stale;
        find('#userConflictNotice').hidden = true;
        automatic = undefined;
        const back = find('[data-action="use-shared"]');
        back.hidden = !entry.personal;
        back.textContent = entry.shared ? 'Use the shared match' : 'Go back to automatic matching';
        say('');
        const correct = find('[data-action="correct"]');
        correct.disabled = !entry.personal && !entry.shared;
        hideMap(pageMap(), 'Loading episode map…');
        if (correct.disabled) {
            try {
                const result = await common.json(state.routePath(base, source.sourceKey, name, 'automatic'), { signal });
                if (!stillReading()) return;
                automatic = result;
            } catch (error) {
                const reason = await common.errorMessage(error);
                if (!stillReading()) return;
                automatic = { reason };
            }
            if (!automatic?.mapping)
                find('#userResolutionNote').textContent = `No episode map: ${state.automaticReason(automatic?.reason, { own: true })}.`;
            correct.disabled = false;
        }
        await previewPage();
    }

    // A correction starts from what applies now: the user's own, else the shared match, else what automatic matching finds.
    function startCorrection() {
        const entry = current();
        if (!entry) return;
        match = state.createEditor(entry.personal ? { revision: entry.personal.revision, mapping: entry.personal.mapping, note: entry.personal.note } : null);
        const start = entry.personal ? null : entry.shared?.mapping ?? automatic?.mapping;
        if (start) match = state.replaceDraft(match, start);
        opened = JSON.stringify(match.draft);
        showIncomplete = false;
        const name = common.providerName(provider);
        const heading = entry.personal ? `Edit your ${name} correction` : `Correct your ${name} match`;
        drawCrumbs([['Tracker matches', 'back-to-list'], [detail.title, 'back-to-season'], [heading]]);
        find('#userDialogTitle').textContent = heading;
        find('#userDialogSummary').textContent = 'Your correction applies to you alone, and is saved straight away.';
        find('#userConflictNotice').hidden = true;
        drawEditor();
        showView('editor');
        say('');
        find('#userMatchDialog .doki-dialog-body[data-view="editor"]').scrollTop = 0;
        find('#matchEditor input, #matchEditor button')?.focus();
        previewDraft();
    }

    // Back from the editor to the season.
    function cancelCorrection() {
        return afterLeave(false, () => {
            leaveEditor();
            find('[data-action="correct"]').focus();
            return true;
        });
    }

    // Drops the draft and shows the season again, saved or not.
    function leaveEditor() {
        match = null;
        showIncomplete = false;
        entryPicker.close();
        hideMap(draftMap(), '');
        find('#userDialogStatus').textContent = '';
        if (detail) {
            showView('detail');
            showSourceHeading();
        }
    }

    function showSourceHeading() {
        const episodes = detail.episodes ?? [];
        drawCrumbs([['Tracker matches', 'back-to-list'], [detail.title]]);
        find('#userDialogTitle').textContent = detail.title;
        find('#userDialogSummary').textContent = detail.kind === 'Movie' ? 'Movie' : `${episodes.length} ${episodes.length === 1 ? 'episode' : 'episodes'} in your library`;
    }

    // The dialog shows the season, or the editor in its place with a way back.
    function showView(name) {
        find('#userMatchDialog').querySelectorAll('[data-view]').forEach(node => { node.hidden = !node.dataset.view.split(' ').includes(name); });
    }

    function closeDialog({ force = false } = {}) {
        if (!shown) return;
        return afterLeave(force, () => {
            if (!shown) return;
            shown = false;
            sourceRead++;
            leaveEditor();
            detail = null;
            sourceOpener = null;
            if (find('#userMatchDialog').open) find('#userMatchDialog').close();
            if (listOpener?.isConnected) listOpener.focus();
            listOpener = null;
            // A sync may have run meanwhile, so the count is read again.
            countProblems();
        });
    }

    function drawEditor() {
        editor.renderEditor(find('#matchEditor'), match, visibleIssues(), { node: find('#entryPicker'), row: entryPicker.row });
        refreshChecks();
    }

    // A row just added is not wrong yet: blanks are only pointed out once the user tries to save.
    const visibleIssues = () => state.check(match.draft).filter(issue => showIncomplete || issue.rule !== 'input');

    // Runs on every keystroke: marks rows, lists what the server would refuse, and enables Save and Discard.
    function refreshChecks() {
        const issues = visibleIssues();
        editor.renderIssues(find('#matchEditor'), find('#editorIssues'), issues);
        // "Fix the problems" stops being true once the last one is fixed.
        if (!issues.length && fixPending) say('');
        // A preview of an older draft says so, rather than passing for this one.
        if (!draftMap().table.hidden) draftMap().note.textContent = 'Changed since this preview. Select Preview to update it.';
        updateButtons();
    }

    function updateButtons() {
        if (editing()) find('[data-action="save"]').disabled = !dirty();
    }

    const pageMap = () => ({ rows: find('#userEpisodeRows'), note: find('#userEpisodeMapNote'), table: find('#userEpisodeRows').closest('.doki-table-shell'), progress: find('#userProgress') });
    const draftMap = () => ({ rows: find('#userDraftRows'), note: find('#userDraftMapNote'), table: find('#userDraftRows').closest('.doki-table-shell'), progress: find('#userDraftProgress') });

    function hideMap(map, text) {
        mapReads.delete(map.rows);
        map.note.textContent = text;
        map.rows.replaceChildren();
        map.table.hidden = true;
        map.progress.replaceChildren();
    }

    // Asks the server where each episode goes under mapping, and draws it with the user's progress. Returns the preview, or null.
    async function drawMap(map, mapping, label) {
        map.note.textContent = 'Loading…';
        const request = {};
        mapReads.set(map.rows, request);
        const source = detail, reading = providerRead, draft = map.rows === find('#userDraftRows') ? match : null;
        const stillReading = () => !signal.aborted && shown && detail === source && providerRead === reading &&
            mapReads.get(map.rows) === request && (!draft || draft === match);
        let result;
        try {
            result = await common.json(state.routePath(base, detail.sourceKey, provider, 'preview'),
                { method: 'POST', body: { ranges: mapping.ranges, exceptions: mapping.exceptions }, signal });
        } catch (error) {
            const message = await common.errorMessage(error);
            if (stillReading()) hideMap(map, message);
            return null;
        }
        if (!stillReading()) return null;
        map.table.hidden = false;
        map.note.textContent = label;
        editor.renderEpisodeMap(map.rows, result.rows ?? [], { runs: state.episodeRuns, describe: state.describeRun, provider: common.providerName(provider), icon: common.icon });
        drawProgress(map.progress, result.progress);
        return result;
    }

    // The section shows what applies to the user now.
    async function previewPage() {
        const entry = current();
        const target = entry?.personal ? [entry.personal.mapping, 'Your correction:'] : entry?.shared ? [entry.shared.mapping, 'The shared match:']
            : automatic?.mapping ? [automatic.mapping, 'What automatic matching finds now:'] : null;
        if (!target) return hideMap(pageMap(), 'No episode map to show.');
        await drawMap(pageMap(), ...target);
    }

    // The dialog shows the draft.
    async function previewDraft() {
        if (!editing()) return;
        const map = draftMap();
        if (!match.draft.ranges.length && !match.draft.exceptions.length) return hideMap(map, 'Add a range to see where your episodes would go.');
        if (state.check(match.draft).length) return hideMap(map, 'Finish each row, with its episodes and an entry, to see where your episodes would go.');
        const result = await drawMap(map, state.toMapping(match.draft), dirty() ? 'Your draft, not saved yet:' : 'Your correction, as saved:');
        const issues = [...(result?.errors ?? []), ...(result?.warnings ?? [])];
        if (result && editing() && issues.length) say(issues.map(issue => issue.message).join(' '), result.errors?.length ? 'error' : '');
    }

    function drawProgress(container, progress) {
        if (!progress) return container.replaceChildren();
        const list = common.element('ul', 'doki-progress-list');
        list.append(...progress.map(entry => common.element('li', '', state.progressLine(entry, 'your'))));
        container.replaceChildren(common.element('p', 'doki-help', 'Your progress through this match:'), progress.length ? list : common.element('p', 'doki-help', 'Nothing watched yet.'));
    }

    // common.status takes the tone as given; 'error' and 'success' are the two it styles.
    // The editor speaks in its footer; the season, below its actions.
    // A success is a toast (common.toast); anything else stays in the status line where it applies.
    function say(text, tone = '') {
        fixPending = false;
        if (tone === 'success') {
            common.toast(text);
            text = '';
            tone = '';
        }
        common.status(find(editing() ? '#userDialogStatus' : '#userEditorStatus'), text, tone);
    }

    async function save() {
        showIncomplete = true;
        if (state.check(match.draft).length) {
            drawEditor();
            say('Fix the problems listed above, then save again.', 'error');
            fixPending = true;
            find('#matchEditor [data-invalid] input, #matchEditor [data-invalid] button')?.focus();
            return;
        }
        say('Saving…');
        find('[data-action="save"]').disabled = true;
        let saved;
        try {
            saved = await common.json(state.routePath(base, detail.sourceKey, provider), { method: 'PUT', body: state.saveRequest(match), signal });
        } catch (error) {
            if (signal.aborted) return;
            const failure = await editor.problem(error);
            const refused = state.saveFailure(failure.status, failure.body);
            if (refused.conflict != null) {
                match = state.markConflict(match, refused.conflict);
                find('#userConflictMessage').textContent = state.conflictMessage(refused.conflict, 'your correction');
                find('#userConflictNotice').hidden = false;
            }
            say(refused.message ?? `Not saved. ${await common.errorMessage(error)}`, 'error');
            updateButtons();
            return;
        }
        if (signal.aborted) return;
        section.ownerDocument.dispatchEvent(new Event('anidoki:progress-changed'));
        const warnings = (saved?.warnings ?? []).map(issue => issue.message);
        leaveEditor();
        await openSource(detail.sourceKey, provider, { force: true });
        say(['Saved your correction. Your next sync of this season uses it.', ...warnings].join(' '), warnings.length ? '' : 'success');
        loadList();
    }

    async function useShared() {
        const entry = current();
        if (!entry?.personal) return;
        const back = entry.shared ? 'the shared match' : 'automatic matching';
        if (!(await ask({ title: `Delete your ${common.providerName(provider)} correction?`, confirm: 'Delete correction', danger: true,
            message: `This season goes back to ${back}.` }))) return;
        try {
            await common.json(`${state.routePath(base, detail.sourceKey, provider)}?expectedRevision=${entry.personal.revision}`, { method: 'DELETE', signal });
        } catch (error) {
            if (signal.aborted) return;
            const failure = await editor.problem(error);
            // Reopening clears the editor's status, so the refusal is said after it.
            if (failure.status === 409) await openSource(detail.sourceKey, provider, { force: true });
            if (signal.aborted) return;
            say(failure.status === 409 ? 'Not deleted: your correction changed meanwhile. It is shown as it is now.' : `Not deleted. ${await common.errorMessage(error)}`, 'error');
            return;
        }
        if (signal.aborted) return;
        section.ownerDocument.dispatchEvent(new Event('anidoki:progress-changed'));
        await openSource(detail.sourceKey, provider, { force: true });
        say(`Deleted your correction. This season now uses ${back}.`, 'success');
        loadList();
    }

    function openPicker(row) {
        const target = [...match.draft.ranges, ...match.draft.exceptions].find(item => item.key === row)?.target;
        editor.placePicker(find('#matchEditor'), find('#entryPicker'), row);
        entryPicker.open(row, target?.title ?? detail.title.replace(/ · season \d+$/, ''));
    }

    guardSettingsForm(section, signal);
    bind();
    // A modal dialog would stay on top of the next page, and its draft would outlive it.
    signal.addEventListener('abort', () => { shown = false; match = null; if (find('#userMatchDialog').open) find('#userMatchDialog').close(); }, { once: true });
    await countProblems();
    if (signal.aborted) return;
    common.status(find('#matchesStatus'), '');
    const opener = find('[data-action="open-matches"]');
    opener.disabled = false;
    return sourceKey => openMatches(opener, sourceKey);
}
