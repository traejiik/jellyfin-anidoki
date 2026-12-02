import { buildPresentation, createNotificationState, createVisibleTimer } from './notification-state.js';
import { buildManualMarkPresentation, createManualMarkState } from './manual-mark-state.js';
import { guardPluginPagesEntry } from './plugin-pages-guard.js';
import { followThemeAccent, themeSurface } from './common.js';

// Independent from settings-page initialization; one runtime survives route changes.
const runtimeKey = '__anidokiNotifications';
export function startNotifications(win = window, doc = document) {
    function node(tag, className, text) {
        const element = doc.createElement(tag); element.className = className;
        if (text !== undefined) element.textContent = text;
        return element;
    }
    // The results box: one row per tracker result. The icon is CSS (data-icon) and is read out as the hidden word.
    function resultLines(lines) {
        const list = node('ul', 'doki-toast-lines');
        for (const line of lines) {
            const row = node('li', 'doki-toast-line'); row.dataset.tone = line.tone; row.dataset.icon = line.icon;
            const body = node('span', 'doki-toast-line-body');
            body.append(node('span', 'doki-sr-only', `${line.spoken}: `), node('span', 'doki-toast-line-main', line.entry || line.text));
            for (const sub of [line.entry && line.text, line.note]) if (sub) body.append(node('span', 'doki-toast-line-sub', sub));
            row.append(body); list.append(row);
        }
        return list;
    }
    const spokenLines = lines => lines.map(line => [line.spoken, line.entry, line.text, line.note].filter(Boolean).join(', '));
    function label(presentation) {
        const element = node('div', 'doki-toast-label', presentation.heading);
        if (presentation.icon) element.dataset.icon = presentation.icon;
        return element;
    }
    // Plugin Pages' route to the viewer's settings, as AuthController links to it. Without data-plugin-pages, or the
    // progress popup would open in its place.
    function settingsActions(close) {
        const actions = node('div', 'doki-toast-actions'), link = node('a', 'doki-button', 'Tracking settings');
        link.href = '#/userpluginsettings.html?pageUrl=/AniDoki/settings';
        // After the click, so the link is still on the page when the browser follows it.
        link.addEventListener('click', () => win.setTimeout(close, 0), { signal: lifetime.signal });
        actions.append(link);
        return actions;
    }
    win[runtimeKey]?.dispose();
    const lifetime = new AbortController(), state = createNotificationState(), rendered = new Map();
    const manual = createManualMarkState(), manualRendered = new Map(), commands = new Map();
    let enrolled = false, manualUnavailable = false;
    const startedAt = Date.now();
    // displayMs: how long each notification stays, from the admin's setting in every events response (MessageTiming.cs).
    // hostWatch follows the theme's accent for the current host only.
    let displayMs = 6000, hostWatch = null;
    // Whether the viewer has a settings page to link to, from every events response.
    let userPages = false;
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
    function render() {
        renderManual();
        if (!state.visible.length && !manualRendered.size) return;
        if (!host) createHost();
        for (const event of state.visible) {
            if (rendered.has(event.eventId)) continue;
            const presentation = buildPresentation(event); if (!presentation) continue;
            // The theme's own background behind the card, as the plugin's dialogs and popup take it.
            const root = themeSurface(node('section', 'doki-toast'), doc); root.dataset.tone = presentation.tone; const content = node('div', 'doki-toast-content');
            content.append(label(presentation), node('h2', 'doki-toast-title', presentation.title));
            if (presentation.detail) content.append(node('p', 'doki-toast-detail', presentation.detail));
            if (presentation.lines.length) content.append(resultLines(presentation.lines));
            if (presentation.note) content.append(node('p', 'doki-toast-detail', presentation.note));
            if (presentation.settingsLink && userPages) content.append(settingsActions(() => dismiss(event.eventId)));
            const close = node('button', 'doki-toast-close', '×'); close.type = 'button'; close.setAttribute('aria-label', 'Dismiss tracker update');
            close.addEventListener('click', () => dismiss(event.eventId), { signal: lifetime.signal });
            const track = node('div', 'doki-toast-countdown'); track.setAttribute('aria-hidden', 'true'); const bar = node('div', 'doki-toast-countdown-fill'); track.append(bar);
            root.append(content, close, track);
            const duration = displayMs, timer = createVisibleTimer(undefined, duration); if (doc.hidden) timer.pause('hidden');
            root.addEventListener('mouseenter', () => timer.pause('hover'), { signal: lifetime.signal });
            root.addEventListener('mouseleave', () => timer.resume('hover'), { signal: lifetime.signal });
            root.addEventListener('focusin', () => timer.pause('focus'), { signal: lifetime.signal });
            root.addEventListener('focusout', event => { if (!root.contains(event.relatedTarget)) timer.resume('focus'); }, { signal: lifetime.signal });
            rendered.set(event.eventId, { root, timer, bar, duration, previous: doc.activeElement });
            host.append(root); announcement.textContent = [presentation.heading, presentation.title, presentation.detail, ...spokenLines(presentation.lines), presentation.note].filter(Boolean).join('. ');
        }
        const space = 2 - manualRendered.size;
        state.visible.forEach((event, index) => { const entry = rendered.get(event.eventId); if (entry) { entry.root.hidden = index >= space; index >= space ? entry.timer.pause('manual-priority') : entry.timer.resume('manual-priority'); } });
        // After the announcement: playback toasts newest first, then manual cards. Only what is out of place moves, because
        // moving an element blurs a focused button or link in it and its countdown would run on.
        const ordered = [...state.visible.map(event => rendered.get(event.eventId)), ...manualRendered.values()].filter(Boolean);
        ordered.forEach(({ root }, index) => { const at = host.children[index + 1]; if (at !== root) host.insertBefore(root, at ?? null); });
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
            const id = operation.operationId, busy = commands.has(id), old = manualRendered.get(id);
            if (old?.revision === operation.revision && old.busy === busy) continue;
            const focused = old?.root.contains(doc.activeElement); old?.root.remove();
            const p = buildManualMarkPresentation(operation), root = themeSurface(node('section', 'doki-toast doki-manual-toast'), doc), content = node('div', 'doki-toast-content');
            root.dataset.state = operation.state; root.dataset.tone = p.tone;
            const heading = label(p);
            if (p.spinner) { const spinner = node('span', 'doki-update-spinner'); spinner.setAttribute('aria-hidden','true'); heading.prepend(spinner); }
            content.append(heading, node('h2', 'doki-toast-title', operation.sourceTitle));
            if (operation.sourceEpisode != null || operation.episodeTitle) content.append(node('p','doki-toast-detail', [operation.sourceEpisode == null ? 'Episode number unavailable' : `Episode ${operation.sourceEpisode}`, operation.episodeTitle || 'Episode title unavailable'].join(' · ')));
            const detail = p.detail ? node('p', 'doki-toast-detail', p.detail) : null;
            if (detail && !p.detailAfterLines) content.append(detail);
            if (p.lines.length) content.append(resultLines(p.lines));
            if (detail && p.detailAfterLines) content.append(detail);
            if (p.settingsLink && userPages) content.append(settingsActions(() => { manual.hide(id); render(); }));
            if (operation.state === 'Pending') {
                const actions = node('div','doki-toast-actions');
                for (const [text, action] of [['Update trackers','confirm'],['Dismiss','dismiss']]) {
                    const button = node('button',action === 'confirm' ? 'doki-button doki-button-primary' : 'doki-button',text); button.type='button'; button.disabled=busy || manualUnavailable;
                    button.addEventListener('click',()=>command(operation,action),{signal:lifetime.signal}); actions.append(button);
                } content.append(actions);
            }
            const close = node('button','doki-toast-close','×'); close.type='button'; close.disabled=busy;
            close.setAttribute('aria-label', ['Pending','Queued'].includes(operation.state) ? 'Dismiss tracker confirmation' : 'Close tracker update');
            close.addEventListener('click',()=>{ if(['Pending','Queued'].includes(operation.state)) command(operation,'dismiss'); else { manual.hide(id); render(); } },{signal:lifetime.signal});
            root.append(content,close);
            const kept = old?.terminal && p.terminal, duration = kept ? old.duration : displayMs, timer = kept ? old.timer : createVisibleTimer(undefined, duration);
            if (!p.terminal) timer.pause('active'); if(doc.hidden)timer.pause('hidden');
            let bar;
            if (p.terminal) {
                const track = node('div','doki-toast-countdown'); track.setAttribute('aria-hidden','true');
                bar = node('div','doki-toast-countdown-fill'); bar.style.transform = `scaleX(${timer.remaining() / duration})`;
                track.append(bar); root.append(track);
            }
            root.addEventListener('mouseenter',()=>timer.pause('hover'),{signal:lifetime.signal});root.addEventListener('mouseleave',()=>timer.resume('hover'),{signal:lifetime.signal});
            root.addEventListener('focusin',()=>timer.pause('focus'),{signal:lifetime.signal});root.addEventListener('focusout',e=>{if(!root.contains(e.relatedTarget))timer.resume('focus');},{signal:lifetime.signal});
            manualRendered.set(id,{root,timer,bar,duration,terminal:p.terminal,revision:operation.revision,busy});host.append(root);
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
            state.receive(response); failures = 0; userPages = response.userPages === true;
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
        if (stopped) return; stopped = true; lifetime.abort(); for(const command of commands.values())command.abort();commands.clear();manual.clear();for(const entry of manualRendered.values())entry.root.remove();manualRendered.clear(); request?.abort(); win.clearTimeout(requestTimer); win.clearTimeout(bootstrapTimer); win.clearTimeout(pollTimer); win.clearInterval(renderTimer); clearToasts();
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
