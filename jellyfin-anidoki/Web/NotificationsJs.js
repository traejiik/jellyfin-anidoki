import { buildPresentation, createNotificationState, createVisibleTimer } from './notification-state.js';
import { buildManualMarkPresentation, createManualMarkState } from './manual-mark-state.js';
import { withUndo } from './outcome-lines.js';
import { guardPluginPagesEntry } from './plugin-pages-guard.js';
import { followThemeAccent, themeSurface } from './common.js';

// Independent from settings-page initialization; one runtime survives route changes.
const runtimeKey = '__anidokiNotifications';
// The progress popup's runtime (ProgressPopupJs.js), which Edit progress opens.
const popupKey = '__anidokiProgressPopup';
export function startNotifications(win = window, doc = document) {
    // Appends only what exists: a real element's append writes "null" as text.
    const append = (parent, child) => { if (child) parent.append(child); };
    function node(tag, className, text) {
        const element = doc.createElement(tag); element.className = className;
        if (text !== undefined) element.textContent = text;
        return element;
    }
    // The results: one row per tracker, the tracker in its own column, and each entry it wrote under the others. The icon is
    // CSS (data-icon) and is read out as the hidden word.
    function resultLines(lines) {
        const list = node('ul', 'doki-toast-lines');
        for (const line of lines) {
            const row = node('li', 'doki-toast-line'); row.dataset.tone = line.tone; row.dataset.icon = line.icon;
            const tracker = node('span', 'doki-toast-line-tracker');
            tracker.append(node('span', 'doki-sr-only', `${line.spoken}: `), node('span', 'doki-toast-line-name', line.tracker));
            const body = node('span', 'doki-toast-line-body');
            for (const entry of line.entries) {
                const block = node('span', 'doki-toast-entry');
                block.append(node('span', 'doki-toast-line-main', entry.entry || entry.text));
                for (const sub of [entry.entry && entry.text, entry.note]) if (sub) block.append(node('span', 'doki-toast-line-sub', sub));
                body.append(block);
            }
            row.append(tracker, body); list.append(row);
        }
        return list;
    }
    const spokenLines = lines => lines.map(line => [line.spoken, line.tracker, ...line.entries.flatMap(entry => [entry.entry, entry.text, entry.note])].filter(Boolean).join(', '));
    function label(presentation) {
        const element = node('div', 'doki-toast-label', presentation.heading);
        if (presentation.icon) element.dataset.icon = presentation.icon;
        return element;
    }
    // An action is an icon with its name as a tooltip; the name is also what assistive technology reads.
    function iconAction(tag, icon, name) {
        const action = node(tag, 'doki-toast-icon'); action.dataset.icon = icon; action.setAttribute('aria-label', name);
        if (tag === 'button') action.type = 'button';
        const tip = node('span', 'doki-toast-tip', name); tip.setAttribute('aria-hidden', 'true'); action.append(tip);
        return action;
    }
    // The row of actions under a toast or card: Undo, Edit progress, Tracking settings, each only where it applies.
    // `close` takes the toast or card away once an action has sent the viewer elsewhere.
    function actionRow({ undo, busy, itemId, edit, settings, close }) {
        const actions = node('div', 'doki-toast-actions');
        if (undo) {
            const button = iconAction('button', 'undo', busy ? 'Undoing…' : 'Undo'); button.disabled = busy;
            if (busy) button.setAttribute('aria-busy', 'true');
            button.addEventListener('click', undo, { signal: lifetime.signal }); actions.append(button);
        }
        if (edit) {
            const button = iconAction('button', 'pencil', 'Edit progress');
            button.addEventListener('click', () => { close(); openProgress(itemId); }, { signal: lifetime.signal }); actions.append(button);
        }
        if (settings) {
            // Plugin Pages' route to the viewer's settings, as AuthController links to it. Without data-plugin-pages, or the
            // progress popup would open in its place.
            const link = iconAction('a', 'gear', 'Tracking settings'); link.href = '#/userpluginsettings.html?pageUrl=/AniDoki/settings';
            // After the click, so the link is still on the page when the browser follows it.
            link.addEventListener('click', () => win.setTimeout(close, 0), { signal: lifetime.signal }); actions.append(link);
        }
        return actions.children.length ? actions : null;
    }
    // The progress popup for the played item, at its season. It loads beside the notifications; if it has not, the deep link
    // opens it when the page reloads, since pushing the URL alone opens nothing.
    function openProgress(itemId) {
        const popup = win[popupKey];
        if (typeof popup?.open === 'function') { popup.open(itemId); return; }
        const url = new URL(win.location.href); url.searchParams.set('anidoki', itemId); win.location.assign(url.toString());
    }
    // Phase 7 D8: undo the toast's or card's writes in one Edit operation, then show each entry's result.
    async function startUndo(operationId, targets, repaint) {
        const api = win.ApiClient, key = identity(api), current = undos.get(operationId);
        if (key !== userKey || current?.busy || current?.results || !targets.length) return;
        const record = { busy: true, version: (current?.version ?? 0) + 1, results: null, restored: new Map() };
        undos.set(operationId, record); repaint();
        const controller = new AbortController(); undoRequests.add(controller);
        const deadline = win.setTimeout(() => controller.abort(), 30000);
        const wait = ms => new Promise(resolve => win.setTimeout(resolve, ms));
        const keyOf = item => `${item.provider}:${item.targetId ?? item.entryId}`;
        let results;
        try {
            const headers = { Accept: 'application/json', 'Content-Type': 'application/json' }; api.setRequestHeaders(headers);
            const started = await win.fetch(api.getUrl('AniDoki/user/progress/undo'), { method: 'POST', headers, credentials: 'same-origin', signal: controller.signal,
                body: JSON.stringify({ operationId, targets }) });
            if (!started.ok) throw started;
            const body = await started.json();
            for (const item of body.restored ?? []) record.restored.set(keyOf(item), item);
            let outcome;
            do {
                await wait(1000);
                const read = await win.fetch(api.getUrl(`AniDoki/user/progress/undo/${body.operationId}`), { headers, credentials: 'same-origin', cache: 'no-store', signal: controller.signal });
                if (!read.ok) throw read;
                outcome = await read.json();
            } while (!outcome.finished && !controller.signal.aborted);
            results = new Map((outcome.results ?? []).map(item => [keyOf(item), item.result]));
        } catch {
            results = new Map();
        } finally {
            win.clearTimeout(deadline); undoRequests.delete(controller);
        }
        // Signed out, another user, or the runtime went away: nothing to show it to.
        if (stopped || identity(win.ApiClient) !== key || undos.get(operationId) !== record) return;
        // A target the undo never answered for could not be undone.
        for (const target of targets) if (!results.has(keyOf(target))) results.set(keyOf(target), 'Refused');
        record.busy = false; record.results = results; record.version += 1; repaint();
        if ([...results.values()].includes('Saved')) doc.dispatchEvent(new Event('anidoki:progress-changed'));
    }
    win[runtimeKey]?.dispose();
    const lifetime = new AbortController(), state = createNotificationState(), rendered = new Map();
    // Undo by operation: { busy, version, results, restored }, shared by a toast and the card of the same operation.
    const undos = new Map(), undoRequests = new Set();
    const manual = createManualMarkState(), manualRendered = new Map(), commands = new Map();
    let enrolled = false, manualUnavailable = false;
    const startedAt = Date.now();
    // displayMs: how long each notification stays, from the admin's setting in every events response (MessageTiming.cs).
    // hostWatch follows the theme's accent for the current host only.
    let displayMs = 6000, hostWatch = null;
    // From every events response: whether user pages are on (Edit progress opens the popup), and whether the settings page
    // has a route (Tracking settings needs Plugin Pages too).
    let userPages = false, settingsPage = false;
    let host, announcement, request, requestTimer, bootstrapTimer, pollTimer, renderTimer, userKey, blockedIdentity, failures = 0, stopped = false, suspended = false, ready = false, nativeVideoFullscreen = false, bootAttempts = 0, transitionUntil = 0;
    const clearToasts = () => {
        for (const entry of rendered.values()) entry.root.remove();
        state.clear(); rendered.clear();
        if (!manualRendered.size) { win.clearInterval(renderTimer); renderTimer = null; host?.remove(); host = null; announcement = null; }
    };
    const identity = api => api?.isLoggedIn?.() ? `${api.serverAddress()}:${api.getCurrentUserId()}:${api.deviceId?.()}:${api.accessToken?.()}` : '';
    function mount() {
        const full = doc.fullscreenElement ?? doc.webkitFullscreenElement;
        const unsupported = nativeVideoFullscreen || (full && ['VIDEO', 'AUDIO', 'IFRAME'].includes(full.tagName));
        if (host) { host.dataset.fullscreen = String(!!full); host.hidden = !!unsupported; if (!unsupported && host.parentElement !== (full ?? doc.body)) (full ?? doc.body).append(host); }
        for (const item of [...rendered.values(), ...manualRendered.values()]) unsupported ? item.timer.pause('fullscreen') : item.timer.resume('fullscreen');
    }
    function createHost() {
        host = node('div', 'anidoki doki-notification-host');
        hostWatch?.abort(); hostWatch = new AbortController();
        lifetime.signal.addEventListener('abort', () => hostWatch?.abort(), { once: true });
        followThemeAccent(host, hostWatch.signal, win);
        announcement = node('div', 'doki-sr-only'); announcement.setAttribute('role', 'status'); announcement.setAttribute('aria-live', 'polite'); announcement.setAttribute('aria-atomic', 'true');
        host.append(announcement); mount();
    }
    function dismiss(id) {
        const entry = rendered.get(id);
        if (entry?.root.contains(doc.activeElement)) {
            if (entry.previous?.isConnected && typeof entry.previous.focus === 'function') entry.previous.focus({ preventScroll: true });
        }
        entry?.root.remove(); rendered.delete(id); state.dismiss(id); render();
    }
    // Builds a playback toast's content, again whenever its Undo moves on. The card itself, its timer and its × stay.
    function paint(entry) {
        const { event, root, close, timer } = entry, undo = undos.get(event.operationId);
        const presentation = withUndo(buildPresentation(event), event.outcomes ?? [], event.sourceTitle, undo, { isMovie: Boolean(event.isMovie), userPages });
        if (!presentation) return;
        const focused = entry.content?.contains(doc.activeElement);
        const content = node('div', 'doki-toast-content');
        content.append(label(presentation), node('h2', 'doki-toast-title', presentation.title));
        if (presentation.detail) content.append(node('p', 'doki-toast-detail', presentation.detail));
        if (presentation.lines.length) content.append(resultLines(presentation.lines));
        if (presentation.note) content.append(node('p', 'doki-toast-detail', presentation.note));
        const repaint = () => { if (rendered.get(event.eventId) === entry) paint(entry); };
        append(content, actionRow({
            undo: presentation.undoTargets.length ? () => startUndo(event.operationId, presentation.undoTargets, repaint) : null,
            busy: Boolean(undo?.busy), itemId: event.sourceItemId, edit: presentation.editLink && userPages && Boolean(event.sourceItemId),
            settings: presentation.settingsLink && settingsPage, close: () => dismiss(event.eventId) }));
        entry.content?.remove(); root.insertBefore(content, close); entry.content = content;
        root.dataset.tone = presentation.tone;
        undo?.busy ? timer.pause('undo') : timer.resume('undo');
        if (focused && typeof close.focus === 'function') close.focus({ preventScroll: true });
        announcement.textContent = [presentation.heading, presentation.title, presentation.detail, ...spokenLines(presentation.lines), presentation.note].filter(Boolean).join('. ');
    }
    function render() {
        renderManual();
        if (!state.visible.length && !manualRendered.size) return;
        if (!host) createHost();
        for (const event of state.visible) {
            if (rendered.has(event.eventId)) continue;
            const presentation = buildPresentation(event); if (!presentation) continue;
            // The theme's own background behind the card, as the plugin's dialogs and popup take it.
            const root = themeSurface(node('section', 'doki-toast'), doc);
            const close = node('button', 'doki-toast-close', '×'); close.type = 'button'; close.setAttribute('aria-label', 'Dismiss tracker update');
            close.addEventListener('click', () => dismiss(event.eventId), { signal: lifetime.signal });
            const track = node('div', 'doki-toast-countdown'); track.setAttribute('aria-hidden', 'true'); const bar = node('div', 'doki-toast-countdown-fill'); track.append(bar);
            root.append(close, track);
            const duration = displayMs, timer = createVisibleTimer(undefined, duration); if (doc.hidden) timer.pause('hidden');
            root.addEventListener('mouseenter', () => timer.pause('hover'), { signal: lifetime.signal });
            root.addEventListener('mouseleave', () => timer.resume('hover'), { signal: lifetime.signal });
            root.addEventListener('focusin', () => timer.pause('focus'), { signal: lifetime.signal });
            root.addEventListener('focusout', event => { if (!root.contains(event.relatedTarget)) timer.resume('focus'); }, { signal: lifetime.signal });
            const entry = { root, close, timer, bar, duration, event, previous: doc.activeElement, content: null };
            rendered.set(event.eventId, entry);
            host.append(root); paint(entry);
        }
        const space = 2 - manualRendered.size;
        state.visible.forEach((event, index) => { const entry = rendered.get(event.eventId); if (entry) { entry.root.hidden = index >= space; index >= space ? entry.timer.pause('manual-priority') : entry.timer.resume('manual-priority'); } });
        // After the announcement: playback toasts newest first, then manual cards. Only what is out of place moves, because
        // moving an element blurs a focused button or link in it and its countdown would run on.
        const ordered = [...state.visible.map(event => rendered.get(event.eventId)), ...manualRendered.values()].filter(Boolean);
        const active = doc.activeElement;
        ordered.forEach(({ root }, index) => { const at = host.children[index + 1]; if (at !== root) host.insertBefore(root, at ?? null); });
        // A card that had to move loses focus with the move; give it back.
        if (active && doc.activeElement !== active && active.isConnected && host.contains(active) && typeof active.focus === 'function') active.focus({ preventScroll: true });
        mount();
        if (!renderTimer) renderTimer = win.setInterval(() => {
            if (identity(win.ApiClient) !== userKey) { resetIdentity(); return; }
            for (const [id, entry] of [...rendered]) {
                entry.bar.style.transform = `scaleX(${entry.timer.remaining() / entry.duration})`;
                if (entry.timer.remaining() <= 0) dismiss(id);
            }
            for (const [id, entry] of [...manualRendered]) {
                if (entry.bar) entry.bar.style.transform = `scaleX(${entry.timer.remaining() / entry.duration})`;
                if (entry.terminal && entry.timer.remaining() <= 0) { manual.hide(id); entry.root.remove(); manualRendered.delete(id); render(); }
            }
            if (!rendered.size && !manualRendered.size) { win.clearInterval(renderTimer); renderTimer = null; host?.remove(); host = null; }
        }, 100);
    }
    function renderManual() {
        const visible = manual.visible(), ids = new Set(visible.map(o => o.operationId));
        for (const [id, entry] of [...manualRendered]) if (!ids.has(id)) { entry.root.remove(); manualRendered.delete(id); }
        if (visible.length && !host) createHost();
        for (const operation of visible) {
            const id = operation.operationId, busy = commands.has(id), old = manualRendered.get(id), undo = undos.get(id), undoVersion = undo?.version ?? 0;
            if (old?.revision === operation.revision && old.busy === busy && old.undoVersion === undoVersion && old.userPages === userPages && old.settingsPage === settingsPage) continue;
            const focused = old?.root.contains(doc.activeElement); old?.root.remove();
            const p = withUndo(buildManualMarkPresentation(operation), operation.outcomes ?? [], operation.sourceTitle, undo, { userPages });
            const root = themeSurface(node('section', 'doki-toast doki-manual-toast'), doc), content = node('div', 'doki-toast-content');
            root.dataset.state = operation.state; root.dataset.tone = p.tone;
            const heading = label(p);
            if (p.spinner) { const spinner = node('span', 'doki-update-spinner'); spinner.setAttribute('aria-hidden','true'); heading.prepend(spinner); }
            content.append(heading, node('h2', 'doki-toast-title', operation.sourceTitle));
            if (operation.sourceEpisode != null || operation.episodeTitle) content.append(node('p','doki-toast-detail', [operation.sourceEpisode == null ? 'Episode number unavailable' : `Episode ${operation.sourceEpisode}`, operation.episodeTitle || 'Episode title unavailable'].join(' · ')));
            const detail = p.detail ? node('p', 'doki-toast-detail', p.detail) : null;
            if (detail && !p.detailAfterLines) content.append(detail);
            if (p.lines.length) content.append(resultLines(p.lines));
            if (detail && p.detailAfterLines) content.append(detail);
            const hide = () => { manual.hide(id); render(); };
            if (p.terminal) append(content, actionRow({
                undo: p.undoTargets.length ? () => startUndo(id, p.undoTargets, render) : null, busy: Boolean(undo?.busy),
                itemId: operation.sourceItemId, edit: p.editLink && userPages && Boolean(operation.sourceItemId), settings: p.settingsLink && settingsPage, close: hide }));
            if (operation.state === 'Pending') {
                // One decision: confirm. The × dismisses, so the card needs no second button for it.
                const actions = node('div','doki-toast-actions doki-toast-confirm');
                const button = node('button','doki-button doki-button-primary',p.confirmLabel); button.type='button'; button.dataset.icon='up'; button.disabled=busy || manualUnavailable;
                button.addEventListener('click',()=>command(operation,'confirm'),{signal:lifetime.signal}); actions.append(button); content.append(actions);
            }
            const close = node('button','doki-toast-close','×'); close.type='button'; close.disabled=busy;
            close.setAttribute('aria-label', ['Pending','Queued'].includes(operation.state) ? 'Dismiss tracker confirmation' : 'Close tracker update');
            close.addEventListener('click',()=>{ if(['Pending','Queued'].includes(operation.state)) command(operation,'dismiss'); else { manual.hide(id); render(); } },{signal:lifetime.signal});
            root.append(content,close);
            const kept = old?.terminal && p.terminal, duration = kept ? old.duration : displayMs, timer = kept ? old.timer : createVisibleTimer(undefined, duration);
            if (!p.terminal) timer.pause('active'); if(doc.hidden)timer.pause('hidden'); undo?.busy ? timer.pause('undo') : timer.resume('undo');
            let bar;
            if (p.terminal) {
                const track = node('div','doki-toast-countdown'); track.setAttribute('aria-hidden','true');
                bar = node('div','doki-toast-countdown-fill'); bar.style.transform = `scaleX(${timer.remaining() / duration})`;
                track.append(bar); root.append(track);
            }
            root.addEventListener('mouseenter',()=>timer.pause('hover'),{signal:lifetime.signal});root.addEventListener('mouseleave',()=>timer.resume('hover'),{signal:lifetime.signal});
            root.addEventListener('focusin',()=>timer.pause('focus'),{signal:lifetime.signal});root.addEventListener('focusout',e=>{if(!root.contains(e.relatedTarget))timer.resume('focus');},{signal:lifetime.signal});
            manualRendered.set(id,{root,timer,bar,duration,terminal:p.terminal,revision:operation.revision,busy,undoVersion,userPages,settingsPage});host.append(root);
            announcement.textContent = [p.heading,operation.sourceTitle,p.detail,...spokenLines(p.lines)].filter(Boolean).join('. ');
            if(focused && typeof close.focus==='function')close.focus({preventScroll:true});
        }
    }
    async function manualPoll(api, controller, key) {
        if (manualUnavailable) return;
        const headers = {Accept:'application/json'};api.setRequestHeaders(headers);
        if(!enrolled) {
            const result=await win.fetch(api.getUrl('AniDoki/user/manual-marks/capability'),{method:'POST',headers,credentials:'same-origin',signal:controller.signal});
            if(!result.ok) { if(result.status===404) {manualUnavailable=true;return;} throw result; }
            if(controller.signal.aborted || identity(win.ApiClient)!==key)return;
            enrolled=true;
        }
        const result=await win.fetch(api.getUrl('AniDoki/user/manual-marks'),{headers,credentials:'same-origin',cache:'no-store',signal:controller.signal});
        if(!result.ok)throw result;
        const snapshot=await result.json();if(controller.signal.aborted || identity(win.ApiClient)!==key)return;
        for(const operation of snapshot.operations ?? []) {
            const recent = Date.parse(operation.expiresUtc) - 120000 >= startedAt - 15000;
            if(manual.operations.has(operation.operationId) || ['Pending','Queued','Sending'].includes(operation.state) || recent)manual.upsert(operation);
        }
        render();
    }
    async function command(operation, action) {
        const api=win.ApiClient,key=identity(api);if(key!==userKey || commands.has(operation.operationId))return;
        const controller=new AbortController();commands.set(operation.operationId,controller);render();
        const timer=win.setTimeout(()=>controller.abort(),15000);
        const headers={Accept:'application/json','Content-Type':'application/json'};api.setRequestHeaders(headers);
        try {
            const result=await win.fetch(api.getUrl(`AniDoki/user/manual-marks/${operation.operationId}/${action}`),{method:'POST',headers,credentials:'same-origin',signal:controller.signal,body:JSON.stringify({expectedRevision:operation.revision})});
            const current=await result.json();if(identity(win.ApiClient)===key && current.operationId)manual.upsert(current);
        } catch {
            // Never repeat an uncertain confirm. The next authoritative snapshot
            // recovers Queued/Sending/terminal state using the same operation ID.
        } finally { win.clearTimeout(timer);if(commands.get(operation.operationId)===controller)commands.delete(operation.operationId);if(identity(win.ApiClient)===key){render();schedule(0);} }
    }
    function resetIdentity() {
        for(const command of commands.values())command.abort();commands.clear();manual.clear();
        for(const request of undoRequests)request.abort();undoRequests.clear();undos.clear();
        for(const entry of manualRendered.values())entry.root.remove();manualRendered.clear();enrolled=false;manualUnavailable=false;
        request?.abort(); win.clearTimeout(requestTimer); requestTimer = null; request = null; clearToasts(); state.cursor = null; userKey = ''; failures = 0;
    }
    function schedule(delay) { win.clearTimeout(pollTimer); if (!stopped && !suspended) pollTimer = win.setTimeout(poll, delay); }
    async function poll() {
        if (stopped || suspended || !ready || request) return;
        const api = win.ApiClient, key = identity(api);
        if (!key) { if (userKey) resetIdentity(); schedule(5000); return; }
        if (key === blockedIdentity) { schedule(5000); return; }
        if (key !== userKey) { resetIdentity(); userKey = key; blockedIdentity = null; }
        const controller = new AbortController(); request = controller;
        let timedOut = false;
        const requestTimeout = requestTimer = win.setTimeout(() => { timedOut = true; controller.abort(); }, 15000);
        try {
            // Jellyfin's legacy ajax wrapper ignores AbortSignal. Reuse its header
            // builder with native fetch, as the settings pages do.
            const headers = { Accept: 'application/json' }; api.setRequestHeaders(headers);
            const result = await win.fetch(api.getUrl('AniDoki/user/events', state.cursor ? { cursor: state.cursor } : {}), { method: 'GET', headers, credentials: 'same-origin', cache: 'no-store', signal: controller.signal });
            if (!result.ok) throw result;
            const response = await result.json();
            if (stopped || controller.signal.aborted || identity(win.ApiClient) !== key) return;
            state.receive(response); failures = 0; userPages = response.userPages === true; settingsPage = response.settingsPage === true;
            if (Number.isInteger(response.displaySeconds) && response.displaySeconds >= 2 && response.displaySeconds <= 30) displayMs = response.displaySeconds * 1000;
            if (response.events?.some(event => event.outcomes?.some(outcome => outcome.kind === 'Confirmed' && outcome.meaningfulChange)))
                doc.dispatchEvent(new Event('anidoki:progress-changed'));
            if (!response.enabled || response.reset) clearToasts();
            if (response.enabled) render();
            await manualPoll(api, controller, key);
        } catch (error) {
            if (stopped || (controller.signal.aborted && !timedOut)) return;
            const status = error?.status;
            if ([404, 410].includes(status)) { dispose(); return; }
            if ([401, 403].includes(status)) { resetIdentity(); blockedIdentity = key; }
            failures = Math.min(failures + 1, 3);
        } finally {
            win.clearTimeout(requestTimeout);
            if (requestTimer === requestTimeout) requestTimer = null;
            if (request === controller) request = null;
            const manualActive = [...manual.operations.values()].some(o=>['Pending','Queued','Sending'].includes(o.state));
            const delay = failures ? [5000, 10000, 30000][failures - 1] : manualActive ? 2000 : !state.enabled ? 5000 : doc.hidden ? 15000 : Date.now() < transitionUntil || [...doc.querySelectorAll('video')].some(video => !video.paused) ? 2000 : 5000;
            schedule(delay);
        }
    }
    function navigation() {
        if (identity(win.ApiClient) !== userKey) resetIdentity(); transitionUntil = Date.now() + 120000;
        schedule(0);
    }
    function dispose() {
        if (stopped) return; stopped = true; lifetime.abort(); for(const command of commands.values())command.abort();commands.clear(); for(const request of undoRequests)request.abort();undoRequests.clear();manual.clear();for(const entry of manualRendered.values())entry.root.remove();manualRendered.clear(); request?.abort(); win.clearTimeout(requestTimer); win.clearTimeout(bootstrapTimer); win.clearTimeout(pollTimer); win.clearInterval(renderTimer); clearToasts();
        doc.querySelector('[data-anidoki-notification-style]')?.remove();
        if (win[runtimeKey]?.dispose === dispose) delete win[runtimeKey];
    }
    function bootstrap() {
        if (stopped || suspended || ready) return;
        const api = win.ApiClient;
        if (!api?.getUrl || !doc.body) {
            if (++bootAttempts < 120) bootstrapTimer = win.setTimeout(bootstrap, 500);
            else dispose(); return;
        }
        win.clearTimeout(bootstrapTimer); bootstrapTimer = null;
        const style = node('link', ''); style.rel = 'stylesheet'; style.href = api.getUrl(`AniDoki/assets/v/${globalThis.anidokiAssetVersion ??= Date.now().toString(36)}/styles.css`); style.dataset.anidokiNotificationStyle = '';
        doc.head.append(style); ready = true; poll();
    }
    doc.addEventListener('viewshow', navigation, { signal: lifetime.signal });
    win.addEventListener('hashchange', navigation, { signal: lifetime.signal });
    doc.addEventListener('fullscreenchange', mount, { signal: lifetime.signal });
    doc.addEventListener('webkitfullscreenchange', mount, { signal: lifetime.signal });
    doc.addEventListener('webkitbeginfullscreen', () => { nativeVideoFullscreen = true; mount(); }, { capture: true, signal: lifetime.signal });
    doc.addEventListener('webkitendfullscreen', () => { nativeVideoFullscreen = false; mount(); }, { capture: true, signal: lifetime.signal });
    doc.addEventListener('visibilitychange', () => {
        for (const entry of [...rendered.values(), ...manualRendered.values()]) doc.hidden ? entry.timer.pause('hidden') : entry.timer.resume('hidden');
        schedule(0);
    }, { signal: lifetime.signal });
    win.addEventListener('pagehide', () => { suspended = true; request?.abort(); win.clearTimeout(requestTimer); win.clearTimeout(bootstrapTimer); win.clearTimeout(pollTimer); for (const entry of [...rendered.values(), ...manualRendered.values()]) entry.timer.pause('pagehide'); }, { signal: lifetime.signal });
    win.addEventListener('pageshow', () => { suspended = false; for (const entry of [...rendered.values(), ...manualRendered.values()]) entry.timer.resume('pagehide'); if (ready) schedule(0); else bootstrap(); }, { signal: lifetime.signal });
    win[runtimeKey] = { dispose }; bootstrap(); return win[runtimeKey];
}
if (typeof window !== 'undefined') {
    startNotifications();
    guardPluginPagesEntry();
    // The progress popup loads on its own, so a failure there never stops the notifications.
    import('./progress-popup.js').then(module => module.startProgressPopup()).catch(() => {});
}
