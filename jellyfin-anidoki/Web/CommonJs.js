export const pluginId = 'dceb799c-238e-4a33-aa5e-14fc0b1efe9d';
// The build this page was served with (PagesController fills it in). Every request sends it, and a save from a page of
// another build is refused with 409 (CurrentPageAttribute), so a tab left open across an update never resets new settings.
export const pageBuild = '__ANIDOKI_PAGE_BUILD__';
export const TabGeneral = 0;
export const TabMatches = 1;
export const TabManualSync = 2;
export const providers = [
    { key: 'AniList', name: 'AniList', initials: 'AL' },
    { key: 'Mal', name: 'MyAnimeList', initials: 'MAL' },
    { key: 'Kitsu', name: 'Kitsu', initials: 'KT' },
    { key: 'Annict', name: 'Annict', initials: 'AN' },
    { key: 'Shikimori', name: 'Shikimori', initials: 'SH' },
    { key: 'Simkl', name: 'Simkl', initials: 'SK' }
];
export const providerName = key => providers.find(p => p.key === key)?.name ?? key;
// A user's default tracker: the one they chose while it is linked, else the first they linked. linked is in link order.
export const preferredTracker = (chosen, linked = []) => linked.includes(chosen) ? chosen : linked[0] ?? null;
// Sorts tracker keys with lead first and the rest in the order Settings lists them.
export function trackerComparer(lead) {
    const order = providers.map(p => p.key);
    return (a, b) => Number(b === lead) - Number(a === lead) || order.indexOf(a) - order.indexOf(b);
}
// Asset URLs carry a per-load path segment so a caching proxy cannot serve another release's files;
// relative module imports resolve inside the same segment. Entry points build the same URL before this loads.
export const assetUrl = name => ApiClient.getUrl(`AniDoki/assets/v/${globalThis.anidokiAssetVersion ??= Date.now().toString(36)}/${name}`);
export const getTabs = () => [
    { href: 'configurationpage?name=AniDoki', name: 'Settings' },
    { href: 'configurationpage?name=AniDoki_Matches', name: 'Matches' },
    { href: 'configurationpage?name=AniDoki_ManualSync', name: 'Manual sync' }
];

export function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
}
// Top-bar summary on the admin pages: how many Jellyfin users have at least one linked tracker.
export function linkedUsersBadge(users, userConfig = []) {
    const count = users.filter(user => userConfig.find(item => item.UserId === user.Id)?.UserApiAuth?.length).length;
    return element('span', 'doki-badge', `${count} ${count === 1 ? 'user' : 'users'} linked`);
}
const iconPaths = {
    pencil: ['M16 3a2.1 2.1 0 0 1 3 3L7 18l-4 1 1-4Z', 'm14 5 3 3'], check: ['M20 6 9 17l-5-5'],
    'eye-off': ['M3 3l18 18', 'M10.6 5.1A11 11 0 0 1 12 5c6.5 0 10 7 10 7s-1.1 2.2-3.3 4.1', 'M6.2 6.2C3.4 8.3 2 12 2 12s3.5 7 10 7a11 11 0 0 0 5.8-1.8', 'M10 10a3 3 0 0 0 4 4'],
    eye: ['M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7S2 12 2 12z', 'M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0'],
    'chevron-left': ['m15 6-6 6 6 6'], 'chevron-right': ['m9 6 6 6-6 6'],
    triangle: ['M12 3.75 21 19.5H3Z', 'M12 9.75v4.5', 'M12 17.25h.01']
};
export function icon(name) {
    const namespace = 'http://www.w3.org/2000/svg';
    const svg = document.createElementNS(namespace, 'svg');
    for (const [key, value] of Object.entries({ viewBox: '0 0 24 24', width: '20', height: '20', fill: 'none', stroke: 'currentColor', 'stroke-width': '2', 'stroke-linecap': 'round', 'stroke-linejoin': 'round', 'aria-hidden': 'true' })) svg.setAttribute(key, value);
    for (const d of iconPaths[name] ?? iconPaths.eye) { const path = document.createElementNS(namespace, 'path'); path.setAttribute('d', d); svg.append(path); }
    return svg;
}
export function secretInput(input, name, signal) {
    const group = element('div', 'doki-secret-input');
    const reveal = element('button', 'doki-reveal'); reveal.type = 'button';
    const update = () => {
        const visible = input.type === 'text';
        const label = `${visible ? 'Hide' : 'Show'} ${name} secret`;
        reveal.setAttribute('aria-label', label); reveal.title = label;
        reveal.setAttribute('aria-pressed', String(visible));
        reveal.replaceChildren(icon(visible ? 'eye-off' : 'eye'));
    };
    reveal.addEventListener('click', () => { input.type = input.type === 'password' ? 'text' : 'password'; update(); }, { signal });
    update(); group.append(input, reveal); return group;
}
export function providerIcon(provider) {
    const image = element('img', 'doki-provider-logo');
    image.src = assetUrl(`provider-${provider.key.toLowerCase()}.${provider.key === 'Annict' ? 'png' : 'svg'}`);
    image.alt = ''; image.width = 40; image.height = 40;
    return image;
}
export function refreshFeedback(node, refreshed) {
    node.replaceChildren(); node.hidden = !refreshed;
    if (refreshed) {
        node.title = 'Linked trackers refreshed';
        node.append(icon('check'), element('span', 'doki-sr-only', 'Linked trackers refreshed'));
    }
}
export function status(node, text, tone = '') {
    node.textContent = text; node.dataset.tone = tone;
}
// A confirmation of something the user just did (saved, deleted, linked): a small card at the bottom of the page that
// fades after a few seconds, so nothing on the page moves to make room for it. Errors and results the user asked to see
// (an account's Test) stay in their status lines, next to what they are about. Hovering or focusing a toast keeps it.
const toastLimit = 3;
const topModal = doc => {
    try {
        return [...doc.querySelectorAll('dialog[open]')].filter(dialog => dialog.matches(':modal')).pop() ?? doc.body;
    } catch {
        return doc.body;
    }
};
// How long a toast stays, from the admin's setting (MessageTiming.cs); pages pass it on once they have read it.
let toastMs = 5000;
export function setToastSeconds(seconds) {
    if (Number.isInteger(seconds) && seconds >= 2 && seconds <= 30)
        toastMs = seconds * 1000;
}
// The page's own background behind a card, as the dialogs and the popup take it, so a toast looks like the theme's
// rather than a fixed grey. Returns the card.
export function themeSurface(card, doc = card.ownerDocument) {
    const background = popupBackground(doc, doc.defaultView);
    if (background)
        card.prepend(background);
    return card;
}
export function toast(text, { doc = document, duration = toastMs } = {}) {
    // Nowhere to show it yet (no page body): there is nothing to confirm on.
    if (!doc?.body)
        return () => {};
    let host = doc.querySelector('.doki-page-toasts');
    if (!host) {
        host = element('div', 'anidoki doki-page-toasts');
        // Screen readers hear the message alone, not the Dismiss button beside it.
        const spoken = element('div', 'doki-sr-only doki-page-toast-announcer');
        spoken.setAttribute('role', 'status');
        spoken.setAttribute('aria-live', 'polite');
        host.append(spoken);
        // The theme's accent colours the countdown, as on the pages themselves.
        const watch = new AbortController();
        host.dokiStop = () => watch.abort();
        if (doc.defaultView) followThemeAccent(host, watch.signal, doc.defaultView);
    }
    const cards = () => [...host.querySelectorAll('.doki-page-toast')];
    const removeHost = () => { host.dokiStop?.(); host.remove(); };
    // A modal dialog sits in the top layer and makes the page behind it inert, so while one is open the toasts go inside
    // it, and back to the page when it closes.
    const layer = topModal(doc);
    if (host.parentElement !== layer) {
        layer.append(host);
        if (layer !== doc.body)
            layer.addEventListener('close', () => { if (host.isConnected && cards().length) doc.body.append(host); else removeHost(); }, { once: true });
    }
    host.querySelector('.doki-page-toast-announcer').textContent = text;
    const card = themeSurface(element('div', 'doki-toast doki-page-toast'), doc);
    const message = element('p', 'doki-page-toast-text', text);
    message.dataset.icon = 'check';
    message.setAttribute('aria-hidden', 'true');
    const close = element('button', 'doki-toast-close', '×');
    close.type = 'button';
    close.setAttribute('aria-label', 'Dismiss');
    // The bar runs down with the timer and stops with it while the toast is hovered or focused.
    const track = element('div', 'doki-toast-countdown');
    track.setAttribute('aria-hidden', 'true');
    track.append(element('div', 'doki-toast-countdown-fill'));
    card.style?.setProperty('--doki-toast-duration', `${duration}ms`);
    card.append(message, close, track);
    let left = duration, started = 0, timer = null, hovered = false;
    const dismiss = () => {
        clearTimeout(timer);
        card.remove();
        if (!cards().length) removeHost();
    };
    const run = () => {
        if (timer != null || hovered || card.contains(doc.activeElement)) return;
        started = Date.now();
        timer = setTimeout(dismiss, left);
        card.classList.remove('is-paused');
    };
    const hold = () => {
        if (timer == null) return;
        clearTimeout(timer);
        timer = null;
        left -= Date.now() - started;
        card.classList.add('is-paused');
    };
    close.addEventListener('click', dismiss);
    card.addEventListener('mouseenter', () => { hovered = true; hold(); });
    card.addEventListener('mouseleave', () => { hovered = false; run(); });
    card.addEventListener('focusin', hold);
    card.addEventListener('focusout', event => { if (!card.contains(event.relatedTarget)) setTimeout(run); });
    host.append(card);
    for (const old of cards().slice(0, -toastLimit)) old.remove();
    run();
    return dismiss;
}
// A status line that leads with an icon, such as an account's attention line. The words carry the meaning; the icon is hidden from screen readers.
export function statusWithIcon(node, text, tone, iconName) {
    const svg = icon(iconName); svg.setAttribute('width', '14'); svg.setAttribute('height', '14');
    node.replaceChildren(svg, text); node.dataset.tone = tone;
}
// navigator.clipboard only exists on HTTPS or localhost; Jellyfin is often reached over http on a LAN address.
export async function copyInput(input) {
    if (navigator.clipboard) {
        try { await navigator.clipboard.writeText(input.value); return true; } catch { /* Blocked: try the selection. */ }
    }
    input.focus(); input.select();
    try { return document.execCommand('copy'); } catch { return false; }
}
export function setTabs(selected, itemsFn = getTabs, view = document) {
    const root = view.querySelector('#navigationTabs');
    if (!root) return;
    root.replaceChildren();
    itemsFn().forEach((tab, index) => {
        const link = element('a', '', tab.name);
        link.href = `#/${tab.href}`;
        if (index === selected) link.setAttribute('aria-current', 'page');
        root.append(link);
    });
}
export function populateUserList(view, users, selector) {
    const select = view.querySelector(selector); select.replaceChildren();
    users.forEach(user => select.add(new Option(user.Name, user.Id)));
}
export function setProviderSelection(view, list, selector, options = {}) {
    const select = view.querySelector(selector), previous = options.selectedValue || select.value;
    select.replaceChildren();
    list.forEach(provider => select.add(new Option(provider.Name, provider.Key)));
    if ([...select.options].some(option => option.value === previous)) select.value = previous;
}
export const parameterInclude = { ProviderList: 0, LocalIpAddress: 1, LocalPort: 2, Https: 3 };

export async function errorMessage(error) {
    if (typeof error === 'string') return error.slice(0, 1000);
    if (error instanceof Error) return error.message.slice(0, 1000);
    try {
        let message = await error.text();
        if (error.headers?.get('Content-Type')?.includes('json')) {
            try {
                const detail = JSON.parse(message);
                if (typeof detail === 'string') message = detail;
                else if (detail && typeof detail === 'object') message = Object.values(detail.errors ?? {}).flat().join(' ') || detail.detail || detail.title || detail.message || detail.Message || message;
            } catch { /* Keep the original message if the error body is malformed. */ }
        }
        return String(message).slice(0, 1000) || `Request failed (${error.status})`;
    }
    catch { return 'The request could not be confirmed. Check the connection and try again.'; }
}
export async function request(path, { method = 'GET', body, signal, accept } = {}) {
    const headers = {};
    // ApiClient.ajax 1.11 ignores AbortSignal. Reuse its public auth-header
    // method with fetch so view loads can actually stop and mutations never retry.
    ApiClient.setRequestHeaders(headers);
    headers['X-AniDoki-Page'] = pageBuild;
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    if (accept) headers.Accept = accept;
    const response = await fetch(ApiClient.getUrl(path), { method, headers,
        body: body === undefined ? undefined : JSON.stringify(body), signal, credentials: 'same-origin' });
    if (!response.ok) throw response;
    return response;
}
export async function json(path, options) {
    const response = await request(path, { ...options, accept: 'application/json' });
    if (response.status === 204) return undefined;
    return response.headers.get('Content-Type')?.includes('json') ? response.json() : response.text();
}
export function safeExternalUrl(address) {
    const url = new URL(address);
    if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password) throw new Error('Use an HTTP or HTTPS address without credentials.');
    return url.href;
}
// The step before leaving for the tracker's sign-in page, laid out like the disconnect confirmation: what happens, then
// Cancel and Continue. again: a lost sign-in being renewed; userName: the admin linking another user's account.
export function authorizationLink(container, url, name, { again = false, userName, onCancel } = {}) {
    container.className = 'doki-account-detail doki-confirm-inline';
    container.setAttribute('role', 'group'); container.setAttribute('aria-label', `${again ? 'Sign in to' : 'Link'} ${name}`);
    const text = element('p', 'doki-help doki-confirm-text');
    text.append(element('strong', '', again ? `Sign in to ${name} again` : `Link ${name}`),
        userName ? ` Sign in on ${name} with ${userName}’s account and allow AniDōki. You come back here afterwards.`
            : ` Sign in on ${name} and allow AniDōki. You come back here afterwards.`);
    const actions = element('div', 'doki-actions');
    const cancel = element('button', 'doki-button', 'Cancel'); cancel.type = 'button';
    cancel.addEventListener('click', () => onCancel?.());
    const link = element('a', 'doki-button doki-button-primary', `Continue to ${name}`);
    // Same tab: the callback page links back here, and the settings page reloads the linked accounts.
    link.href = safeExternalUrl(url); link.rel = 'noreferrer';
    actions.append(cancel, link);
    container.replaceChildren(text, actions);
    link.focus?.();
}
export function ensureStyles() {
    if (document.querySelector('link[data-anidoki-styles]')) return;
    const link = document.createElement('link'); link.rel = 'stylesheet'; link.href = assetUrl('styles.css');
    link.dataset.anidokiStyles = ''; document.head.append(link);
}
export function popupBackground(doc, win) {
    const host = doc.querySelector('.backgroundContainer')?.parentElement;
    if (!host || !win?.getComputedStyle)
        return null;

    // Sample Jellyfin's background without the item page's backdrop or inline art.
    const probe = doc.createElement('div');
    probe.className = 'backgroundContainer';
    probe.style.display = 'none';
    host.append(probe);
    const background = doc.createElement('div');
    background.className = 'doki-popup-background';
    background.setAttribute('aria-hidden', 'true');
    for (const source of [doc.documentElement, doc.body, probe]) {
        const style = win.getComputedStyle(source);
        const layer = doc.createElement('div');
        layer.style.background = style.background;
        layer.style.opacity = style.opacity;
        background.append(layer);
    }
    probe.remove();
    return background;
}

export function showThemedDialog(dialog) {
    if (dialog.open)
        return;
    const doc = dialog.ownerDocument;
    const background = popupBackground(doc, doc.defaultView);
    dialog.querySelector('.doki-popup-background')?.remove();
    if (background)
        dialog.prepend(background);
    dialog.showModal();
}

/**
 * Asks before something the user cannot take back, in a themed dialog in place of the browser's confirm. Resolves true
 * when they choose confirm; Cancel, Escape or any other close resolves false. root is the page's .anidoki element, so the
 * dialog takes its theme and sits outside any dialog the page already has open, whose Escape handling it must not reach.
 * danger draws the confirm button as destructive. Focus starts on Cancel and returns to where it was.
 */
export function confirmDialog(root, { title, message, confirm, cancel = 'Cancel', danger = false }) {
    const doc = root.ownerDocument;
    const returnTo = doc.activeElement;
    const dialog = element('dialog', 'doki-confirm');
    dialog.setAttribute('role', 'alertdialog');
    const body = element('div', 'doki-confirm-body');
    const heading = element('h2', '', title);
    heading.id = `doki-confirm-title-${Date.now().toString(36)}`;
    const text = element('p', 'doki-help', message);
    text.id = `${heading.id}-text`;
    dialog.setAttribute('aria-labelledby', heading.id);
    dialog.setAttribute('aria-describedby', text.id);
    body.append(heading, text);
    const footer = element('div', 'doki-confirm-footer');
    const no = element('button', 'doki-button', cancel);
    const yes = element('button', `doki-button ${danger ? 'doki-button-danger' : 'doki-button-primary'}`, confirm);
    no.type = yes.type = 'button';
    footer.append(no, yes);
    dialog.append(body, footer);
    root.append(dialog);
    return new Promise(resolve => {
        let answer = false;
        no.addEventListener('click', () => dialog.close());
        yes.addEventListener('click', () => { answer = true; dialog.close(); });
        dialog.addEventListener('close', () => {
            dialog.remove();
            if (returnTo?.isConnected) returnTo.focus();
            resolve(answer);
        }, { once: true });
        showThemedDialog(dialog);
        no.focus();
    });
}

export function followThemeAccent(root, signal, win = window) {
    if (!root || !win.CSS?.supports)
        return;

    const update = () => {
        const style = win.getComputedStyle(root);
        // Some themes use a CSS color for --accent, while others supply RGB channels.
        const value = (style.getPropertyValue('--accent') || style.getPropertyValue('--abyss-accent')).trim();
        const color = win.CSS.supports('color', value) ? value : `rgb(${value})`;
        if (win.CSS.supports('color', color))
            root.style.setProperty('--doki-theme-accent', color);
        else
            root.style.removeProperty('--doki-theme-accent');
    };
    update();
    onThemeChange(root.ownerDocument, win, signal, update);
}

/**
 * Calls update, at most once a frame, after the page's theme may have changed: a stylesheet loads or is swapped, or the
 * root's classes change. Jellyfin 12.4 loads the user's theme into the body, after the page starts.
 */
export function onThemeChange(doc, win, signal, update) {
    let frame = null;
    const refresh = () => {
        if (frame === null)
            frame = win.requestAnimationFrame(() => { frame = null; update(); });
    };
    doc.addEventListener('load', event => {
        if (event.target?.tagName === 'LINK' || event.target?.tagName === 'STYLE')
            refresh();
    }, { capture: true, signal });
    doc.addEventListener('change', refresh, { signal });
    const observer = win.MutationObserver ? new win.MutationObserver(refresh) : null;
    observer?.observe(doc.head, { childList: true, subtree: true, attributes: true, attributeFilter: ['href', 'media', 'disabled'] });
    observer?.observe(doc.documentElement, { attributes: true, attributeFilter: ['class', 'style', 'data-color-scheme'] });
    signal.addEventListener('abort', () => {
        observer?.disconnect();
        if (frame !== null)
            win.cancelAnimationFrame(frame);
    }, { once: true });
}
export function prepareStickyShell(root, signal) {
    followThemeAccent(root, signal);
    // Host content wrappers clip overflow without scrolling, which traps sticky
    // controls. Mark only this active plugin's content ancestors and restore on hide.
    const marked = [];
    for (let node = root.parentElement; node && node !== document.body; node = node.parentElement) {
        if (node.matches('[data-role="content"]') && !node.classList.contains('doki-content-shell')) {
            node.classList.add('doki-content-shell'); marked.push(node);
        }
    }
    signal.addEventListener('abort', () => marked.forEach(node => node.classList.remove('doki-content-shell')), { once: true });
}
// One listener set per active view. State is owned by the page factory and survives
// viewhide only while Jellyfin retains that view in its cache.
export function mountPage(view, start) {
    let active;
    const show = () => {
        active?.abort(); active = new AbortController();
        const signal = active.signal;
        Promise.resolve(start(signal)).catch(async error => {
            const message = await errorMessage(error);
            if (!signal.aborted) status(view.querySelector('[data-page-status]'), message, 'error');
        });
    };
    view.addEventListener('viewshow', show);
    view.addEventListener('viewhide', () => active?.abort());
    return show;
}
export function observeSaveBar(root, signal) {
    const bar = root.querySelector('.doki-save-bar'); if (!bar) return;
    const observer = new ResizeObserver(() => root.style.setProperty('--doki-save-height', `${bar.offsetHeight + 48}px`));
    observer.observe(bar); signal.addEventListener('abort', () => observer.disconnect(), { once: true });
}
export const matchesSettingsRequest = 'anidoki.openTrackerMatches';

export function bindNavigation(root, signal) {
    const links = [...root.querySelectorAll('.doki-section-nav a')];
    const revealTab = link => {
        const nav = link.parentElement;
        // The tab clears the 40px edge fade, unless it is the first or last.
        const edge = nav.getBoundingClientRect(), item = link.getBoundingClientRect();
        const start = link === links[0] ? 0 : 40, end = link === links.at(-1) ? 0 : 40;
        if (item.left < edge.left + start) nav.scrollLeft += item.left - edge.left - start;
        else if (item.right > edge.right - end) nav.scrollLeft += item.right - edge.right + end;
    };
    const activate = link => {
        links.forEach(item => item.removeAttribute('aria-current'));
        link.setAttribute('aria-current', 'location');
        revealTab(link);
    };
    links.forEach(link => {
        link.addEventListener('click', event => {
            event.preventDefault(); const section = root.querySelector(link.dataset.section);
            section?.scrollIntoView({ block: 'start', behavior: 'instant' }); activate(link);
            revealTab(link);
        }, { signal });
        link.addEventListener('focus', () => revealTab(link), { signal });
    });
    if (links.length) activate(links[0]);
    // The tab row's edge fades and the stuck band (CSS) follow its scroll position and the page's.
    const nav = links[0]?.parentElement, rail = root.querySelector('.doki-rail');
    const edges = () => {
        if (!nav) return;
        const more = [];
        if (nav.scrollLeft > 1) more.push('start');
        if (nav.scrollLeft + nav.clientWidth < nav.scrollWidth - 1) more.push('end');
        if (more.length) nav.dataset.more = more.join(' '); else delete nav.dataset.more;
        if (rail && globalThis.getComputedStyle) {
            const style = getComputedStyle(rail), box = rail.getBoundingClientRect();
            const stuck = style.position === 'sticky' && box.top <= parseFloat(style.top) + 1 && nav.scrollWidth > 0 && style.order === '0';
            if (stuck) { rail.dataset.stuck = ''; rail.style.setProperty('--doki-band-end', `${Math.round(box.bottom)}px`); }
            else delete rail.dataset.stuck;
        }
    };
    // Stuck, the tabs sit on a copy of Jellyfin's own page background (colour, gradient or image) instead of a fixed
    // colour, so the band matches whatever theme is active. It is taken again when the theme changes.
    if (rail && globalThis.getComputedStyle) {
        const paintBand = () => {
            const band = popupBackground(document, globalThis);
            if (!band) return;
            rail.querySelector(':scope > .doki-popup-background')?.remove();
            rail.prepend(band);
        };
        paintBand();
        onThemeChange(document, globalThis, signal, paintBand);
    }
    let frame = 0;
    const nextFrame = globalThis.requestAnimationFrame ?? (callback => queueMicrotask(callback));
    const later = () => { if (!frame) frame = nextFrame(() => { frame = 0; edges(); }); };
    nav?.addEventListener('scroll', later, { signal, passive: true });
    globalThis.addEventListener?.('scroll', later, { signal, passive: true, capture: true });
    globalThis.addEventListener?.('resize', later, { signal, passive: true });
    later();
    const observer = new IntersectionObserver(entries => {
        const entry = entries.filter(item => item.isIntersecting).sort((a, b) => a.boundingClientRect.top - b.boundingClientRect.top)[0];
        if (entry) { const link = links.find(item => item.dataset.section === `#${entry.target.id}`); if (link) activate(link); }
        // Where the rail is a row of tabs (up to 50rem), the header and the sticky tabs cover about 93px, where a section
        // reached from a tab lands just below.
    }, { rootMargin: `-${globalThis.matchMedia?.('(max-width: 50rem)').matches ? 116 : 90}px 0px -55% 0px` });
    links.forEach(link => { const section = root.querySelector(link.dataset.section); if (section) observer.observe(section); });
    signal.addEventListener('abort', () => observer.disconnect(), { once: true });
}
export function bindDraftWarning(view, isDirty, signal) {
    // A viewbeforehide cancellation is not supported by the host. Guard explicit
    // navigation links during this view's active lifetime without patching its router.
    document.addEventListener('click', event => {
        const link = event.target.closest?.('a[href]');
        if (!link || link.closest('.doki-section-nav') || link.target === '_blank' || !isDirty()) return;
        const url = new URL(link.href, location.href);
        if (url.href === location.href || url.origin !== location.origin) return;
        if (!window.confirm('Leave this page? Unsaved changes may be lost if Jellyfin reloads it.')) {
            event.preventDefault(); event.stopImmediatePropagation();
        }
    }, { capture: true, signal });
    const warning = event => { if (isDirty()) { event.preventDefault(); event.returnValue = ''; } };
    window.addEventListener('beforeunload', warning, { signal });
}

// The Completion percentage row (D3). value: the saved choice: null follows the admin's default, 0 is player exit, or a
// percentage; choices: the percentages the server allows; fallsBack: the saved percentage is above the server's, so the
// default applies. serverDefault: the admin's default (null for player exit), whose option reads "(default)".
// userName names the user on the admin's panel; without it the wording speaks to the signed-in user. server: the admin's
// own default row, where null is player exit.
export function thresholdSetting({ value, maxResumePct = 90, choices, fallsBack = false, userName, serverDefault = null, server = false, onChange, signal }) {
    const id = server ? 'doki-threshold-server' : `doki-threshold-${userName ? 'admin' : 'user'}`;
    const row = element('div', 'doki-setting-row doki-threshold-row');
    const text = element('div', 'doki-setting-text');
    const title = element('strong', '', server ? 'Default completion percentage' : 'Completion percentage'); title.id = `${id}-title`;
    const help = element('span', 'doki-help', server
        ? 'How much of an episode users watch before their trackers are updated, unless they choose their own. Percentages update them during playback. Jellyfin’s own watched mark doesn’t change.'
        : userName
        ? `How much of an episode ${userName} watches before their trackers are updated. Percentages update them during playback. Jellyfin’s own watched mark doesn’t change.`
        : 'How much of an episode you watch before your trackers count it as watched. Percentages update them during playback. Jellyfin’s own watched mark doesn’t change.');
    help.id = `${id}-help`;
    text.append(title, help);
    if (fallsBack) {
        const note = element('span', 'doki-help', userName
            ? `${userName} chose ${value}%, which is above this server’s ${maxResumePct}%, so the default applies.`
            : `You chose ${value}%, which is above this server’s ${maxResumePct}%, so the default applies.`);
        text.append(note);
    }
    const exitValue = '0';
    const defaultValue = server ? exitValue : choices.includes(serverDefault) ? String(serverDefault) : exitValue;
    const label = (percent, optionValue) => server
        ? (optionValue === exitValue ? `${percent}% (Jellyfin default)` : `${percent}%`)
        : (optionValue === defaultValue ? `${percent}% (default)` : `${percent}%`);
    const select = element('select', 'doki-input doki-setting-select');
    select.id = id; select.setAttribute('aria-labelledby', title.id); select.setAttribute('aria-describedby', help.id);
    const exit = element('optgroup'); exit.label = 'When the player exits';
    const standard = element('option', '', label(maxResumePct, exitValue)); standard.value = exitValue; exit.append(standard);
    const during = element('optgroup'); during.label = 'During playback';
    for (const percent of choices) { const option = element('option', '', label(percent, String(percent))); option.value = String(percent); during.append(option); }
    select.append(exit, during);
    select.value = server ? (choices.includes(value) ? String(value) : exitValue)
        : value == null || fallsBack ? defaultValue : String(value);
    select.addEventListener('change', () => {
        // The admin's player exit is null. A user who picks the default's option follows the default from then on.
        if (server) onChange(select.value === exitValue ? null : Number(select.value));
        else onChange(select.value === defaultValue ? null : Number(select.value));
    }, { signal });
    row.append(text, select);
    return row;
}

// How much of the runtime each protection lets a user skip (SeekPolicy.cs). Custom has its own percentage.
const seekProtections = [['Off', 0], ['Relaxed', 40], ['Balanced', 20], ['Strict', 10], ['Custom', null]];
const maxCustomSkip = 50;

// Marks a control that has no effect now, so unlocking the page after a save does not enable it.
export function setAvailable(input, available) {
    input.disabled = !available;
    if (available) delete input.dataset.unavailable; else input.dataset.unavailable = 'true';
}

function skipSummary(protection, percent) {
    if (protection === 'Off') return 'Only the position counts, so jumping ahead counts as watching.';
    if (percent === 0) return 'Nothing that is skipped counts as watched.';
    const minutes = Math.round(24 * percent / 100);
    return `Skipping up to ${percent}% in all still counts: ${minutes < 1 ? 'under a minute' : minutes === 1 ? 'about 1 minute' : `about ${minutes} minutes`} of a 24-minute episode.`;
}

// The Seek protection and segment rows. value and defaults: { protection, percent, recognise }. In a user's value null follows
// the admin's default, which reads "(default)"; picking the default follows it again. server: the admin's own defaults, never null.
// userName as in thresholdSetting. onChange gets the whole value.
export function seekSettings({ value, defaults, userName, server = false, onChange, signal }) {
    const id = `doki-seek-${server ? 'server' : userName ? 'admin' : 'user'}`;
    const inherited = server ? value : defaults;
    let current = { ...value }, custom = value.percent ?? inherited.percent;
    const protection = () => current.protection ?? inherited.protection;

    const row = element('div', 'doki-setting-row doki-seek-row');
    const text = element('div', 'doki-setting-text');
    const title = element('strong', '', server ? 'Default seek protection' : 'Seek protection'); title.id = `${id}-title`;
    const help = element('span', 'doki-help', server
        ? 'How much users can skip and still have an episode count, unless they choose their own. A change applies from the next thing they play.'
        : `How much ${userName ?? 'you'} can skip and still have an episode count. A change applies from the next thing ${userName ? 'they' : 'you'} play.`);
    help.id = `${id}-help`;
    const summary = element('span', 'doki-help'); summary.id = `${id}-summary`;
    text.append(title, help, summary);
    const select = element('select', 'doki-input doki-setting-select');
    select.id = id; select.setAttribute('aria-labelledby', title.id); select.setAttribute('aria-describedby', `${help.id} ${summary.id}`);
    for (const [name, share] of seekProtections) {
        const isDefault = !server && name === defaults.protection;
        const percent = share ?? (isDefault ? defaults.percent : null);
        const option = element('option', '', `${name}${percent ? `, ${percent}%` : ''}${isDefault ? ' (default)' : ''}`);
        option.value = name; select.append(option);
    }
    select.value = protection();
    row.append(text, select);

    const customRow = element('div', 'doki-setting-row doki-setting-nested');
    const customText = element('div', 'doki-setting-text');
    const customTitle = element('label', 'doki-setting-label', 'Custom skip allowance'); customTitle.htmlFor = `${id}-percent`;
    const customHelp = element('span', 'doki-help', `A percentage of the runtime, from 0 to ${maxCustomSkip}.`); customHelp.id = `${id}-percent-help`;
    customText.append(customTitle, customHelp);
    const percent = element('input', 'doki-input doki-setting-number');
    Object.assign(percent, { id: customTitle.htmlFor, type: 'number', min: '0', max: String(maxCustomSkip), step: '1', required: true, inputMode: 'numeric', value: String(custom) });
    percent.setAttribute('aria-describedby', customHelp.id);
    customRow.append(customText, percent);

    const recogniseRow = element('label', 'doki-check doki-seek-segments');
    const recognise = element('input', 'doki-switch'); recognise.id = `${id}-segments`; recognise.type = 'checkbox'; recognise.setAttribute('role', 'switch');
    recognise.checked = current.recognise ?? inherited.recognise;
    const recogniseText = element('span');
    const note = element('span', 'doki-help');
    recogniseText.append(element('strong', '', server ? 'Recognise skippable media segments by default' : 'Recognise skippable media segments'),
        element('span', 'doki-help', 'Recognised openings, endings, recaps, previews and commercials don’t use the skip allowance. This needs media segments in Jellyfin; without them, they count as any other skip.'), note);
    recogniseRow.append(recognise, recogniseText);

    const show = () => {
        summary.textContent = skipSummary(protection(), protection() === 'Custom' ? custom : seekProtections.find(([name]) => name === protection())?.[1] ?? 0);
        customRow.hidden = protection() !== 'Custom';
        setAvailable(recognise, protection() !== 'Off');
        note.textContent = [server ? '' : `Server default: ${defaults.recognise ? 'on' : 'off'}.`, protection() === 'Off' ? 'Not used while seek protection is off.' : ''].filter(Boolean).join(' ');
        note.hidden = !note.textContent;
    };
    const change = next => { current = { ...current, ...next }; show(); onChange({ ...current }); };
    const chooseCustom = () => change(!server && defaults.protection === 'Custom' && custom === defaults.percent
        ? { protection: null, percent: null } : { protection: 'Custom', percent: custom });
    select.addEventListener('change', () => {
        const chosen = select.value;
        if (!server && chosen === defaults.protection) {
            custom = defaults.percent; percent.value = String(custom);
            change({ protection: null, percent: null });
        } else if (chosen === 'Custom') chooseCustom();
        // Another protection does not use the percentage, so the saved one stays.
        else change({ protection: chosen, percent: value.percent });
    }, { signal });
    const typed = () => percent.value.trim() === '' ? NaN : Number(percent.value);
    percent.addEventListener('input', () => {
        const valid = Number.isInteger(typed()) && typed() >= 0 && typed() <= maxCustomSkip;
        percent.setAttribute('aria-invalid', String(!valid));
        if (valid) { custom = typed(); chooseCustom(); }
    }, { signal });
    // Leaving the field settles it, so a value that cannot be saved never waits in it.
    percent.addEventListener('change', () => {
        if (Number.isFinite(typed())) custom = Math.min(maxCustomSkip, Math.max(0, Math.round(typed())));
        percent.value = String(custom); percent.setAttribute('aria-invalid', 'false');
        chooseCustom();
    }, { signal });
    // A user's switch set to the server's default follows it, as the select does.
    recognise.addEventListener('change', () => change({ recognise: !server && recognise.checked === defaults.recognise ? null : recognise.checked }), { signal });
    show();
    return [row, customRow, recogniseRow];
}

// summaries: provider key → { lastUpdate, attention, signInAgain, replaceToken }. A linked row shows lastUpdate as its second line
// and attention in its status line until a Test result replaces it. signInAgain (the user's own page, a rejected sign-in) puts
// Sign in again in Test's place; replaceToken (the admin's panel, a rejected Annict token) puts Replace token there.
export function renderAccounts(container, { linked, visible, admin = false, userName, action, summaries = {} }, signal) {
    container.replaceChildren();
    for (const provider of providers.filter(item => visible.includes(item.key) || linked.includes(item.key))) {
        const connected = linked.includes(provider.key);
        const row = element('div', 'doki-account-row');
        const summary = connected ? summaries[provider.key] ?? {} : {};
        const title = element('div', 'doki-row-name');
        if (connected) {
            const heading = element('div', 'doki-row-title'); heading.append(element('strong', '', provider.name), element('span', 'doki-help', 'Linked'));
            title.append(heading);
            if (summary.lastUpdate) title.append(element('div', 'doki-help', summary.lastUpdate));
        } else {
            title.append(element('strong', '', provider.name), element('div', 'doki-help', provider.key === 'Kitsu' ? 'Direct sign-in' : provider.key === 'Annict' ? 'Personal token' : 'Not linked'));
        }
        row.append(providerIcon(provider), title);
        const feedback = element('p', 'doki-status'); feedback.setAttribute('role', 'status');
        if (summary.attention) statusWithIcon(feedback, summary.attention, 'attention', 'triangle');
        const detail = element('div', 'doki-account-detail'); detail.hidden = true;
        detail.id = `doki-${admin ? 'admin' : 'user'}-${provider.key}-detail`;
        const buttons = [];
        let pressed = null;
        // Resolves true when the action succeeded, so a saved token can be tested straight after. The button that started it
        // shows the spinner and what is happening in place of its label until the action ends.
        const run = async (kind, credentials = {}) => {
            buttons.forEach(button => button.disabled = true); status(feedback, '');
            const busy = pressed, label = busy?.textContent;
            if (busy) {
                const spinner = element('span', 'doki-update-spinner'); spinner.setAttribute('aria-hidden', 'true');
                busy.replaceChildren(spinner, kind === 'test' ? 'Checking…' : 'Working…'); busy.setAttribute('aria-busy', 'true');
            }
            let result;
            try {
                result = await action(kind, provider.key, credentials);
            } catch (error) {
                const message = await errorMessage(error);
                if (!signal.aborted) status(feedback, message, 'error');
                return false;
            }
            finally {
                if (busy) { busy.textContent = label; busy.removeAttribute('aria-busy'); }
                if (!signal.aborted) buttons.forEach(button => button.disabled = false);
            }
            if (signal.aborted) return false;
            if (result?.authorizationUrl) {
                status(feedback, '');
                authorizationLink(detail, result.authorizationUrl, provider.name, { again: connected, userName: admin ? userName : undefined, onCancel: closeLink });
                detail.hidden = false;
            } else {
                // A success is a toast; the row's line is kept for errors and what needs attention.
                status(feedback, '');
                toast(result?.message ?? (kind === 'test' ? 'Connection verified.' : 'Account updated.'));
            }
            return true;
        };
        const closeLink = () => {
            detail.hidden = true; detail.replaceChildren(); detail.className = 'doki-account-detail';
            detail.removeAttribute('role'); detail.removeAttribute('aria-label');
        };
        const button = (label, handler) => {
            const node = element('button', 'doki-button', label); node.type = 'button';
            node.addEventListener('click', event => { pressed = node; return handler(event); }, { signal }); buttons.push(node); return node;
        };
        // Kitsu's sign-in and Annict's token are typed here rather than on the tracker's site.
        const credentialForm = ({ heading, submitLabel = 'Link account', after } = {}) => {
            detail.replaceChildren();
            const credentials = {};
            const fields = element('div', 'doki-account-fields');
            for (const [key, label, type] of provider.key === 'Kitsu' ? [['Username', 'Kitsu email', 'email'], ['Password', 'Kitsu password', 'password']] : [['Token', heading ?? `Annict token for ${userName}`, 'password']]) {
                const field = element('label', 'doki-field', label); const input = element('input', 'doki-input'); input.type = type; input.autocomplete = 'off'; field.append(input); fields.append(field); credentials[key] = input;
            }
            detail.append(fields);
            if (provider.key === 'Annict') detail.append(element('p', 'doki-help', 'The token is kept in the AniDōki database on the server, not in the plugin configuration.'));
            const actions = element('div', 'doki-actions');
            const link = button(submitLabel, async () => {
                const values = Object.fromEntries(Object.entries(credentials).map(([key, input]) => [key, input.value]));
                if (Object.values(values).some(value => !value)) { status(feedback, 'Fill in all account fields.', 'error'); return; }
                try { if (await run('link', values) && after && !signal.aborted) await after(); } finally { for (const input of Object.values(credentials)) if (input.type === 'password') input.value = ''; }
            });
            link.classList.add('doki-button-primary');
            actions.append(link, button('Close', () => { detail.replaceChildren(); detail.hidden = true; }));
            detail.append(actions); detail.hidden = false;
            Object.values(credentials)[0]?.focus?.();
            signal.addEventListener('abort', () => { detail.replaceChildren(); }, { once: true });
        };
        if (connected) {
            if (summary.signInAgain && provider.key !== 'Annict') {
                const again = button('Sign in again', () => provider.key === 'Kitsu' ? credentialForm({ submitLabel: 'Sign in' }) : run('link'));
                again.classList.add('doki-button-primary'); row.append(again);
            } else if (summary.replaceToken && provider.key === 'Annict') {
                // The token is saved, then tested, so the row says straight away whether Annict accepts it.
                const replace = button('Replace token', () => credentialForm({ heading: `New Annict token for ${userName}`, submitLabel: 'Save token', after: () => run('test') }));
                replace.classList.add('doki-button-primary'); row.append(replace);
            } else {
                row.append(button('Test', () => run('test')));
            }
            let disconnect = null;
            const closeConfirm = () => {
                detail.hidden = true; detail.replaceChildren(); detail.className = 'doki-account-detail';
                detail.removeAttribute('role'); detail.removeAttribute('aria-label');
                disconnect.setAttribute('aria-expanded', 'false'); disconnect.focus();
            };
            disconnect = button('Disconnect', () => {
                if (disconnect.getAttribute('aria-expanded') === 'true') { closeConfirm(); return; }
                const whose = admin ? ` for ${userName}` : '';
                detail.className = 'doki-account-detail doki-confirm-inline';
                detail.setAttribute('role', 'group'); detail.setAttribute('aria-label', `Confirm disconnecting ${provider.name}${whose}`);
                const text = element('p', 'doki-help doki-confirm-text');
                text.append(element('strong', '', `Disconnect ${provider.name}${whose}?`),
                    ` AniDōki stops updating it straight away; ${admin ? `${userName} must sign in again to relink` : 'your list is not changed'}.`);
                const actions = element('div', 'doki-actions');
                const keep = button('Keep linked', closeConfirm);
                const confirm = button(`Disconnect ${provider.name}`, () => run('disconnect')); confirm.classList.add('doki-button-primary');
                actions.append(keep, confirm);
                detail.replaceChildren(text, actions); detail.hidden = false;
                disconnect.setAttribute('aria-expanded', 'true'); keep.focus();
            });
            disconnect.setAttribute('aria-controls', detail.id); disconnect.setAttribute('aria-expanded', 'false');
            detail.addEventListener('keydown', event => {
                if (event.key === 'Escape' && disconnect.getAttribute('aria-expanded') === 'true') { event.preventDefault(); closeConfirm(); }
            }, { signal });
            row.append(disconnect);
        } else if (provider.key === 'Annict' && !admin) {
            row.append(element('span', 'doki-help doki-row-note', 'Ask your administrator to link a personal token.'));
        } else if (provider.key === 'Kitsu' || provider.key === 'Annict') {
            row.append(button('Link', () => credentialForm()));
        } else {
            row.append(button('Link', () => run('link')));
        }
        row.append(detail, feedback); container.append(row);
    }
}

// Jellyfin 12.2 matches main-menu plugin links by their exact page name. Hidden
// sibling pages (Manual sync, Matches) otherwise select Plugins. Keep this
// compatibility correction confined to the visible hidden page and the existing dashboard links.
export function selectPluginSidebar(page, signal, doc = document) {
    if (signal.aborted || !doc.body || typeof MutationObserver === 'undefined') return;
    const hiddenPage = page, primaryPage = 'AniDoki';
    const snapshots = new Map();
    const route = href => {
        const hash = href?.slice(href.indexOf('#') + 1) ?? '';
        const [path, query] = hash.split('?');
        return { path, params: new URLSearchParams(query) };
    };
    const currentRoute = () => route(doc.defaultView?.location.hash);
    const onHiddenPage = () => {
        const current = currentRoute();
        return current.path === '/configurationpage' && current.params.get('name') === hiddenPage;
    };
    const selectionObserver = new MutationObserver(refresh);
    const mountObserver = new MutationObserver(refresh);
    function correct(link, selected, section) {
        if (!link) return;
        if (!snapshots.has(link)) snapshots.set(link, {
            selected: link.classList.contains('Mui-selected'), current: link.getAttribute('aria-current'), section
        });
        link.classList.toggle('Mui-selected', selected);
        if (selected) link.setAttribute('aria-current', 'page');
        else link.removeAttribute('aria-current');
    }
    function refresh() {
        if (signal.aborted || !onHiddenPage()) return;
        // Disconnect while writing so our own class changes do not feed an
        // observer loop. Only the plugin section receives attribute observation.
        selectionObserver.disconnect();
        for (const section of doc.querySelectorAll('ul[aria-labelledby="plugins-subheader"]')) {
            const primary = section.querySelector('a[href="#/configurationpage?name=AniDoki"]');
            const plugins = section.querySelector('a[href="#/dashboard/plugins"]');
            if (!primary || !plugins) continue;
            correct(primary, true, section);
            correct(plugins, false, section);
            selectionObserver.observe(section, { attributes: true, subtree: true, attributeFilter: ['class', 'href', 'aria-current'] });
        }
    }
    signal.addEventListener('abort', () => {
        selectionObserver.disconnect(); mountObserver.disconnect();
        const current = currentRoute();
        for (const [link, snapshot] of snapshots) {
            const primary = route(link.getAttribute('href')).params.get('name') === primaryPage;
            let selected = snapshot.selected;
            if (!onHiddenPage()) {
                // React may commit the new route before viewhide. Respect that
                // route rather than restoring the departed page's highlight.
                const mainPage = [...snapshot.section.querySelectorAll('a[href]')].some(candidate => {
                    const target = route(candidate.getAttribute('href'));
                    return target.path === '/configurationpage' && target.params.get('name') === current.params.get('name');
                });
                selected = primary ? current.path === '/configurationpage' && current.params.get('name') === primaryPage
                    : ['/dashboard/plugins', '/dashboard/plugins/repositories'].includes(current.path)
                        || current.path === '/configurationpage' && !mainPage;
            }
            link.classList.toggle('Mui-selected', selected);
            // Restore only the ARIA value this adapter owns; a newer value set
            // by the host or another page must survive cleanup. An old current
            // marker is eligible only while restoring the same route or when
            // this link is selected on the destination route.
            if (link.getAttribute('aria-current') === (primary ? 'page' : null)) {
                if (snapshot.current === null || !onHiddenPage() && !selected) link.removeAttribute('aria-current');
                else link.setAttribute('aria-current', snapshot.current);
            }
        }
        snapshots.clear();
    }, { once: true });
    refresh();
    mountObserver.observe(doc.body, { childList: true, subtree: true });
}
