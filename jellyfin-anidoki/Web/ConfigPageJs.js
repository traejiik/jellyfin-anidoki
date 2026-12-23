// Same URL as common.assetUrl, which cannot be used before common.js loads.
const assetUrl = name => ApiClient.getUrl(`AniDoki/assets/v/${globalThis.anidokiAssetVersion ??= Date.now().toString(36)}/${name}`);

export default function (view) {
    let lifetime, saved, baseline, draft, users, parameters, selectedUser, busy = false, secretState = {}, storage;
    let common, state, history, activity, previewGeneration = 0, previewTimer, copiedTimer, localAddress = '';
    const root = view.querySelector('.anidoki');
    const find = selector => view.querySelector(selector);
    const connected = userId => (saved.UserConfig?.find(user => user.UserId === userId)?.UserApiAuth ?? []).map(auth => auth.Name);
    const dirty = () => baseline && state.changedValues(baseline, draft).length > 0;
    const updateDirty = () => {
        const changed = dirty(); find('.doki-save-bar').hidden = !changed;
        if (changed && !busy) common.status(find('#saveStatus'), 'Unsaved changes');
    };
    const setBusy = value => {
        busy = value;
        view.querySelectorAll('button, input, select').forEach(node => node.disabled = value || 'unavailable' in node.dataset);
        if (!value) find('#copyCallback').disabled = !find('#generalCallbackUrlInput').value;
    };
    const guard = async action => {
        if (busy) throw new Error('Wait for the current action to finish.');
        setBusy(true);
        try { return await action(); } finally { setBusy(false); }
    };

    view.addEventListener('viewhide', () => { lifetime?.abort(); clearTimeout(previewTimer); });
    view.addEventListener('viewshow', () => {
        lifetime?.abort(); lifetime = new AbortController();
        const signal = lifetime.signal;
        start(signal).catch(async error => {
            const message = common ? await common.errorMessage(error) : 'Could not load AniDōki resources. Reload to try again.';
            if (!signal.aborted) find('[data-page-status]').textContent = message;
        });
    });

    async function start(signal) {
        [common, state, history] = await Promise.all([
            import(assetUrl('common.js')),
            import(assetUrl('config-state.js')),
            import(assetUrl('history-state.js'))
        ]);
        if (signal.aborted) return;
        common.ensureStyles(); common.prepareStickyShell(root, signal); common.setTabs(common.TabGeneral, common.getTabs, view);
        common.status(find('[data-page-status]'), 'Loading settings…');
        if (!saved) {
            const result = await Promise.all([
                ApiClient.getPluginConfiguration(common.pluginId),
                ApiClient.getUsers(),
                common.json('AniDoki/parameters', { signal }),
                common.json('AniDoki/providerSecrets', { signal }),
                common.json('AniDoki/storage', { signal })
            ]);
            if (signal.aborted) return;
            [saved, users, parameters] = result;
            common.setToastSeconds(parameters?.toastSeconds);
            secretState = Object.fromEntries(result[3].map(item => [item.provider, item.hasSecret]));
            storage = result[4];
            const editable = structuredClone(saved);
            editable.ProviderApiAuth ??= [];
            for (const provider of common.providers) if (!editable.ProviderApiAuth.some(item => item.Name === provider.key)) editable.ProviderApiAuth.push({ Name: provider.key, ClientId: '' });
            editable.UserConfig ??= [];
            for (const user of users) if (!editable.UserConfig.some(item => item.UserId === user.Id)) editable.UserConfig.push({ UserId: user.Id, ...state.userPreferences() });
            baseline = state.createDraft(editable); draft = state.createDraft(baseline);
        }
        if (signal.aborted) return;
        find('#TemplateConfigForm').hidden = false;
        if (storage && !storage.available) common.status(find('[data-page-status]'), `Settings and tracker syncs are paused: ${storage.message}`, 'error');
        else common.status(find('[data-page-status]'), '');
        render(signal);
        loadActivity(signal);
        renderHistory(signal);
        root.addEventListener('input', event => {
            const field = event.target.dataset.field;
            if (field) {
                draft[field] = event.target.type === 'checkbox' ? event.target.checked : event.target.type === 'number' ? Number(event.target.value) : event.target.value;
                if (field === 'callbackUrl') schedulePreview(signal);
                // Phase 8 D8: the open user's toast switches show only while users set up their own notifications.
                if (field === 'AllowUserNotifications' && selectedUser) renderUser(signal);
                updateDirty();
            }
        }, { signal });
        find('#TemplateConfigForm').addEventListener('submit', event => { event.preventDefault(); save(signal); }, { signal });
        find('#discardChanges').addEventListener('click', () => { draft = state.createDraft(baseline); render(signal); }, { signal });
        find('#closeUserPanel').addEventListener('click', () => {
            const userId = selectedUser;
            selectedUser = undefined; find('#userPanel').hidden = true;
            const button = [...find('#userRows').querySelectorAll('button')].find(button => button.dataset.userId === userId);
            button?.setAttribute('aria-expanded', 'false'); button?.focus();
        }, { signal });
        find('#refreshAccounts').addEventListener('click', async () => {
            common.refreshFeedback(find('#accountsRefreshStatus'), false); common.status(find('#accountsStatus'), '');
            try {
                await guard(async () => {
                    saved = await ApiClient.getPluginConfiguration(common.pluginId);
                    if (!signal.aborted) { renderUsers(signal); if (selectedUser) renderUser(signal); common.refreshFeedback(find('#accountsRefreshStatus'), true); loadActivity(signal); }
                });
            } catch (error) {
                const message = await common.errorMessage(error);
                if (!signal.aborted) common.status(find('#accountsStatus'), message, 'error');
            }
        }, { signal });
        find('#useCurrent').addEventListener('click', () => fillAddress(ApiClient.serverAddress(), signal), { signal });
        find('#useLocal').addEventListener('click', () => fillAddress(localAddress, signal), { signal });
        loadLocalAddress(signal);
        find('#copyCallback').addEventListener('click', async () => {
            const copied = await common.copyInput(find('#generalCallbackUrlInput'));
            if (signal.aborted) return;
            if (!copied) { common.status(find('#addressStatus'), 'Could not copy. Select the callback and copy it manually.', 'error'); return; }
            common.status(find('#addressStatus'), 'Callback copied.', 'success');
            find('#copyCallback').textContent = 'Copied';
            clearTimeout(copiedTimer);
            copiedTimer = setTimeout(() => {
                find('#copyCallback').textContent = 'Copy';
                if (find('#generalCallbackUrlInput').value) common.status(find('#addressStatus'), 'Preview ready');
            }, 2000);
        }, { signal });
        find('#testAnimeListSaveLocation').addEventListener('click', async () => {
            const location = draft.animeListSaveLocation ?? '';
            if (!location.trim()) { common.status(find('#folderStatus'), 'Enter a folder first.', 'error'); return; }
            common.status(find('#folderStatus'), 'Testing folder…');
            try {
                await guard(async () => {
                    const result = await common.json(`AniDoki/testAnimeListSaveLocation?saveLocation=${encodeURIComponent(location)}`, { signal });
                    if (!signal.aborted) common.status(find('#folderStatus'), result || 'Folder is writable. Save changes to use it.', result ? 'error' : 'success');
                });
            } catch (error) {
                const message = await common.errorMessage(error);
                if (!signal.aborted) common.status(find('#folderStatus'), message, 'error');
            }
        }, { signal });
        bindAnimeLibraryHelp(signal);
        find('#dismissAnimeSeedNote').addEventListener('click', () => dismissSeedNote(signal), { signal });
        common.bindNavigation(root, signal); common.observeSaveBar(root, signal); common.bindDraftWarning(view, dirty, signal);
        setBusy(busy);
    }

    function fillAddress(address, signal) {
        draft.callbackUrl = address; find('#apiUrl').value = address; updateDirty(); schedulePreview(signal);
    }
    // A failed lookup only hides the row: the address can still be typed, and saving it blank still works.
    async function loadLocalAddress(signal) {
        try {
            const result = await common.json('AniDoki/callbackPreview', { signal });
            if (!signal.aborted) { localAddress = result.baseAddress; renderDetected(); }
        } catch { /* The row stays hidden. */ }
    }
    function renderDetected() {
        const trimmed = address => (address ?? '').trim().replace(/\/+$/, '');
        // A blank address means the server uses its local one.
        const inUse = trimmed(draft.callbackUrl) || trimmed(localAddress);
        for (const [id, address] of [['useCurrent', ApiClient.serverAddress()], ['useLocal', localAddress]]) {
            const used = Boolean(address) && trimmed(address) === inUse;
            find(`#${id}Value`).textContent = address;
            find(`#${id}InUse`).hidden = !used;
            find(`#${id}`).setAttribute('aria-pressed', String(used));
        }
        find('#useLocal').hidden = !localAddress;
    }
    function schedulePreview(signal) {
        clearTimeout(previewTimer); const generation = ++previewGeneration;
        renderDetected();
        find('#generalCallbackUrlInput').value = ''; find('#copyCallback').disabled = true; common.status(find('#addressStatus'), '');
        find('#addressCheck').removeAttribute('href'); find('#addressCheck').setAttribute('aria-disabled', 'true');
        previewTimer = setTimeout(async () => {
            try {
                const result = await common.json(`AniDoki/callbackPreview?address=${encodeURIComponent(draft.callbackUrl ?? '')}`, { signal });
                if (signal.aborted || generation !== previewGeneration) return;
                find('#apiUrl').setAttribute('aria-invalid', 'false');
                find('#generalCallbackUrlInput').value = result.callbackUrl;
                find('#copyCallback').disabled = busy;
                const marker = new URL(common.safeExternalUrl(result.baseAddress)); marker.pathname = marker.pathname.replace(/\/$/, '') + '/AniDoki/apiUrlTest';
                find('#addressCheck').href = marker.href; find('#addressCheck').removeAttribute('aria-disabled');
                common.status(find('#addressStatus'), 'Preview ready');
            } catch (error) {
                const message = await common.errorMessage(error);
                if (!signal.aborted && generation === previewGeneration) {
                    find('#apiUrl').setAttribute('aria-invalid', 'true');
                    common.status(find('#addressStatus'), message, 'error');
                }
            }
        }, 250);
        signal.addEventListener('abort', () => clearTimeout(previewTimer), { once: true });
    }

    function render(signal) {
        view.querySelectorAll('[data-field]').forEach(input => {
            const value = draft[input.dataset.field];
            if (input.type === 'checkbox') input.checked = value ?? false;
            else input.value = input.dataset.field === 'authenticationLinkExpireTimeMinutes' ? value || 1440 : value ?? '';
        });
        renderProviders(signal); renderAnimeLibraries(signal); renderDefaultThreshold(signal); renderDefaultSeekSettings(signal); renderMessageTimings(signal); renderUsers(signal); if (selectedUser) renderUser(signal);
        updateDirty(); schedulePreview(signal);
    }
    // The admin's default completion percentage; a change shows straight away as "(default)" in the open user's choices.
    function renderDefaultThreshold(signal) {
        const maxResumePct = parameters?.maxResumePct ?? 90;
        find('#defaultThreshold').replaceChildren(common.thresholdSetting({ server: true, value: draft.DefaultTrackerThresholdPercent ?? null, maxResumePct,
            choices: state.thresholdChoices(maxResumePct), signal,
            onChange: percent => { draft.DefaultTrackerThresholdPercent = percent; updateDirty(); if (selectedUser) renderUser(signal); } }));
    }
    // The defaults for skipped parts; a change shows straight away in the open user's choices, like the percentage's.
    const seekDefaults = () => ({ protection: draft.DefaultSeekProtection ?? 'Balanced', percent: draft.DefaultCustomSkipPercent ?? 20, recognise: draft.DefaultRecogniseSegments ?? true });
    function renderDefaultSeekSettings(signal) {
        find('#defaultSeekSettings').replaceChildren(...common.seekSettings({ server: true, value: seekDefaults(), signal,
            onChange: next => {
                Object.assign(draft, { DefaultSeekProtection: next.protection, DefaultCustomSkipPercent: next.percent, DefaultRecogniseSegments: next.recognise });
                updateDirty(); if (selectedUser) renderUser(signal);
            } }));
    }
    // How long confirmation toasts and tracker-update notifications stay (MessageTiming.cs), saved with the page.
    function renderMessageTimings(signal) {
        const rows = [
            ['ToastSeconds', 'Confirmations', 'Saved, deleted and linked messages on these settings and Matches pages.', 5],
            ['NotificationSeconds', 'Tracker updates', 'What each tracker did after playback or a watched mark, on every Jellyfin web page.', 6]
        ].map(([field, title, help, fallback]) => {
            const row = common.element('div', 'doki-setting-row');
            const text = common.element('div', 'doki-setting-text');
            const heading = common.element('strong', '', title); heading.id = `doki-${field}-title`;
            const note = common.element('span', 'doki-help', help); note.id = `doki-${field}-help`;
            text.append(heading, note);
            const select = common.element('select', 'doki-input doki-setting-select');
            select.id = `doki-${field}`; select.setAttribute('aria-labelledby', heading.id); select.setAttribute('aria-describedby', note.id);
            const choices = [3, 4, 5, 6, 8, 10, 15, 20, 30];
            select.append(...choices.map(seconds => {
                const option = common.element('option', '', `${seconds} seconds${seconds === fallback ? ' (default)' : ''}`);
                option.value = String(seconds);
                return option;
            }));
            select.value = String(choices.includes(draft[field]) ? draft[field] : fallback);
            select.disabled = busy;
            select.addEventListener('change', () => { draft[field] = Number(select.value); updateDirty(); }, { signal });
            row.append(text, select);
            return row;
        });
        find('#messageTimings').replaceChildren(...rows);
    }
    function renderProviders(signal) {
        const container = find('#providerCards'); container.replaceChildren();
        const savedTone = provider => {
            const stored = baseline.ProviderApiAuth.find(item => item.Name === provider.key);
            return state.providerStatus(provider.key, { clientId: stored?.ClientId, hasSecret: Boolean(secretState[provider.key]), appName: baseline.shikimoriAppName }).tone;
        };
        for (const provider of state.orderByReadiness(common.providers, savedTone)) {
            const record = draft.ProviderApiAuth.find(item => item.Name === provider.key);
            const savedRecord = baseline.ProviderApiAuth.find(item => item.Name === provider.key);
            const row = common.element('details', 'doki-provider');
            const summary = common.element('summary');
            const badge = common.element('span', 'doki-badge');
            const refreshBadge = () => {
                const unsaved = ['ClientId', 'ClientSecret', 'ClearClientSecret'].some(field => record[field] !== savedRecord?.[field]) || provider.key === 'Shikimori' && ['shikimoriAppName', 'shikimoriDomain'].some(field => draft[field] !== baseline[field]);
                const hasSecret = Boolean(record.ClientSecret) || (secretState[provider.key] && !record.ClearClientSecret);
                const readiness = state.providerStatus(provider.key, { clientId: record.ClientId, hasSecret, appName: draft.shikimoriAppName, unsaved });
                badge.dataset.tone = readiness.tone;
                badge.replaceChildren(readiness.text);
                // The space keeps the spoken text "Missing secret · Unsaved"; the flex gap does the visual spacing.
                if (readiness.unsaved) badge.append(' ', common.element('span', 'doki-badge-unsaved', '· Unsaved'));
            };
            refreshBadge();
            summary.append(common.providerIcon(provider), common.element('span', 'doki-provider-title', provider.name), badge); row.append(summary);
            const body = common.element('div', 'doki-provider-body');
            if (['Kitsu', 'Annict'].includes(provider.key)) {
                body.append(common.element('p', 'doki-help', provider.key === 'Kitsu' ? 'Kitsu does not need a server-wide OAuth app. Select a user below to sign in with their Kitsu email and password.' : 'Annict uses a personal access token. Select the intended user below to link it; tokens are never copied to another user.'));
            } else {
                const grid = common.element('div', 'doki-grid');
                const idRoot = common.element('div', 'doki-field');
                const idLabel = common.element('label', '', 'Client ID');
                const idInput = common.element('input', 'doki-input doki-mono');
                idInput.type = 'text';
                idInput.value = record.ClientId;
                idInput.autocomplete = 'off';
                idInput.id = `doki-${provider.key}-ClientId`;
                idLabel.htmlFor = idInput.id;
                idInput.addEventListener('input', () => { record.ClientId = idInput.value; refreshBadge(); updateDirty(); }, { signal });
                idRoot.append(idLabel, idInput);
                grid.append(idRoot);

                const secretRoot = common.element('div', 'doki-field');
                const secretLabel = common.element('label', '', 'Client secret');
                const input = common.element('input', 'doki-input doki-mono');
                input.type = 'password';
                input.value = record.ClientSecret;
                input.autocomplete = 'off';
                input.id = `doki-${provider.key}-ClientSecret`;
                secretLabel.htmlFor = input.id;
                const footer = common.element('div', 'doki-field-footer');
                const clear = common.element('button', 'doki-button doki-button-quiet', 'Clear secret');
                clear.type = 'button';
                clear.setAttribute('aria-label', `Clear ${provider.name} secret`);
                const confirmation = common.element('div', 'doki-clear-confirm');
                confirmation.hidden = true;
                confirmation.id = `doki-${provider.key}-clear-confirm`;
                clear.setAttribute('aria-controls', confirmation.id);
                clear.setAttribute('aria-expanded', 'false');
                const placeholder = () => {
                    input.placeholder = record.ClearClientSecret ? 'Secret will be cleared when you save' : secretState[provider.key] ? 'Secret saved · leave blank to keep' : '';
                };
                const showClear = () => { clear.hidden = record.ClearClientSecret || !(input.value || secretState[provider.key]); };
                input.addEventListener('input', () => {
                    record.ClientSecret = input.value;
                    record.ClearClientSecret = false;
                    placeholder();
                    showClear();
                    refreshBadge();
                    updateDirty();
                }, { signal });
                confirmation.append(common.element('p', 'doki-help', `Clear the ${provider.name} secret when you save changes?`));
                const actions = common.element('div', 'doki-actions');
                const confirm = common.element('button', 'doki-button', 'Confirm clear');
                confirm.type = 'button';
                confirm.setAttribute('aria-label', `Confirm clear ${provider.name} secret`);
                confirm.addEventListener('click', () => {
                    input.value = '';
                    record.ClientSecret = '';
                    record.ClearClientSecret = Boolean(secretState[provider.key]);
                    confirmation.hidden = true;
                    clear.setAttribute('aria-expanded', 'false');
                    placeholder();
                    showClear();
                    refreshBadge();
                    updateDirty();
                    input.focus();
                }, { signal });
                const keep = common.element('button', 'doki-button', 'Keep secret');
                keep.type = 'button';
                keep.addEventListener('click', () => { confirmation.hidden = true; clear.setAttribute('aria-expanded', 'false'); clear.focus(); }, { signal });
                actions.append(confirm, keep);
                confirmation.append(actions);
                clear.addEventListener('click', () => { confirmation.hidden = false; clear.setAttribute('aria-expanded', 'true'); keep.focus(); }, { signal });
                footer.append(clear);
                placeholder();
                showClear();
                secretRoot.append(secretLabel, common.secretInput(input, provider.name, signal), footer, confirmation);
                grid.append(secretRoot);
                body.append(grid);
                if (provider.key === 'Shikimori') {
                    for (const [field, title] of [['shikimoriAppName', 'App name (User-Agent)'], ['shikimoriDomain', 'Shikimori domain']]) {
                        const label = common.element('label', 'doki-field', title); const input = common.element('input', 'doki-input'); input.dataset.field = field; input.value = draft[field] ?? ''; label.append(input); body.append(label);
                        input.addEventListener('input', () => { draft[field] = input.value; refreshBadge(); }, { signal });
                    }
                }
                if (provider.key === 'Simkl') {
                    const label = common.element('label', 'doki-check'); const input = common.element('input', 'doki-switch'); input.type = 'checkbox'; input.setAttribute('role', 'switch'); input.dataset.field = 'simklUpdateAll'; input.checked = draft.simklUpdateAll ?? false; label.append(input, common.element('span', '', 'Update all Simkl episodes up to the current point')); body.append(label);
                }
            }
            row.append(body); container.append(row);
            row.addEventListener('toggle', () => { if (row.open) container.querySelectorAll('details').forEach(item => { if (item !== row) item.open = false; }); }, { signal });
        }
    }
    function renderAnimeLibraries(signal, focus) {
        const container = find('#animeLibraries'); container.replaceChildren();
        const libraries = state.animeLibraryChoices(parameters.libraries);
        const chosen = (draft.AnimeLibraries ?? []).length > 0;
        for (const library of libraries) {
            const mode = state.animeLibraryMode(draft.AnimeLibraries, library.Id);
            const row = common.element('li', 'doki-anime-row'); row.dataset.mode = mode || 'unset';
            const name = common.element('div', 'doki-anime-name');
            const chosenBy = state.seededLibraryNames(draft.AnimeLibrarySeeds, library.Id);
            const kind = !chosen ? `${library.kind} · not chosen yet` : mode === 'Off' ? `${library.kind} · not scanned`
                : chosenBy ? `${library.kind} · chosen by ${chosenBy}` : library.kind;
            name.append(common.element('strong', '', library.Name), common.element('span', 'doki-anime-kind', kind));
            const group = common.element('fieldset', 'doki-segmented'); group.append(common.element('legend', 'doki-sr-only', `Mode for ${library.Name}`));
            for (const value of state.animeLibraryModes) {
                const label = common.element('label'); const input = common.element('input', 'doki-sr-only');
                input.type = 'radio'; input.name = `anime-library-${library.Id}`; input.value = value; input.checked = mode === value; input.disabled = busy;
                input.addEventListener('change', () => {
                    draft.AnimeLibraries = state.withAnimeLibraryMode(draft.AnimeLibraries, library.Id, value);
                    // A choice of the admin's own settles the note about seeded libraries when it is saved.
                    draft.AnimeLibrarySeeds = [];
                    renderAnimeLibraries(signal, input.name); updateDirty();
                }, { signal });
                label.append(input, common.element('span', '', value)); group.append(label);
            }
            row.append(name, group); container.append(row);
        }
        if (!libraries.length) container.append(common.element('li', 'doki-anime-row doki-help', 'No library holds shows or movies yet.'));
        find('#animeLibrariesSummary').textContent = state.describeAnimeLibraries(draft.AnimeLibraries, libraries);
        renderAnimeLibrariesHint();
        // Choosing the first mode turns every other library Off, so the whole list redraws; keep focus on the group just used.
        if (focus) container.querySelector(`input[name="${focus}"]:checked`)?.focus();
    }
    // The hint is about the saved choice: the note about seeded libraries until the admin saves a choice or dismisses it
    // (D9), the notice that every library is scanned while none is chosen, and otherwise the info line.
    function renderAnimeLibrariesHint() {
        const seeded = (baseline.AnimeLibrarySeeds ?? []).length > 0, chosen = (baseline.AnimeLibraries ?? []).length > 0;
        find('#animeLibrariesHint').dataset.state = seeded || !chosen ? 'notice' : 'info';
        find('#animeLibrariesHintTitle').textContent = seeded ? 'Set from your users’ earlier choices' : 'Choose how each library is tracked';
        find('#animeLibrariesHintBody').textContent = seeded
            ? 'Users no longer pick libraries themselves. Every library a user had chosen is now Dedicated; the rest are Off. Check the list, then save or dismiss this note.'
            : 'No library is chosen yet, so every library is scanned as Dedicated. Choose a mode for each and save to narrow it.';
        find('#animeLibrariesHintActions').hidden = !seeded;
    }
    async function dismissSeedNote(signal) {
        try {
            await guard(async () => {
                await common.request('AniDoki/animeLibraries/dismissSeedNote', { method: 'POST', signal });
                if (signal.aborted) return;
                saved.AnimeLibrarySeeds = []; baseline.AnimeLibrarySeeds = []; draft.AnimeLibrarySeeds = [];
                renderAnimeLibraries(signal); updateDirty();
            });
        } catch (error) {
            const message = await common.errorMessage(error);
            if (!signal.aborted) common.status(find('[data-page-status]'), message, 'error');
        }
    }
    // The mode explanation opens beside its line: click toggles it, Escape or a click elsewhere closes it.
    function bindAnimeLibraryHelp(signal) {
        const hint = find('#animeLibrariesHint'), button = find('#animeLibrariesHelp'), tip = find('#animeLibrariesTip');
        const show = open => { tip.hidden = !open; button.setAttribute('aria-expanded', String(open)); };
        button.addEventListener('click', () => show(tip.hidden), { signal });
        hint.addEventListener('keydown', event => { if (event.key === 'Escape' && !tip.hidden) { show(false); button.focus(); } }, { signal });
        root.addEventListener('click', event => { if (!tip.hidden && !hint.contains(event.target)) show(false); }, { signal });
    }
    // Each user's last update and attention, from AniDoki/users/activity. Until it loads, or if it fails, the cells stay empty.
    async function loadActivity(signal) {
        try {
            const list = await common.json('AniDoki/users/activity', { signal });
            if (signal.aborted) return;
            activity = Object.fromEntries(list.map(item => [item.userId, item]));
            renderUsers(signal); if (selectedUser) renderAccountRows(users.find(item => item.Id === selectedUser), signal);
        } catch { /* The table and rows work without it. */ }
    }
    const trackerActivity = (userId, provider) => activity?.[userId]?.trackers?.find(item => item.provider === provider);
    function renderUsers(signal) {
        find('#userRows').replaceChildren();
        find('#configurationSummary').replaceChildren(common.linkedUsersBadge(users, saved.UserConfig));
        if (!users.length) { const row = common.element('tr'); const cell = common.element('td', 'doki-help', 'No Jellyfin users found.'); cell.colSpan = 4; row.append(cell); find('#userRows').append(row); }
        for (const user of users) {
            const row = common.element('tr'); const title = common.element('td'); title.append(common.element('strong', '', user.Name));
            const providers = connected(user.Id);
            const linked = common.element('td', 'doki-muted');
            linked.append(common.element('span', 'doki-linked-list', providers.map(common.providerName).join(', ') || 'No linked accounts'));
            for (const provider of providers) {
                const text = history.attentionText(provider, trackerActivity(user.Id, provider)?.attention, { surface: 'table' });
                if (!text) continue;
                const line = common.element('span', 'doki-status doki-table-attention'); common.statusWithIcon(line, text, 'attention', 'triangle'); linked.append(line);
            }
            const last = common.element('td', 'doki-last-update');
            if (!providers.length) last.classList.add('doki-last-update-none');
            if (activity) last.append(common.element('span', 'doki-last-update-label', 'Last update '), common.element('span', '', history.lastUpdateCell(activity[user.Id]?.lastUpdateUtc, providers.length > 0)));
            const actions = common.element('td');
            const button = common.element('button', 'doki-button doki-icon-button'); button.append(common.icon('pencil')); button.type = 'button'; button.dataset.userId = user.Id; button.title = `Edit ${user.Name} tracking settings`; button.setAttribute('aria-label', `Manage ${user.Name}`); button.setAttribute('aria-controls', 'userPanel'); button.setAttribute('aria-expanded', String(selectedUser === user.Id));
            button.addEventListener('click', () => { selectedUser = user.Id; renderUser(signal); find('#userPanel').scrollIntoView({ block: 'start' }); find('#selectedUserName').focus({ preventScroll: true }); }, { signal });
            actions.append(button); row.append(title, linked, last, actions); find('#userRows').append(row);
        }
    }
    function renderAccountRows(user, signal) {
        if (!user) return;
        const summaries = activity ? Object.fromEntries(connected(user.Id).map(provider => {
            const tracker = trackerActivity(user.Id, provider), attention = tracker?.attention;
            return [provider, {
                lastUpdate: history.lastUpdateLine(tracker?.lastUpdateUtc),
                attention: history.attentionText(provider, attention, { surface: 'admin', userName: user.Name }),
                replaceToken: provider === 'Annict' && attention?.kind === 'SignInRejected'
            }];
        })) : {};
        common.renderAccounts(find('#userAccounts'), { linked: connected(user.Id), visible: common.providers.map(item => item.key), admin: true, userName: user.Name, summaries,
            action: (kind, provider, credentials) => accountAction(user.Id, kind, provider, credentials, signal) }, signal);
    }
    // The History section: every user's updates, or one user's from the filter. Loaded once with the page.
    function renderHistory(signal) {
        const filter = find('#historyUser');
        // Jellyfin's user IDs come without dashes, the history's with them.
        const key = id => String(id ?? '').replaceAll('-', '').toLowerCase();
        const names = new Map(users.map(user => [key(user.Id), user.Name]));
        const option = (label, value) => { const node = common.element('option', '', label); node.value = value; return node; };
        filter.replaceChildren(option('All users', ''), ...[...users].sort((a, b) => a.Name.localeCompare(b.Name)).map(user => option(user.Name, user.Id)));
        let lifetime;
        const show = () => {
            lifetime?.abort(); lifetime = new AbortController();
            const scoped = AbortSignal.any([signal, lifetime.signal]), user = filter.value;
            import(common.assetUrl('history.js')).then(table => {
                if (!scoped.aborted) table.default(find('#adminHistory'), { own: false, userName: id => names.get(key(id)) ?? 'Removed user',
                    load: (offset, limit) => common.json(`AniDoki/users/history?${user ? `user=${user}&` : ''}offset=${offset}&limit=${limit}`, { signal: scoped }) }, common, scoped);
            }).catch(async error => {
                if (scoped.aborted) return;
                const line = common.element('p', 'doki-status'); common.status(line, await common.errorMessage(error), 'error'); find('#adminHistory').replaceChildren(line);
            });
        };
        filter.addEventListener('change', show, { signal });
        show();
    }
    function renderUser(signal) {
        const user = users.find(item => item.Id === selectedUser); if (!user) return;
        const prefs = draft.UserConfig.find(item => item.UserId === selectedUser);
        find('#userPanel').hidden = false; find('#selectedUserName').textContent = user.Name;
        find('#userRows').querySelectorAll('button').forEach(button => button.setAttribute('aria-expanded', String(button.dataset.userId === selectedUser)));
        renderAccountRows(user, signal);
        const maxResumePct = parameters?.maxResumePct ?? 90;
        find('#userPreferences').replaceChildren(common.thresholdSetting({ value: prefs.TrackerThresholdPercent, maxResumePct, userName: user.Name, signal,
            serverDefault: draft.DefaultTrackerThresholdPercent ?? null,
            choices: state.thresholdChoices(maxResumePct), fallsBack: state.thresholdFallsBack(prefs.TrackerThresholdPercent, maxResumePct),
            onChange: percent => { prefs.TrackerThresholdPercent = percent; updateDirty(); } }));
        const seek = common.element('div', 'doki-seek-settings');
        seek.append(...common.seekSettings({ userName: user.Name, defaults: seekDefaults(), signal,
            value: { protection: prefs.SeekProtection, percent: prefs.CustomSkipPercent, recognise: prefs.RecogniseSegments },
            onChange: next => { Object.assign(prefs, { SeekProtection: next.protection, CustomSkipPercent: next.percent, RecogniseSegments: next.recognise }); updateDirty(); } }));
        find('#userPreferences').append(seek);
        const nested = {};
        for (const [field, title, help] of [['PlanToWatchOnly', 'Only update anime on Plan to watch', 'Limit changes to titles already on the user’s plan-to-watch list.'], ['AddUnlistedAnime', 'Also add anime that isn’t on their list', 'A title they watch that isn’t on their list at all is added as Watching. Titles already on another list are still left alone.'], ['RewatchCompleted', 'Rewatch completed anime', 'Automatically treat completed titles as rewatches. Simkl and Annict do not support this option.'], ['ShowLogNotifications', 'Show tracker update toasts', 'Show confirmed updates after playback stops in the originating Jellyfin web session. Requires compatible File Transformation and a web refresh.'], ['ShowAttentionNotifications', 'Also tell them when a tracker wasn’t updated', 'Show a toast when an update was skipped, failed or found no match.']]) {
            const label = common.element('label', ['AddUnlistedAnime', 'ShowAttentionNotifications'].includes(field) ? 'doki-check doki-check-nested' : 'doki-check'); const input = common.element('input', 'doki-switch'); input.type = 'checkbox'; input.setAttribute('role', 'switch'); input.checked = prefs[field];
            input.addEventListener('change', () => { prefs[field] = input.checked; nest(); updateDirty(); }, { signal });
            const text = common.element('span'); text.append(common.element('strong', '', title), common.element('span', 'doki-help', help)); label.append(input, text); find('#userPreferences').append(label);
            nested[field] = label;
        }
        // Adding unlisted anime only applies with Plan to watch only on, so it is hidden otherwise; the not-updated toasts only
        // with toasts on, so their switch is disabled otherwise. Both keep their value. While the admin manages notifications
        // (Phase 8 D8) the user's toast switches do nothing, so they are hidden; their values are kept.
        function nest() {
            nested.AddUnlistedAnime.hidden = !prefs.PlanToWatchOnly; common.setAvailable(nested.ShowAttentionNotifications.children[0], prefs.ShowLogNotifications);
            nested.ShowLogNotifications.hidden = nested.ShowAttentionNotifications.hidden = !state.usersChooseNotifications(draft);
        }
        nest();
    }
    async function accountAction(userId, kind, provider, credentials, signal) {
        return guard(async () => {
            let response;
            if (kind === 'test') {
                response = await common.json(`AniDoki/user?apiName=${provider}&user=${userId}`, { signal });
                return { message: response?.name || response?.Name ? `Connection verified for ${response.name ?? response.Name}.` : 'Connection verified.' };
            }
            if (kind === 'disconnect') await common.request(`AniDoki/deauthenticate?apiName=${provider}&user=${userId}`, { method: 'POST', signal });
            else if (provider === 'Kitsu') await common.request('AniDoki/passwordGrant', { method: 'POST', body: { Provider: provider, User: userId, ...credentials }, signal });
            else if (provider === 'Annict') await common.request(`AniDoki/annictToken?user=${userId}`, { method: 'POST', body: credentials, signal });
            else {
                const changed = state.changedValues(baseline, draft).some(change => change.group === 'provider' && change.id === provider || provider === 'Shikimori' && ['shikimoriAppName', 'shikimoriDomain'].includes(change.field) || change.field === 'callbackUrl');
                if (changed) throw new Error('Save the provider app and callback address changes before linking. Other edits are not saved by Link.');
                response = await common.json(`AniDoki/authorize?provider=${provider}&user=${userId}`, { signal });
                return { authorizationUrl: response };
            }
            saved = await ApiClient.getPluginConfiguration(common.pluginId);
            const message = kind === 'disconnect' ? `${common.providerName(provider)} disconnected.` : 'Account linked. Preference drafts are still unsaved.';
            if (!signal.aborted) { renderUsers(signal); renderUser(signal); common.status(find('#accountsStatus'), ''); common.toast(message); loadActivity(signal); }
            return { message };
        });
    }
    async function save(signal) {
        if (busy || !dirty()) return;
        try {
            const expiry = draft.authenticationLinkExpireTimeMinutes;
            if (expiry !== baseline.authenticationLinkExpireTimeMinutes && (!Number.isSafeInteger(expiry) || expiry < 1)) throw new Error('Authentication expiry must be a positive whole number of minutes.');
            await guard(async () => {
                // Jellyfin's own route saves the configuration, so ask first whether this page is the server's build.
                await common.request('AniDoki/page/check', { method: 'POST', signal });
                await common.json(`AniDoki/callbackPreview?address=${encodeURIComponent(draft.callbackUrl ?? '')}`, { signal });
                const latest = await ApiClient.getPluginConfiguration(common.pluginId);
                const merged = state.mergeChanges(latest, baseline, draft);
                if (merged.conflicts.length) throw new Error(`Changed on the server: ${merged.conflicts.join(', ')}. Your edits are retained. Reload to review the current values before saving.`);
                common.status(find('#saveStatus'), 'Saving…');
                const posted = state.withoutSecrets(merged.value);
                await ApiClient.updatePluginConfiguration(common.pluginId, posted);
                // After the configuration: the endpoint creates a provider record the posted configuration may lack.
                for (const change of state.secretChanges(draft)) {
                    const result = await common.json('AniDoki/providerSecret', { method: 'POST', body: change, signal });
                    secretState[result.provider] = result.hasSecret;
                }
                saved = posted;
                baseline = state.createDraft(posted);
                // Retain zero-field drafts for users/providers that have never been saved.
                for (const item of draft.ProviderApiAuth) if (!baseline.ProviderApiAuth.some(p => p.Name === item.Name)) baseline.ProviderApiAuth.push(structuredClone(item));
                for (const item of draft.UserConfig) if (!baseline.UserConfig.some(u => u.UserId === item.UserId)) baseline.UserConfig.push(structuredClone(item));
                for (const item of baseline.ProviderApiAuth) {
                    item.ClientSecret = '';
                    item.ClearClientSecret = false;
                }
                draft = state.createDraft(baseline);
                common.setToastSeconds(posted.ToastSeconds);
                if (!signal.aborted) { render(signal); common.status(find('[data-page-status]'), ''); common.toast('Settings saved.'); }
            });
        } catch (error) {
            const message = await common.errorMessage(error);
            if (!signal.aborted) common.status(find('#saveStatus'), message, 'error');
        }
    }
}
