/*
 * Seerr Bridge — web client.
 * Adds Seerr-powered rows to Jellyfin's home, search and item pages, with one-click 1080p requests.
 * Talks only to this Jellyfin server (/SeerrBridge/*); the Seerr API key never reaches the browser.
 */
(function () {
    'use strict';

    if (window.__seerrBridge) return;
    window.__seerrBridge = { version: '1.0.1' };

    const S = { UNKNOWN: 1, PENDING: 2, PROCESSING: 3, PARTIAL: 4, AVAILABLE: 5, BLOCKED: 6, DELETED: 7 };
    const TICK_MS = 500;
    const SEARCH_DEBOUNCE_MS = 450;

    let cfg = null;
    let storage = null;
    let storageAt = 0;
    const memo = new Map(); // url -> { at, promise }
    const search = { value: '', changedAt: 0 };

    // ------------------------------------------------------------------ styles

    const CSS = `
.sb-section { margin-bottom: 1.8em; }
.sb-section .sectionTitle { display: flex; align-items: center; gap: .5em; }
.sb-chip { font-size: .55em; font-weight: 600; letter-spacing: .06em; text-transform: uppercase; padding: .25em .6em; border-radius: 1em; background: rgba(0,164,220,.18); color: #00a4dc; }
.sb-row { display: flex; gap: 1em; overflow-x: auto; overflow-y: hidden; scroll-snap-type: x proximity; padding-bottom: .6em; scrollbar-width: thin; }
.sb-row::-webkit-scrollbar { height: 6px; } .sb-row::-webkit-scrollbar-thumb { background: rgba(255,255,255,.2); border-radius: 3px; }
.sb-card { flex: 0 0 auto; width: clamp(110px, 11vw, 170px); scroll-snap-align: start; cursor: pointer; outline: none; }
.sb-poster { position: relative; aspect-ratio: 2 / 3; border-radius: .4em; overflow: hidden; background: #222 center / cover no-repeat; box-shadow: 0 .2em .6em rgba(0,0,0,.4); transition: transform .15s ease, box-shadow .15s ease; }
.sb-card:hover .sb-poster, .sb-card:focus-visible .sb-poster { transform: translateY(-3px); box-shadow: 0 .4em 1em rgba(0,0,0,.55), 0 0 0 2px #00a4dc; }
.sb-poster .sb-ph { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; padding: .6em; text-align: center; font-size: .9em; opacity: .6; }
.sb-badge { position: absolute; top: .4em; left: .4em; font-size: .7em; font-weight: 600; padding: .2em .55em; border-radius: .3em; background: rgba(0,0,0,.72); color: #fff; backdrop-filter: blur(4px); }
.sb-badge.ok { background: rgba(46,160,67,.9); } .sb-badge.wait { background: rgba(210,153,34,.92); } .sb-badge.dl { background: rgba(0,164,220,.92); }
.sb-type { position: absolute; top: .4em; right: .4em; font-size: .62em; font-weight: 700; padding: .2em .45em; border-radius: .3em; background: rgba(0,0,0,.6); color: #ddd; letter-spacing: .05em; }
.sb-actions { position: absolute; left: 0; right: 0; bottom: 0; padding: 1.6em .45em .45em; background: linear-gradient(transparent, rgba(0,0,0,.85)); opacity: 0; transition: opacity .15s ease; }
.sb-card:hover .sb-actions, .sb-card:focus-within .sb-actions, .sb-touch .sb-actions { opacity: 1; }
.sb-btn { width: 100%; border: 0; border-radius: .35em; padding: .5em .6em; font: inherit; font-size: .8em; font-weight: 600; cursor: pointer; color: #fff; background: #00a4dc; transition: filter .15s; }
.sb-btn:hover:not([disabled]) { filter: brightness(1.15); }
.sb-btn[disabled] { cursor: default; background: rgba(255,255,255,.18); color: rgba(255,255,255,.8); }
.sb-btn.play { background: #2ea043; } .sb-btn.busy { opacity: .7; cursor: progress; }
.sb-cap { padding: .45em .1em 0; }
.sb-cap .t { font-size: .9em; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.sb-cap .y { font-size: .78em; opacity: .6; }
.sb-skel .sb-poster { background: linear-gradient(90deg, #222 0%, #2e2e2e 50%, #222 100%); background-size: 200% 100%; animation: sb-sh 1.2s infinite; }
@keyframes sb-sh { to { background-position: -200% 0; } }
.sb-note { opacity: .6; font-size: .9em; padding: .3em 0 1em; }
.sb-modal { position: fixed; inset: 0; z-index: 9999; display: flex; align-items: center; justify-content: center; background: rgba(0,0,0,.7); backdrop-filter: blur(6px); animation: sb-in .15s ease; }
@keyframes sb-in { from { opacity: 0; } }
.sb-dialog { position: relative; width: min(960px, 94vw); max-height: 90vh; overflow: auto; border-radius: .8em; background: #181818; color: #eee; box-shadow: 0 1em 3em rgba(0,0,0,.6); }
.sb-hero { position: relative; min-height: 220px; background: #111 center / cover no-repeat; }
.sb-hero::after { content: ''; position: absolute; inset: 0; background: linear-gradient(180deg, rgba(24,24,24,.15) 0%, #181818 100%); }
.sb-hero-inner { position: relative; z-index: 1; display: flex; gap: 1.4em; padding: 2em 2em 1em; align-items: flex-end; }
.sb-hero-inner .sb-poster { width: 150px; flex: 0 0 auto; }
.sb-hero h2 { margin: 0 0 .2em; font-size: 1.8em; }
.sb-meta { opacity: .75; margin-bottom: .8em; }
.sb-hero .sb-btn { width: auto; padding: .7em 1.4em; font-size: .95em; margin-right: .5em; }
.sb-link { display: inline-block; padding: .7em 1.2em; border-radius: .35em; background: rgba(255,255,255,.12); color: #fff !important; text-decoration: none; font-weight: 600; font-size: .95em; }
.sb-body { padding: 0 2em 1.5em; }
.sb-body p { line-height: 1.5; opacity: .9; max-width: 70ch; }
.sb-body .sb-row { padding-left: 0; }
.sb-close { position: absolute; top: .6em; right: .6em; z-index: 2; width: 2.2em; height: 2.2em; border: 0; border-radius: 50%; background: rgba(0,0,0,.55); color: #fff; font-size: 1.1em; cursor: pointer; }
.sb-toast { position: fixed; left: 50%; bottom: 2em; z-index: 10000; transform: translateX(-50%); padding: .8em 1.3em; border-radius: .5em; background: #2b2b2b; color: #fff; box-shadow: 0 .5em 1.5em rgba(0,0,0,.5); max-width: 90vw; animation: sb-in .15s ease; }
.sb-toast.err { background: #8b1d1d; } .sb-toast.ok { background: #1f6f35; }
@media (max-width: 600px) { .sb-hero-inner { flex-direction: column; align-items: flex-start; padding: 1.2em; } .sb-hero-inner .sb-poster { width: 110px; } .sb-body { padding: 0 1.2em 1.2em; } }
`;

    // ------------------------------------------------------------------ utils

    function h(tag, attrs, ...children) {
        const node = document.createElement(tag);
        for (const [k, v] of Object.entries(attrs || {})) {
            if (v == null || v === false) continue;
            if (k === 'class') node.className = v;
            else if (k === 'style') node.style.cssText = v;
            else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
            else node.setAttribute(k, v === true ? '' : v);
        }
        for (const c of children.flat()) {
            if (c == null || c === false) continue;
            node.append(c instanceof Node ? c : document.createTextNode(String(c)));
        }
        return node;
    }

    function toast(msg, kind) {
        document.querySelectorAll('.sb-toast').forEach((t) => t.remove());
        const t = h('div', { class: 'sb-toast ' + (kind || '') }, msg);
        document.body.append(t);
        setTimeout(() => t.remove(), 4500);
    }

    function api() { return window.ApiClient; }

    async function call(path, query, method) {
        const client = api();
        const url = client.getUrl(path, query);
        const res = await fetch(url, {
            method: method || 'GET',
            headers: { Authorization: 'MediaBrowser Token="' + client.accessToken() + '"', Accept: 'application/json' },
        });
        let data = null;
        try { data = await res.json(); } catch (e) { /* empty body */ }
        if (!res.ok) {
            const err = new Error((data && (data.message || data.Message)) || 'HTTP ' + res.status);
            err.status = res.status;
            throw err;
        }
        return data;
    }

    function cached(path, query, ttlMs) {
        const key = path + '?' + new URLSearchParams(query || {}).toString();
        const hit = memo.get(key);
        if (hit && Date.now() - hit.at < ttlMs) return hit.promise;
        const promise = call(path, query).catch((e) => { memo.delete(key); throw e; });
        memo.set(key, { at: Date.now(), promise });
        return promise;
    }

    const bridge = (p, q, ttl) => cached('SeerrBridge/' + p, q, ttl == null ? 5 * 60e3 : ttl);

    async function refreshStorage(force) {
        if (!force && storage && Date.now() - storageAt < 60e3) return storage;
        try {
            storage = await call('SeerrBridge/Storage');
            storageAt = Date.now();
        } catch (e) {
            storage = null;
        }
        return storage;
    }

    function route() {
        const raw = (location.hash || '').replace(/^#!?\/?/, '');
        const qi = raw.indexOf('?');
        const path = (qi < 0 ? raw : raw.slice(0, qi)).replace(/\.html$/, '').toLowerCase();
        return { path, params: new URLSearchParams(qi < 0 ? '' : raw.slice(qi + 1)) };
    }

    function activePage() {
        const pages = [...document.querySelectorAll('.mainAnimatedPage, [data-role="page"]')]
            .filter((p) => !p.classList.contains('hide') && p.getClientRects().length > 0);
        return pages[pages.length - 1] || null;
    }

    function goToItem(id) {
        closeModal();
        location.hash = '#/details?id=' + encodeURIComponent(id);
    }

    // ------------------------------------------------------------------ cards

    function statusBadge(m) {
        switch (m.status) {
            case S.AVAILABLE: return h('span', { class: 'sb-badge ok' }, 'In library');
            case S.PARTIAL: return h('span', { class: 'sb-badge ok' }, 'Partial');
            case S.PROCESSING: return h('span', { class: 'sb-badge dl' }, 'Downloading');
            case S.PENDING: return h('span', { class: 'sb-badge wait' }, 'Requested');
            default: return null;
        }
    }

    function buttonState(m) {
        if (m.status === S.AVAILABLE) {
            return m.jellyfinId ? { label: '▶ Play', cls: 'play' } : { label: 'In library', disabled: true };
        }
        if (m.status === S.PENDING) return { label: 'Requested', disabled: true };
        if (m.status === S.PROCESSING) return { label: 'Downloading…', disabled: true };
        if (m.status === S.BLOCKED) return { label: 'Unavailable', disabled: true };

        const st = storage && storage[m.mediaType];
        if (st && !st.ok) {
            const why = st.reason === 'not-configured'
                ? 'No ' + (m.mediaType === 'movie' ? 'Radarr' : 'Sonarr') + ' server in Seerr'
                : 'Not enough free space' + (st.freeGb != null ? ' (' + st.freeGb + ' GB left)' : '');
            return { label: 'Storage full', disabled: true, title: why };
        }
        const label = m.status === S.PARTIAL ? '⬇ Get the rest · 1080p' : '⬇ Download 1080p';
        return { label, title: st && st.profile ? 'Quality profile: ' + st.profile : 'Request in 1080p' };
    }

    function paintButton(btn, m) {
        const s = buttonState(m);
        btn.textContent = s.label;
        btn.disabled = !!s.disabled;
        btn.className = 'sb-btn' + (s.cls ? ' ' + s.cls : '');
        btn.title = s.title || '';
    }

    function syncMedia(m) {
        // Update every card/button showing this title (rows, modal…).
        document.querySelectorAll('[data-sb="' + m.mediaType + ':' + m.id + '"]').forEach((node) => {
            if (node._sbMedia) node._sbMedia.status = m.status;
            const btn = node.matches('.sb-btn') ? node : node.querySelector('.sb-btn');
            if (btn) paintButton(btn, m);
            const old = node.querySelector('.sb-badge');
            const badge = statusBadge(m);
            if (old) old.remove();
            const poster = node.querySelector('.sb-poster');
            if (badge && poster) poster.prepend(badge);
        });
    }

    async function onAction(m, btn) {
        if (m.status === S.AVAILABLE && m.jellyfinId) return goToItem(m.jellyfinId);
        if (btn.disabled || btn.classList.contains('busy')) return;
        btn.classList.add('busy');
        btn.textContent = 'Requesting…';
        try {
            const res = await call('SeerrBridge/Request', { mediaType: m.mediaType, tmdbId: m.id }, 'POST');
            m.status = res.mediaStatus || (res.requestStatus === 2 ? S.PROCESSING : S.PENDING);
            toast('“' + m.title + '” — ' + (res.message || 'requested'), 'ok');
            memo.clear();
        } catch (e) {
            toast(e.message || 'Request failed', 'err');
            if (e.status === 507) await refreshStorage(true);
        } finally {
            btn.classList.remove('busy');
            syncMedia(m);
            refreshStorage(true);
        }
    }

    function actionButton(m) {
        const btn = h('button', { class: 'sb-btn', type: 'button' });
        paintButton(btn, m);
        btn.addEventListener('click', (e) => { e.preventDefault(); e.stopPropagation(); onAction(m, btn); });
        return btn;
    }

    function card(m) {
        const poster = h('div', { class: 'sb-poster', style: m.poster ? 'background-image:url("' + m.poster + '")' : null },
            m.poster ? null : h('div', { class: 'sb-ph' }, m.title),
            statusBadge(m),
            h('span', { class: 'sb-type' }, m.mediaType === 'tv' ? 'SERIES' : 'MOVIE'),
            h('div', { class: 'sb-actions' }, actionButton(m)));
        const node = h('div', { class: 'sb-card', tabindex: 0, title: m.title, 'data-sb': m.mediaType + ':' + m.id },
            poster,
            h('div', { class: 'sb-cap' }, h('div', { class: 't' }, m.title), h('div', { class: 'y' }, m.year || '')));
        node._sbMedia = m;
        const open = () => (m.status === S.AVAILABLE && m.jellyfinId ? goToItem(m.jellyfinId) : openModal(m));
        node.addEventListener('click', open);
        node.addEventListener('keydown', (e) => { if (e.key === 'Enter') open(); });
        return node;
    }

    function skeletons(n) {
        return Array.from({ length: n }, () => h('div', { class: 'sb-card sb-skel' }, h('div', { class: 'sb-poster' })));
    }

    /** Builds a titled horizontal row and fills it from a promise of { results }. */
    function row(title, loader, opts) {
        opts = opts || {};
        const list = h('div', { class: 'sb-row' + (opts.bare ? '' : ' padded-left padded-right') }, skeletons(8));
        const section = h('div', { class: 'verticalSection sb-section' },
            h('div', { class: 'sectionTitleContainer sectionTitleContainer-cards' + (opts.bare ? '' : ' padded-left') },
                h('h2', { class: 'sectionTitle sectionTitle-cards' }, title, h('span', { class: 'sb-chip' }, 'Seerr'))),
            list);
        Promise.all([loader(), refreshStorage()])
            .then(([data]) => {
                let items = (data && data.results) || [];
                if (opts.filter) items = items.filter(opts.filter);
                if (!items.length) {
                    if (opts.emptyText) list.replaceChildren(h('div', { class: 'sb-note' }, opts.emptyText));
                    else section.remove();
                    return;
                }
                list.replaceChildren(...items.slice(0, opts.limit || 30).map(card));
            })
            .catch((e) => {
                if (opts.quiet) section.remove();
                else list.replaceChildren(h('div', { class: 'sb-note' }, 'Seerr: ' + e.message));
            });
        return section;
    }

    // ------------------------------------------------------------------ modal

    function closeModal() {
        document.querySelectorAll('.sb-modal').forEach((m) => m.remove());
        document.removeEventListener('keydown', escClose, true);
    }

    function escClose(e) {
        if (e.key === 'Escape') { e.stopPropagation(); closeModal(); }
    }

    function openModal(m) {
        closeModal();
        const btn = actionButton(m);
        const hero = h('div', { class: 'sb-hero', style: m.backdrop ? 'background-image:url("' + m.backdrop + '")' : null },
            h('div', { class: 'sb-hero-inner' },
                h('div', { class: 'sb-poster', style: m.poster ? 'background-image:url("' + m.poster + '")' : null }),
                h('div', null,
                    h('h2', null, m.title),
                    h('div', { class: 'sb-meta' }, [m.year, m.mediaType === 'tv' ? 'Series' : 'Movie',
                        m.rating ? '★ ' + m.rating.toFixed(1) : null].filter(Boolean).join(' · ')),
                    h('div', { 'data-sb': m.mediaType + ':' + m.id }, btn,
                        cfg.publicUrl ? h('a', { class: 'sb-link', href: cfg.publicUrl + '/' + m.mediaType + '/' + m.id, target: '_blank', rel: 'noopener' }, 'Open in Seerr') : null))));
        const body = h('div', { class: 'sb-body' },
            m.overview ? h('p', null, m.overview) : null,
            row('More like this', () => bridge('Recommendations/' + m.mediaType + '/' + m.id, null, 30 * 60e3), { bare: true, quiet: true, limit: 20 }));
        const dialog = h('div', { class: 'sb-dialog', role: 'dialog', 'aria-modal': 'true', 'aria-label': m.title },
            h('button', { class: 'sb-close', type: 'button', 'aria-label': 'Close', onclick: closeModal }, '✕'), hero, body);
        const overlay = h('div', { class: 'sb-modal', onclick: (e) => { if (e.target === overlay) closeModal(); } }, dialog);
        document.body.append(overlay);
        document.addEventListener('keydown', escClose, true);
        btn.focus();
    }

    // ------------------------------------------------------------------ personal seeds

    async function personalSeeds() {
        const client = api();
        const userId = client.getCurrentUserId();
        const items = (q) => call('Items', Object.assign({ userId, Recursive: true, Fields: 'ProviderIds', EnableImages: false, EnableUserData: false }, q))
            .then((r) => (r && r.Items) || []).catch(() => []);

        const [movies, favourites, episodes] = await Promise.all([
            items({ IncludeItemTypes: 'Movie', Filters: 'IsPlayed', SortBy: 'DatePlayed', SortOrder: 'Descending', Limit: 6 }),
            items({ IncludeItemTypes: 'Movie,Series', Filters: 'IsFavorite', SortBy: 'Random', Limit: 4 }),
            items({ IncludeItemTypes: 'Episode', Filters: 'IsPlayed', SortBy: 'DatePlayed', SortOrder: 'Descending', Limit: 40, Fields: 'SeriesId' }),
        ]);
        const seriesIds = [...new Set(episodes.map((e) => e.SeriesId).filter(Boolean))].slice(0, 5);
        const series = seriesIds.length ? await items({ Ids: seriesIds.join(',') }) : [];

        const out = { movies: new Set(), tv: new Set() };
        for (const it of [...movies, ...favourites, ...series]) {
            const tmdb = it.ProviderIds && (it.ProviderIds.Tmdb || it.ProviderIds.tmdb);
            if (!tmdb) continue;
            (it.Type === 'Series' ? out.tv : out.movies).add(tmdb);
        }
        return { movies: [...out.movies].join(','), tv: [...out.tv].join(',') };
    }

    function forYouLoader() {
        const key = 'sb-foryou-' + api().getCurrentUserId();
        try {
            const c = JSON.parse(sessionStorage.getItem(key) || 'null');
            if (c && Date.now() - c.at < 30 * 60e3) return Promise.resolve(c.data);
        } catch (e) { /* ignore */ }
        return personalSeeds().then((seeds) => {
            if (!seeds.movies && !seeds.tv) return { results: [] };
            return call('SeerrBridge/ForYou', seeds).then((data) => {
                try { sessionStorage.setItem(key, JSON.stringify({ at: Date.now(), data })); } catch (e) { /* quota */ }
                return data;
            });
        });
    }

    // ------------------------------------------------------------------ page renderers

    const notInLibrary = (m) => m.status !== S.AVAILABLE;

    function renderHome(root) {
        if (cfg.forYou) root.append(row('Recommended for you', forYouLoader, { quiet: true }));
        root.append(
            row('Trending', () => bridge('Discover/trending'), { filter: notInLibrary }),
            row('Popular movies', () => bridge('Discover/movies'), { filter: notInLibrary }),
            row('Popular series', () => bridge('Discover/tv'), { filter: notInLibrary }),
            row('Coming soon', () => bridge('Discover/upcoming'), { quiet: true }));
    }

    function renderSearch(root, query) {
        root.append(row('Not in your library? Request it', () => bridge('Search', { query }, 2 * 60e3),
            { emptyText: 'No results on Seerr for “' + query + '”.' }));
    }

    async function renderDetails(root, itemId) {
        const client = api();
        let item = await client.getItem(client.getCurrentUserId(), itemId);
        if (item && (item.Type === 'Season' || item.Type === 'Episode') && item.SeriesId) {
            item = await client.getItem(client.getCurrentUserId(), item.SeriesId);
        }
        if (!item || !['Movie', 'Series'].includes(item.Type)) return;
        const tmdb = item.ProviderIds && (item.ProviderIds.Tmdb || item.ProviderIds.tmdb);
        if (!tmdb) return;
        const type = item.Type === 'Series' ? 'tv' : 'movie';
        root.append(row('More like “' + item.Name + '”', () => bridge('Recommendations/' + type + '/' + tmdb, null, 30 * 60e3), { quiet: true }));
    }

    function searchQuery(page, r) {
        const fromUrl = r.params.get('query') || r.params.get('q');
        if (fromUrl) return fromUrl.trim();
        const input = page.querySelector('input[type="search"], .searchfields input, #searchTextInput');
        return input ? input.value.trim() : '';
    }

    /** Where to mount our content on each page type (null = page not ready yet). */
    function mountPoint(kind, page) {
        if (kind === 'home') {
            const sections = page.querySelector('.tabContent:not(.hide) .homeSectionsContainer, .homeSectionsContainer');
            return sections && sections.children.length ? { after: sections } : null;
        }
        if (kind === 'details') {
            const similar = page.querySelector('#similarCollapsible');
            if (similar) return { after: similar };
            const content = page.querySelector('.detailPageSecondaryContainer, .detailPageContent');
            return content ? { inside: content } : null;
        }
        if (kind === 'search') {
            const results = page.querySelector('.searchResults');
            return results ? { after: results } : { inside: page.querySelector('.padded-top, .content-primary') || page };
        }
        return null;
    }

    function tick() {
        if (!cfg || !cfg.configured) return;
        const page = activePage();
        if (!page) return;
        const r = route();

        let kind = null;
        let key = null;
        let arg = null;
        if ((r.path === 'home' || r.path === '') && cfg.homeRows) {
            kind = 'home'; key = 'home';
        } else if ((r.path === 'details' || r.path === 'item') && cfg.details && r.params.get('id')) {
            kind = 'details'; arg = r.params.get('id'); key = 'details:' + arg;
        } else if (r.path === 'search' && cfg.search) {
            const q = searchQuery(page, r);
            if (q !== search.value) { search.value = q; search.changedAt = Date.now(); }
            if (Date.now() - search.changedAt < SEARCH_DEBOUNCE_MS) return;
            kind = 'search'; arg = q; key = 'search:' + q;
        }

        const existing = page.querySelector('.sb-root');
        if (!kind || (kind === 'search' && !arg)) { if (existing) existing.remove(); return; }
        if (existing && existing.dataset.key === key) return;

        const mount = mountPoint(kind, page);
        if (!mount) return;
        if (existing) existing.remove();

        const root = h('div', { class: 'sb-root', 'data-key': key });
        if (mount.after) mount.after.after(root); else mount.inside.append(root);

        try {
            if (kind === 'home') renderHome(root);
            else if (kind === 'search') renderSearch(root, arg);
            else if (kind === 'details') renderDetails(root, arg).catch(() => root.remove());
        } catch (e) {
            console.warn('[SeerrBridge]', e);
        }
    }

    // ------------------------------------------------------------------ boot

    async function boot() {
        const client = api();
        if (!client || !client.accessToken || !client.accessToken() || !client.getCurrentUserId()) {
            return setTimeout(boot, 800);
        }
        try {
            cfg = await call('SeerrBridge/Config');
        } catch (e) {
            console.warn('[SeerrBridge] could not load config', e);
            return setTimeout(boot, 10e3);
        }
        if (!cfg.configured) {
            console.info('[SeerrBridge] not configured yet — Dashboard → Plugins → Seerr Bridge');
            return;
        }
        console.info('[SeerrBridge] ' + window.__seerrBridge.version + ' active', cfg);
        document.head.append(h('style', { id: 'seerr-bridge-css' }, CSS));
        if (matchMedia('(hover: none)').matches) document.documentElement.classList.add('sb-touch');
        setInterval(tick, TICK_MS);
        window.addEventListener('hashchange', () => { closeModal(); setTimeout(tick, 50); });
        document.addEventListener('viewshow', () => setTimeout(tick, 50));
        tick();
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot);
    else boot();
})();
