/*
 * Seerr Bridge — web client.
 * Adds Seerr-powered rows to Jellyfin's home, search and item pages, with one-click 1080p requests.
 * Talks only to this Jellyfin server (/SeerrBridge/*); the Seerr API key never reaches the browser.
 */
(function () {
    'use strict';

    if (window.__seerrBridge) return;
    window.__seerrBridge = { version: '1.5.0' };

    const S = { UNKNOWN: 1, PENDING: 2, PROCESSING: 3, PARTIAL: 4, AVAILABLE: 5, BLOCKED: 6, DELETED: 7 };
    const TICK_MS = 500;
    const SEARCH_DEBOUNCE_MS = 450;

    let cfg = null;
    let storage = null;
    let storageAt = 0;
    const memo = new Map(); // url -> { at, promise }
    const search = { value: '', changedAt: 0 };

    // ------------------------------------------------------------------ styles

    // Only layout glue lives here. Colours, fonts, card shapes, hover overlays, indicators and
    // buttons come from Jellyfin's own classes, so the active theme / skin styles them like native rows.
    const CSS = `
.sb-section .sb-fallback { overflow-x: auto; overflow-y: hidden; scrollbar-width: none; -ms-overflow-style: none; }
.sb-section .sb-fallback::-webkit-scrollbar { display: none; }
.sb-section .scrollSlider { display: flex; flex-wrap: nowrap; }
.sb-section .sb-placeholder .cardImageContainer { opacity: .35; }
.sb-card { cursor: pointer; }
.sb-card .cardOverlayContainer { display: flex; align-items: center; justify-content: center; }
.sb-card .cardOverlayButton[disabled] { opacity: .55; cursor: default; }
.sb-note { opacity: .7; padding: .5em 0 1.5em; }
.sb-hub-tabs { margin: .5em 0 1em; }
.sb-hub-tabs .emby-tabs-slider { display: flex; gap: .25em; }
.sb-hub-search { margin-bottom: 1em; }
.sb-more { margin: 1em 0 2em; }
.sb-req-head { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: .5em; }
.sb-req-scope { display: flex; gap: .4em; padding: 0 !important; }
.sb-req-scope .emby-button { margin: 0; }
.sb-req-summary { margin: -.3em 0 1em; }
.sb-req { align-items: flex-start; }
.sb-req .sb-req-img { width: 4.5em; height: 6.75em; flex: 0 0 auto; background-size: cover; background-position: center; border-radius: .2em; }
.sb-req h3 { margin: 0 0 .2em; font-size: 1.1em; font-weight: 500; }
.sb-req-state { display: flex; align-items: center; gap: .35em; margin-top: .3em; }
.sb-req-state .material-icons { font-size: 1.1em; }
.sb-dl { margin-top: .5em; max-width: 40em; }
.sb-dl .sb-progress { position: relative; height: .35em; border-radius: .2em; overflow: hidden; }
.sb-dl .sb-progress .itemProgressBarForeground { height: 100%; }
.sb-dl-facts { margin-top: .35em; }
.sb-req-actions { display: flex; align-items: center; }
.sb-seasons { margin-top: .8em; border-top: 1px solid rgba(128,128,128,.25); }
.sb-season { display: flex; align-items: center; gap: 1em; padding: .55em 0; border-bottom: 1px solid rgba(128,128,128,.15); }
.sb-season-main { flex: 1 1 auto; min-width: 0; }
.sb-season .sb-req-state { margin-top: .15em; }
.sb-season .sb-dl { margin-top: .35em; }
.sb-season-actions { display: flex; align-items: center; flex: 0 0 auto; }
.sb-modal { position: fixed; inset: 0; z-index: 1100; display: flex; align-items: center; justify-content: center; background: rgba(0,0,0,.6); }
.sb-modal .sb-dialog { position: relative; width: min(960px, 94vw); max-height: 90vh; overflow: auto; }
.sb-hero { position: relative; background: center / cover no-repeat; }
.sb-hero::after { content: ''; position: absolute; inset: 0; background: linear-gradient(180deg, rgba(0,0,0,.25), rgba(0,0,0,.85)); }
.sb-hero-inner { position: relative; z-index: 1; display: flex; gap: 1.5em; align-items: flex-end; padding: 2.5em 2em 1.2em; color: #fff; }
.sb-hero-inner .card { width: 150px; flex: 0 0 auto; margin: 0; }
.sb-hero h2 { margin: 0 0 .2em; font-size: 1.8em; }
.sb-hero .sb-meta { opacity: .8; margin-bottom: 1em; }
.sb-hero .sb-buttons { display: flex; flex-wrap: wrap; gap: .5em; }
.sb-hero .sb-buttons .emby-button { margin: 0; }
.sb-body { padding: 0 2em 1em; }
.sb-body p { line-height: 1.5; max-width: 70ch; }
.sb-close { position: absolute; top: .5em; right: .5em; z-index: 2; color: #fff; }
.sb-toast { position: fixed; left: 50%; bottom: 2em; z-index: 1200; transform: translateX(-50%); max-width: 90vw; padding: .8em 1.3em; border-radius: .3em; background: #333; color: #fff; box-shadow: 0 .3em 1em rgba(0,0,0,.4); }
.sb-toast.err { background: #a12222; }
@media (max-width: 600px) { .sb-hero-inner { flex-direction: column; align-items: flex-start; padding: 2em 1.2em 1em; } .sb-hero-inner .card { width: 110px; } .sb-body { padding: 0 1.2em 1em; } }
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
        const t = h('div', { class: 'sb-toast ' + (kind || ''), role: 'status' }, msg);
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

    // ------------------------------------------------------------------ cards (native Jellyfin markup)

    const key = (m) => m.mediaType + ':' + m.id;
    const icon = (name) => h('span', { class: 'material-icons ' + name, 'aria-hidden': 'true' });

    function state(m) {
        if (m.status === S.AVAILABLE) {
            return m.jellyfinId ? { label: 'Play', icon: 'play_arrow', primary: true } : { label: 'In library', icon: 'check', disabled: true };
        }
        if (m.status === S.PENDING) return { label: 'Requested', icon: 'schedule', disabled: true };
        if (m.status === S.PROCESSING) return { label: 'Downloading', icon: 'hourglass_empty', disabled: true };
        if (m.status === S.BLOCKED) return { label: 'Unavailable', icon: 'block', disabled: true };

        const st = storage && storage[m.mediaType];
        if (st && !st.ok) {
            const why = st.reason === 'not-configured'
                ? 'No ' + (m.mediaType === 'movie' ? 'Radarr' : 'Sonarr') + ' server in Seerr'
                : 'Not enough free space' + (st.freeGb != null ? ' (' + st.freeGb + ' GB left)' : '');
            return { label: 'Storage full', icon: 'block', disabled: true, title: why };
        }
        return {
            label: m.mediaType === 'tv' && cfg.tvFirstSeasonOnly
                ? (m.status === S.PARTIAL ? 'Download next season · 1080p' : 'Download season 1 · 1080p')
                : (m.status === S.PARTIAL ? 'Get the rest in 1080p' : 'Download 1080p'),
            icon: 'file_download',
            primary: true,
            title: st && st.profile ? 'Quality profile: ' + st.profile : null,
        };
    }

    function indicator(m) {
        const map = {
            [S.AVAILABLE]: ['playedIndicator', 'check', 'In your library'],
            [S.PARTIAL]: ['playedIndicator', 'check', 'Partly in your library'],
            [S.PROCESSING]: ['countIndicator', 'hourglass_empty', 'Downloading'],
            [S.PENDING]: ['countIndicator', 'schedule', 'Requested'],
        };
        const hit = map[m.status];
        if (!hit) return null;
        return h('div', { class: hit[0] + ' indicator', title: hit[2] }, h('span', { class: 'material-icons indicatorIcon ' + hit[1], 'aria-hidden': 'true' }));
    }

    /** Paints a request button. Icon buttons live in card overlays, text buttons in the popup. */
    function paintButton(btn, m) {
        const s = state(m);
        btn.disabled = !!s.disabled;
        btn.title = s.title || s.label;
        btn.setAttribute('aria-label', s.label);
        if (btn.dataset.kind === 'icon') {
            btn.replaceChildren(h('span', { class: 'material-icons cardOverlayButtonIcon cardOverlayButtonIcon-hover ' + s.icon, 'aria-hidden': 'true' }));
        } else {
            btn.className = 'emby-button raised' + (s.primary && !s.disabled ? ' button-submit' : '');
            btn.replaceChildren(icon(s.icon), h('span', null, s.label));
        }
    }

    function syncMedia(m) {
        document.querySelectorAll('[data-sb="' + key(m) + '"]').forEach((node) => {
            if (node._sbMedia) node._sbMedia.status = m.status;
            node.querySelectorAll('.sb-action').forEach((btn) => paintButton(btn, m));
            const ind = node.querySelector('.cardIndicators');
            if (ind) ind.replaceChildren(...[indicator(m)].filter(Boolean));
        });
    }

    async function onAction(m, btn) {
        if (m.status === S.AVAILABLE && m.jellyfinId) return goToItem(m.jellyfinId);
        if (btn.disabled || btn.dataset.busy) return;
        btn.dataset.busy = '1';
        btn.disabled = true;
        try {
            const res = await call('SeerrBridge/Request', { mediaType: m.mediaType, tmdbId: m.id }, 'POST');
            m.status = res.mediaStatus || (res.requestStatus === 2 ? S.PROCESSING : S.PENDING);
            toast('“' + m.title + '” — ' + (res.message || 'requested'));
            memo.clear();
        } catch (e) {
            toast(e.message || 'Request failed', 'err');
            if (e.status === 507) await refreshStorage(true);
        } finally {
            delete btn.dataset.busy;
            syncMedia(m);
            refreshStorage(true);
        }
    }

    function actionButton(m, kind) {
        const btn = kind === 'icon'
            ? h('button', { type: 'button', class: 'sb-action cardOverlayButton cardOverlayButton-hover cardOverlayFab-primary paper-icon-button-light', 'data-kind': 'icon' })
            : h('button', { type: 'button', class: 'sb-action emby-button raised', 'data-kind': 'text' });
        paintButton(btn, m);
        btn.addEventListener('click', (e) => { e.preventDefault(); e.stopPropagation(); onAction(m, btn); });
        return btn;
    }

    function cardImage(m) {
        return h('div', {
            class: 'cardImageContainer coveredImage cardContent' + (m.poster ? '' : ' defaultCardBackground defaultCardBackground' + (1 + (m.id % 5))),
            style: m.poster ? 'background-image:url("' + m.poster + '")' : null,
            role: 'img',
            'aria-label': m.title,
        },
        m.poster ? null : h('div', { class: 'cardText cardDefaultText' }, m.title),
        h('div', { class: 'cardIndicators' }, indicator(m)));
    }

    const isHoverLayout = () => !/\blayout-(mobile|tv)\b/.test(document.documentElement.className);

    /**
     * Same DOM as jellyfin-web's cardBuilder for an overflow portrait card, so themes and other plugins
     * (e.g. Jellyfin Enhanced) treat it like any other card. Titles already in the library carry their real
     * Jellyfin data-id/data-type/data-serverid; titles that aren't don't get a data-id, so plugins that look
     * items up by id leave them alone. Extra hooks: data-sb (mediaType:tmdbId), data-sb-type, data-sb-status.
     */
    function card(m, opts) {
        opts = opts || {};
        const shape = opts.shape || 'overflowPortrait';
        const attrs = {
            class: 'card ' + shape + 'Card' + (isHoverLayout() ? ' card-hoverable' : '') + ' card-withuserdata sb-card',
            'data-index': opts.index != null ? opts.index : 0,
            'data-prefix': '',
            'data-sb': key(m),
            'data-sb-type': m.mediaType,
            'data-sb-status': m.status,
            title: m.title,
        };
        if (m.jellyfinId) {
            Object.assign(attrs, {
                'data-id': m.jellyfinId,
                'data-serverid': api().serverId(),
                'data-type': m.mediaType === 'tv' ? 'Series' : 'Movie',
                'data-isfolder': m.mediaType === 'tv' ? 'true' : 'false',
            });
        }
        const node = h('div', attrs,
            h('div', { class: 'cardBox cardBox-bottompadded' },
                h('div', { class: 'cardScalable' },
                    h('div', { class: 'cardPadder cardPadder-' + shape }),
                    cardImage(m),
                    opts.noOverlay ? null : h('div', { class: 'cardOverlayContainer' }, actionButton(m, 'icon'))),
                opts.noFooter ? null : h('div', { class: 'cardFooter' },
                    h('div', { class: 'cardText cardTextCentered cardText-first' }, h('bdi', null, m.title)),
                    h('div', { class: 'cardText cardTextCentered cardText-secondary' }, h('bdi', null, m.year || ' ')))));
        node._sbMedia = m;
        if (!opts.noOverlay) {
            const open = () => (m.status === S.AVAILABLE && m.jellyfinId ? goToItem(m.jellyfinId) : openModal(m));
            node.tabIndex = 0;
            node.addEventListener('click', open);
            node.addEventListener('keydown', (e) => { if (e.key === 'Enter' && e.target === node) open(); });
        }
        return node;
    }

    function placeholders(n, shape) {
        shape = shape || 'overflowPortrait';
        return Array.from({ length: n }, (_, i) => h('div', { class: 'card ' + shape + 'Card sb-placeholder', 'data-index': i },
            h('div', { class: 'cardBox cardBox-bottompadded' },
                h('div', { class: 'cardScalable' },
                    h('div', { class: 'cardPadder cardPadder-' + shape }),
                    h('div', { class: 'cardImageContainer cardContent defaultCardBackground defaultCardBackground' + (1 + (i % 5)) })),
                h('div', { class: 'cardFooter' }, h('div', { class: 'cardText cardTextCentered' }, ' ')))));
    }

    /**
     * Section markup copied from jellyfin-web for each place a row can appear:
     * home (homesections), search (SearchResultsRow) and details ("More like this").
     * The items container is a plain .itemsContainer (not is="emby-itemscontainer") so Jellyfin's
     * item click / multi-select handlers don't treat Seerr titles as library items.
     */
    const SECTION_TEMPLATES = {
        home: {
            cls: 'verticalSection',
            html: '<div class="sectionTitleContainer sectionTitleContainer-cards padded-left"><h2 class="sectionTitle sectionTitle-cards"></h2></div>' +
                '<div is="emby-scroller" class="padded-top-focusscale padded-bottom-focusscale" data-centerfocus="true">' +
                '<div class="itemsContainer scrollSlider focuscontainer-x"></div></div>',
        },
        search: {
            cls: 'verticalSection',
            html: '<h2 class="sectionTitle sectionTitle-cards focuscontainer-x padded-left padded-right"></h2>' +
                '<div is="emby-scroller" data-horizontal="true" data-centerfocus="card" class="padded-top-focusscale padded-bottom-focusscale">' +
                '<div class="focuscontainer-x itemsContainer scrollSlider"></div></div>',
        },
        details: {
            cls: 'verticalSection detailVerticalSection verticalSection-extrabottompadding',
            html: '<h2 class="sectionTitle sectionTitle-cards padded-right"></h2>' +
                '<div is="emby-scroller" class="padded-top-focusscale padded-bottom-focusscale no-padding" data-centerfocus="true">' +
                '<div class="scrollSlider focuscontainer-x itemsContainer"></div></div>',
        },
    };

    /**
     * jellyfin-web calls pause()/resume() on every .itemsContainer in a page's sections (e.g. homesections.pause()
     * when leaving the home page) without checking they exist. Its own containers are <emby-itemscontainer> elements
     * that have them; ours are plain divs, so give them the same (no-op) API.
     */
    function asItemsContainer(el) {
        if (!el.pause) el.pause = () => {};
        if (!el.resume) el.resume = () => Promise.resolve();
        return el;
    }

    /** Builds a native section (title + horizontal scroller) and fills it from a promise of { results }. */
    function row(title, loader, opts) {
        opts = opts || {};
        const tpl = SECTION_TEMPLATES[opts.variant || 'home'];
        const section = document.createElement('div');
        section.className = tpl.cls + ' sb-section';
        // innerHTML so jellyfin-web upgrades <div is="emby-scroller"> (scroll buttons, focus handling) like its own rows.
        section.innerHTML = tpl.html;
        section.querySelector('.sectionTitle').textContent = title;
        const list = asItemsContainer(section.querySelector('.scrollSlider'));
        const scroller = section.querySelector('[is="emby-scroller"]');
        list.append(...placeholders(8));
        // jellyfin-web normally takes over the scroller (arrow buttons, hidden scrollbar). If it hasn't
        // once the row is on screen, fall back to plain horizontal scrolling with a hidden scrollbar.
        setTimeout(() => { if (!scroller.scroller) scroller.classList.add('emby-scroller', 'sb-fallback'); }, 1500);
        const relayout = () => { try { if (scroller.scroller) scroller.scroller.reload(); } catch (e) { /* ignore */ } };
        const drop = () => { section.dataset.sbDropped = '1'; section.remove(); };

        const note = (text) => list.replaceChildren(h('div', { class: 'sb-note' }, text));
        Promise.all([loader(), refreshStorage()])
            .then(([data]) => {
                let items = (data && data.results) || [];
                if (opts.filter) items = items.filter(opts.filter);
                if (!items.length) {
                    if (opts.emptyText) note(opts.emptyText); else drop();
                    return;
                }
                list.replaceChildren(...items.slice(0, opts.limit || 30).map((m, index) => card(m, { index })));
                relayout();
            })
            .catch((e) => { if (opts.quiet) drop(); else note('Seerr: ' + e.message); });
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
        const btn = actionButton(m, 'text');
        const buttons = h('div', { class: 'sb-buttons', 'data-sb': key(m) }, btn,
            cfg.publicUrl ? h('a', { class: 'emby-button raised button-alt sb-link-external', href: cfg.publicUrl + '/' + m.mediaType + '/' + m.id, target: '_blank', rel: 'noopener' },
                icon('open_in_new'), h('span', null, 'Open in Seerr')) : null);
        const hero = h('div', { class: 'sb-hero', style: m.backdrop ? 'background-image:url("' + m.backdrop + '")' : null },
            h('div', { class: 'sb-hero-inner' },
                card(m, { noOverlay: true, noFooter: true }),
                h('div', null,
                    h('h2', null, m.title),
                    h('div', { class: 'sb-meta' }, [m.year, m.mediaType === 'tv' ? 'Series' : 'Movie', m.rating ? '★ ' + m.rating.toFixed(1) : null].filter(Boolean).join(' · ')),
                    buttons)));
        const body = h('div', { class: 'sb-body' },
            m.overview ? h('p', null, m.overview) : null,
            row('More like this', () => bridge('Recommendations/' + m.mediaType + '/' + m.id, null, 30 * 60e3), { variant: 'details', quiet: true, limit: 20 }));
        const dialog = h('div', { class: 'dialog sb-dialog', role: 'dialog', 'aria-modal': 'true', 'aria-label': m.title },
            h('button', { class: 'paper-icon-button-light sb-close', type: 'button', 'aria-label': 'Close', onclick: closeModal }, icon('close')),
            hero, body);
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

    function renderHome(add) {
        if (cfg.forYou) add(row('Recommended for you', forYouLoader, { quiet: true }));
        add(row('Trending', () => bridge('Discover/trending'), { filter: notInLibrary }));
        add(row('Popular movies', () => bridge('Discover/movies'), { filter: notInLibrary }));
        add(row('Popular series', () => bridge('Discover/tv'), { filter: notInLibrary }));
        add(row('Coming soon', () => bridge('Discover/upcoming'), { quiet: true }));
    }

    function renderSearch(add, query) {
        add(row('Not in your library? Request it', () => bridge('Search', { query }, 2 * 60e3),
            { variant: 'search', emptyText: 'No results on Seerr for “' + query + '”.' }));
    }

    async function renderDetails(add, itemId) {
        const client = api();
        let item = await client.getItem(client.getCurrentUserId(), itemId);
        if (item && (item.Type === 'Season' || item.Type === 'Episode') && item.SeriesId) {
            item = await client.getItem(client.getCurrentUserId(), item.SeriesId);
        }
        if (!item || !['Movie', 'Series'].includes(item.Type)) return;
        const tmdb = item.ProviderIds && (item.ProviderIds.Tmdb || item.ProviderIds.tmdb);
        if (!tmdb) return;
        const type = item.Type === 'Series' ? 'tv' : 'movie';
        add(row('More like “' + item.Name + '”', () => bridge('Recommendations/' + type + '/' + tmdb, null, 30 * 60e3), { variant: 'details', quiet: true }));
    }

    function searchQuery(page, r) {
        const fromUrl = r.params.get('query') || r.params.get('q');
        if (fromUrl) return fromUrl.trim();
        const input = page.querySelector('input[type="search"], .searchfields input, #searchTextInput');
        return input ? input.value.trim() : '';
    }

    /**
     * Where our sections go, as direct siblings of Jellyfin's own (no wrapper element), so selectors like
     * `.homeSectionsContainer > .verticalSection` match them. null = page not ready yet.
     */
    function anchorFor(kind, page) {
        if (kind === 'home') {
            const sections = page.querySelector('.tabContent:not(.hide) .homeSectionsContainer, .homeSectionsContainer');
            return sections && sections.children.length ? { container: sections } : null;
        }
        if (kind === 'details') {
            const similar = page.querySelector('#similarCollapsible');
            if (similar) return { after: similar };
            const content = page.querySelector('.detailPageSecondaryContainer');
            return content ? { container: content } : null;
        }
        if (kind === 'hub') return { container: page };
        if (kind === 'search') {
            const results = page.querySelector('.searchResults');
            return results ? { after: results } : { container: page.querySelector('.padded-top, .content-primary') || page };
        }
        return null;
    }

    const pageState = new WeakMap(); // page element -> { key, sections[] }

    function clearState(page) {
        const st = pageState.get(page);
        if (st) st.sections.forEach((s) => s.remove());
        pageState.delete(page);
    }

    /** True when Jellyfin re-rendered the area and wiped sections we didn't remove ourselves. */
    const wiped = (st) => st.sections.some((s) => !s.isConnected && !s.dataset.sbDropped);

    function tick() {
        if (!cfg || !cfg.configured) return;
        ensureNavigation();
        const page = activePage();
        if (!page) return;
        const r = route();

        let kind = null;
        let pageKey = null;
        let arg = null;
        if (r.path === HUB_ROUTE && cfg.hub) {
            if (page.id !== 'fallbackPage') return; // wait for jellyfin-web to render its page for this route
            arg = r.params.get('tab') === 'requests' ? 'requests' : 'discover';
            kind = 'hub'; pageKey = 'hub:' + arg;
            setHubTitle(arg);
        } else if ((r.path === 'home' || r.path === '') && cfg.homeRows) {
            kind = 'home'; pageKey = 'home';
        } else if ((r.path === 'details' || r.path === 'item') && cfg.details && r.params.get('id')) {
            kind = 'details'; arg = r.params.get('id'); pageKey = 'details:' + arg;
        } else if (r.path === 'search' && cfg.search) {
            const q = searchQuery(page, r);
            if (q !== search.value) { search.value = q; search.changedAt = Date.now(); }
            if (Date.now() - search.changedAt < SEARCH_DEBOUNCE_MS) return;
            kind = 'search'; arg = q; pageKey = 'search:' + q;
        }

        if (!kind || (kind === 'search' && !arg)) { clearState(page); return; }
        const st = pageState.get(page);
        if (st && st.key === pageKey && !wiped(st)) return;

        const anchor = anchorFor(kind, page);
        if (!anchor) return;
        clearState(page);

        const next = { key: pageKey, sections: [] };
        pageState.set(page, next);
        let last = anchor.after || null;
        const add = (section) => {
            section.dataset.sbKey = pageKey;
            next.sections.push(section);
            if (last) { last.after(section); last = section; } else anchor.container.append(section);
        };

        try {
            if (kind === 'hub') renderHub(add, page, arg);
            else if (kind === 'home') renderHome(add);
            else if (kind === 'search') renderSearch(add, arg);
            else if (kind === 'details') renderDetails(add, arg).catch((e) => console.warn('[SeerrBridge]', e));
        } catch (e) {
            console.warn('[SeerrBridge]', e);
        }
    }

    // ------------------------------------------------------------------ Discover & Requests page (#/seerr)
    //
    // jellyfin-web renders unknown routes with its own "Page not found" page (#fallbackPage): a real native page
    // with header, back button and theming. On #/seerr we hide its message and render our content inside it.

    const HUB_ROUTE = 'seerr';
    const hub = { timer: null, query: sessionStorage.getItem('sb-hub-q') || '', scope: 'mine', take: 20, expanded: new Set(), seasonCache: new Map() };

    function fmtBytes(n) {
        if (n == null) return '';
        const u = ['B', 'KB', 'MB', 'GB', 'TB'];
        let i = 0;
        while (n >= 1000 && i < u.length - 1) { n /= 1000; i++; }
        return (n >= 100 || i === 0 ? n.toFixed(0) : n.toFixed(1)) + ' ' + u[i];
    }

    function fmtDuration(sec) {
        if (sec == null || !isFinite(sec)) return '';
        sec = Math.round(sec);
        if (sec < 60) return sec + ' s';
        const m = Math.round(sec / 60);
        if (m < 60) return m + ' min';
        const hrs = Math.floor(m / 60);
        if (hrs < 24) return hrs + ' h ' + String(m % 60).padStart(2, '0') + ' min';
        return Math.floor(hrs / 24) + ' d ' + (hrs % 24) + ' h';
    }

    function fmtAgo(iso) {
        const t = Date.parse(iso);
        if (!t) return '';
        const rtf = new Intl.RelativeTimeFormat(navigator.language, { numeric: 'auto' });
        const s = (t - Date.now()) / 1000;
        const steps = [[60, 'second'], [3600, 'minute', 60], [86400, 'hour', 3600], [604800, 'day', 86400], [2629800, 'week', 604800], [Infinity, 'month', 2629800]];
        for (const [limit, unit, div] of steps) {
            if (Math.abs(s) < limit) return rtf.format(Math.round(s / (div || 1)), unit);
        }
        return '';
    }

    function fmtEta(iso) {
        const t = Date.parse(iso);
        if (!t) return '';
        const d = new Date(t);
        const sameDay = d.toDateString() === new Date().toDateString();
        return sameDay ? d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
            : d.toLocaleString([], { weekday: 'short', hour: '2-digit', minute: '2-digit' });
    }

    function hubTabs(active) {
        const tab = (id, label) => h('button', {
            type: 'button',
            class: 'emby-tab-button emby-button' + (active === id ? ' emby-tab-button-active' : ''),
            onclick: () => { location.hash = '#/' + HUB_ROUTE + '?tab=' + id; },
        }, h('div', { class: 'emby-button-foreground' }, label));
        return h('div', { class: 'sb-hub-tabs padded-left padded-right' },
            h('div', { class: 'emby-tabs-slider' }, tab('discover', 'Discover'), tab('requests', 'Requests')));
    }

    // ---- Discover tab: search bar + results grid, or discovery rows when the search is empty

    function renderDiscover(add) {
        const input = h('input', { type: 'text', class: 'searchfields-txtSearch emby-input', placeholder: 'Search movies & series to request…', autocomplete: 'off', 'aria-label': 'Search Seerr' });
        input.value = hub.query;
        add(h('div', { class: 'padded-left padded-right searchFields sb-hub-search' },
            h('div', { class: 'searchFieldsInner flex align-items-center justify-content-center' },
                h('span', { class: 'searchfields-icon material-icons search', 'aria-hidden': 'true' }),
                h('div', { class: 'inputContainer flex-grow', style: 'margin-bottom:0' }, input))));

        const results = h('div', { class: 'sb-hub-results' });
        add(results);

        let timer = null;
        let seq = 0;
        const show = () => {
            const q = input.value.trim();
            hub.query = q;
            sessionStorage.setItem('sb-hub-q', q);
            const my = ++seq;
            results.replaceChildren();
            if (!q) {
                if (cfg.forYou) results.append(row('Recommended for you', forYouLoader, { quiet: true }));
                results.append(
                    row('Trending', () => bridge('Discover/trending'), { filter: notInLibrary }),
                    row('Popular movies', () => bridge('Discover/movies'), { filter: notInLibrary }),
                    row('Popular series', () => bridge('Discover/tv'), { filter: notInLibrary }),
                    row('Coming soon', () => bridge('Discover/upcoming'), { quiet: true }));
                return;
            }
            const grid = asItemsContainer(h('div', { class: 'itemsContainer vertical-wrap padded-left padded-right' }, placeholders(12, 'portrait')));
            const more = h('button', { type: 'button', class: 'emby-button raised sb-more hide' }, h('span', null, 'More results'));
            results.append(h('div', { class: 'verticalSection sb-section' },
                h('h2', { class: 'sectionTitle sectionTitle-cards padded-left padded-right' }, 'Results for “' + q + '”'),
                grid, h('div', { class: 'padded-left padded-right' }, more)));
            let page = 1;
            const load = (first) => Promise.all([bridge('Search', { query: q, page }, 2 * 60e3), refreshStorage()]).then(([data]) => {
                if (my !== seq) return;
                const items = (data && data.results) || [];
                const cards = items.map((m, index) => card(m, { index, shape: 'portrait' }));
                if (first) grid.replaceChildren(...(cards.length ? cards : [h('div', { class: 'sb-note' }, 'No results on Seerr for “' + q + '”.')]));
                else grid.append(...cards);
                more.classList.toggle('hide', !(data && data.totalPages > page));
            }).catch((e) => { if (my === seq) grid.replaceChildren(h('div', { class: 'sb-note' }, 'Seerr: ' + e.message)); });
            more.onclick = () => { page++; load(false); };
            load(true);
        };
        input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(show, SEARCH_DEBOUNCE_MS); });
        input.addEventListener('keydown', (e) => { if (e.key === 'Enter') { clearTimeout(timer); show(); } });
        show();
        setTimeout(() => input.focus(), 50);
    }

    // ---- Requests tab: latest requests, status, download progress, speed and time left

    function requestState(r) {
        if (r.status === 3) return ['Declined', 'block'];
        if (r.status === 4) return ['Failed', 'error_outline'];
        if (r.mediaStatus === S.AVAILABLE) return ['Available', 'check'];
        if (r.downloads.length) return ['Downloading', 'file_download'];
        if (r.status === 1) return ['Waiting for approval', 'schedule'];
        if (r.mediaStatus === S.PARTIAL) return ['Partially available', 'check'];
        if (r.status === 5) return ['Completed', 'check'];
        return ['Searching for a release', 'search'];
    }

    function progressBar(p) {
        return h('div', { class: 'itemProgressBar sb-progress' },
            h('div', { class: 'itemProgressBarForeground', style: 'width:' + (Math.max(0, Math.min(1, p || 0)) * 100).toFixed(1) + '%' }));
    }

    function downloadBlock(r) {
        if (!r.downloads.length) return null;
        const total = r.downloads.reduce((a, d) => a + (d.size || 0), 0);
        const left = r.downloads.reduce((a, d) => a + (d.sizeLeft || 0), 0);
        const speed = r.downloads.reduce((a, d) => a + (d.speedBps || 0), 0);
        const secs = Math.max(0, ...r.downloads.map((d) => d.timeLeftSec || 0));
        const eta = r.downloads.map((d) => d.eta).filter(Boolean).sort().pop();
        const p = total ? 1 - left / total : 0;
        const stalled = r.downloads.every((d) => d.status && !/download/i.test(d.status));
        const facts = [
            Math.round(p * 100) + '%',
            fmtBytes(total - left) + ' / ' + fmtBytes(total),
            speed ? fmtBytes(speed) + '/s' : (stalled ? r.downloads[0].status : null),
            secs ? fmtDuration(secs) + ' left' : null,
            eta && secs ? 'done ~' + fmtEta(eta) : null,
        ].filter(Boolean).join(' · ');
        const eps = r.downloads.map((d) => d.episode).filter(Boolean);
        return h('div', { class: 'sb-dl' },
            progressBar(p),
            h('div', { class: 'listItemBodyText secondary sb-dl-facts' }, facts),
            eps.length ? h('div', { class: 'listItemBodyText secondary' }, eps.slice(0, 6).join(', ') + (eps.length > 6 ? ' +' + (eps.length - 6) : '')) : null);
    }

    // ---- Seasons panel (series on the Requests page)

    const SEASON_STATES = {
        available: ['In your library', 'check'],
        partial: ['Partly in your library', 'check'],
        downloading: ['Downloading', 'file_download'],
        pending: ['Waiting for approval', 'schedule'],
        requested: ['Requested — looking for a release', 'search'],
        missing: ['Not requested', 'remove'],
        deleted: ['Deleted', 'delete_outline'],
    };

    function seasonRow(r, s, storageInfo, reload) {
        const [label, ic] = SEASON_STATES[s.state] || [s.state, 'help_outline'];
        const who = !s.mine && s.requestedBy && s.state !== 'missing' ? ' · requested by ' + s.requestedBy : '';
        const actions = h('div', { class: 'sb-season-actions' });

        if (s.canDownload) {
            const full = storageInfo && storageInfo.ok === false;
            actions.append(h('button', {
                type: 'button', class: 'paper-icon-button-light', disabled: full,
                title: full ? 'Not enough free space' : 'Download season ' + s.number + ' in 1080p',
                'aria-label': 'Download season ' + s.number,
                onclick: async (e) => {
                    const btn = e.currentTarget;
                    btn.disabled = true;
                    try {
                        const res = await call('SeerrBridge/Request', { mediaType: 'tv', tmdbId: r.tmdbId, season: s.number }, 'POST');
                        toast('“' + r.title + '” — ' + (res.message || 'requested'));
                        memo.clear();
                        reload();
                    } catch (err) { btn.disabled = false; toast(err.message, 'err'); }
                },
            }, icon('file_download')));
        }

        if (s.canDelete) {
            const pending = s.state === 'pending';
            actions.append(h('button', {
                type: 'button', class: 'paper-icon-button-light sb-season-delete',
                title: pending ? 'Remove season ' + s.number + ' from your request' : 'Delete season ' + s.number + ' from disk',
                'aria-label': 'Delete season ' + s.number,
                onclick: async (e) => {
                    const question = pending
                        ? 'Remove season ' + s.number + ' of “' + r.title + '” from your request?'
                        : 'Delete season ' + s.number + ' of “' + r.title + '”?\n\nIts episode files will be permanently removed from disk, any download in progress is cancelled, and it won\'t be downloaded again unless you request it.';
                    if (!confirm(question)) return;
                    const btn = e.currentTarget;
                    btn.disabled = true;
                    try {
                        const res = await call('SeerrBridge/Series/' + r.tmdbId + '/Seasons/' + s.number + '/Delete', null, 'POST');
                        toast(res.message || 'Season deleted');
                        memo.clear();
                        refreshStorage(true);
                        reload();
                    } catch (err) { btn.disabled = false; toast(err.message, 'err'); }
                },
            }, icon(pending ? 'close' : 'delete')));
        }

        return h('div', { class: 'sb-season', 'data-sb-season': s.number, 'data-sb-state': s.state, 'data-sb-mine': s.mine ? 'true' : 'false' },
            h('div', { class: 'sb-season-main' },
                h('div', { class: 'listItemBodyText' }, s.name || 'Season ' + s.number,
                    s.episodes ? h('span', { class: 'secondary' }, ' · ' + s.episodes + ' episodes') : null),
                h('div', { class: 'listItemBodyText secondary sb-req-state' }, icon(ic), h('span', null, label + who)),
                s.downloads && s.downloads.length ? downloadBlock({ downloads: s.downloads }) : null),
            actions);
    }

    function loadSeasons(r, panel, reloadList) {
        const render = (data) => {
            const seasons = (data && data.seasons) || [];
            panel.replaceChildren(...(seasons.length
                ? seasons.map((s) => seasonRow(r, s, data.storage, reload))
                : [h('div', { class: 'sb-note' }, 'No seasons found.')]));
        };
        const reload = () => { hub.seasonCache.delete(r.tmdbId); reloadList(); };
        const cached = hub.seasonCache.get(r.tmdbId);
        if (cached) render(cached); else panel.replaceChildren(h('div', { class: 'sb-note' }, 'Loading seasons…'));
        call('SeerrBridge/Series/' + r.tmdbId + '/Seasons')
            .then((data) => { hub.seasonCache.set(r.tmdbId, data); if (panel.isConnected) render(data); })
            .catch((e) => { if (panel.isConnected && !cached) panel.replaceChildren(h('div', { class: 'sb-note' }, 'Seerr: ' + e.message)); });
    }

    function requestItem(r, onChange) {
        const [label, ic] = requestState(r);
        const what = r.mediaType === 'tv'
            ? (r.seasons.length ? (r.seasons.length === 1 ? 'Season ' + r.seasons[0] : 'Seasons ' + r.seasons.join(', ')) : 'Series')
            : 'Movie';
        const meta = [what, hub.scope === 'all' && r.requestedBy ? 'requested by ' + r.requestedBy : null, fmtAgo(r.createdAt)].filter(Boolean).join(' · ');

        const actions = h('div', { class: 'listViewUserDataButtons sb-req-actions' });
        if (r.jellyfinId && (r.mediaStatus === S.AVAILABLE || r.mediaStatus === S.PARTIAL)) {
            actions.append(h('button', { type: 'button', class: 'paper-icon-button-light', title: 'Open in library', onclick: () => goToItem(r.jellyfinId) }, icon('play_arrow')));
        }
        let seasonsPanel = null;
        if (r.mediaType === 'tv') {
            const open = hub.expanded.has(r.requestId);
            seasonsPanel = h('div', { class: 'sb-seasons' + (open ? '' : ' hide') });
            const toggle = h('button', {
                type: 'button', class: 'paper-icon-button-light sb-seasons-toggle', title: 'Seasons', 'aria-expanded': open ? 'true' : 'false',
                onclick: () => {
                    const nowOpen = !hub.expanded.has(r.requestId);
                    if (nowOpen) hub.expanded.add(r.requestId); else hub.expanded.delete(r.requestId);
                    seasonsPanel.classList.toggle('hide', !nowOpen);
                    toggle.setAttribute('aria-expanded', nowOpen ? 'true' : 'false');
                    toggle.replaceChildren(icon(nowOpen ? 'expand_less' : 'expand_more'));
                    if (nowOpen) loadSeasons(r, seasonsPanel, onChange);
                },
            }, icon(open ? 'expand_less' : 'expand_more'));
            actions.append(toggle);
            if (open) loadSeasons(r, seasonsPanel, onChange);
        }
        if (r.canCancel) {
            actions.append(h('button', {
                type: 'button', class: 'paper-icon-button-light', title: 'Cancel request',
                onclick: async (e) => {
                    const btn = e.currentTarget;
                    if (!confirm('Cancel the request for “' + r.title + '”?')) return;
                    btn.disabled = true;
                    try { await call('SeerrBridge/Requests/' + r.requestId + '/Cancel', null, 'POST'); memo.clear(); toast('Request cancelled'); onChange(); }
                    catch (err) { btn.disabled = false; toast(err.message, 'err'); }
                },
            }, icon('close')));
        }

        const image = h('div', {
            class: 'listItemImage listItemImage-large sb-req-img' + (r.poster ? '' : ' defaultCardBackground defaultCardBackground' + (1 + (r.tmdbId % 5))),
            style: r.poster ? 'background-image:url("' + r.poster + '")' : null,
        });
        const item = h('div', {
            class: 'listItem listItem-border sb-req', 'data-sb': r.mediaType + ':' + r.tmdbId, 'data-sb-request': r.requestId,
            'data-sb-state': label.toLowerCase().replace(/\s+/g, '-'),
        },
        image,
        h('div', { class: 'listItemBody' },
            h('h3', { class: 'listItemBodyText' }, h('bdi', null, r.title), r.year ? h('span', { class: 'secondary' }, ' (' + r.year + ')') : null),
            h('div', { class: 'listItemBodyText secondary' }, meta),
            h('div', { class: 'listItemBodyText sb-req-state' }, icon(ic), h('span', null, label)),
            downloadBlock(r),
            seasonsPanel),
        actions);
        image.style.cursor = 'pointer';
        image.addEventListener('click', () => (r.jellyfinId ? goToItem(r.jellyfinId)
            : openModal({ id: r.tmdbId, mediaType: r.mediaType, title: r.title, year: r.year, poster: r.poster, status: r.mediaStatus })));
        return item;
    }

    function renderRequests(add) {
        const summary = h('div', { class: 'padded-left padded-right sb-req-summary secondary' });
        const scope = h('div', { class: 'padded-left padded-right sb-req-scope' });
        const list = asItemsContainer(h('div', { class: 'itemsContainer vertical-list padded-left padded-right sb-req-list' }, h('div', { class: 'sb-note' }, 'Loading…')));
        const more = h('button', { type: 'button', class: 'emby-button raised sb-more hide' }, h('span', null, 'Show more'));
        const section = h('div', { class: 'verticalSection sb-section sb-requests' },
            h('div', { class: 'sectionTitleContainer padded-left padded-right sb-req-head' },
                h('h2', { class: 'sectionTitle' }, 'Latest requests'),
                scope),
            summary, list, h('div', { class: 'padded-left padded-right' }, more));
        add(section);

        let busy = false;
        const load = async () => {
            if (busy || !section.isConnected) return;
            busy = true;
            try {
                const data = await call('SeerrBridge/Requests', { scope: hub.scope, take: hub.take });
                const items = data.items || [];
                if (data.canSeeAll) {
                    const opt = (id, label) => h('button', {
                        type: 'button', class: 'emby-button ' + (hub.scope === id ? 'raised button-submit' : 'button-flat'),
                        onclick: () => { hub.scope = id; hub.take = 20; load(); },
                    }, h('span', null, label));
                    scope.replaceChildren(opt('mine', 'Mine'), opt('all', 'Everyone'));
                }
                const active = items.filter((r) => r.downloads.length);
                const speed = active.reduce((a, r) => a + r.downloads.reduce((b, d) => b + (d.speedBps || 0), 0), 0);
                const free = [data.storage && data.storage.movie && data.storage.movie.freeGb != null ? 'Movies disk: ' + data.storage.movie.freeGb + ' GB free' : null,
                    data.storage && data.storage.tv && data.storage.tv.freeGb != null && data.storage.tv.freeGb !== data.storage.movie.freeGb ? 'Series disk: ' + data.storage.tv.freeGb + ' GB free' : null];
                summary.replaceChildren(h('span', null, [
                    active.length ? active.length + ' downloading' + (speed ? ' at ' + fmtBytes(speed) + '/s' : '') : 'Nothing downloading right now',
                    ...free].filter(Boolean).join(' · ')));
                if (!data.linked && hub.scope !== 'all') {
                    list.replaceChildren(h('div', { class: 'sb-note' }, 'Your Jellyfin account is not linked to Seerr yet.'));
                } else if (!items.length) {
                    list.replaceChildren(h('div', { class: 'sb-note' }, 'No requests yet — find something in Discover.'));
                } else {
                    list.replaceChildren(...items.map((r) => requestItem(r, load)));
                }
                more.classList.toggle('hide', !(data.total > items.length));
            } catch (e) {
                list.replaceChildren(h('div', { class: 'sb-note' }, 'Seerr: ' + e.message));
            } finally {
                busy = false;
            }
        };
        more.onclick = () => { hub.take += 20; load(); };
        load();
        clearInterval(hub.timer);
        // Seerr refreshes download progress from Radarr/Sonarr about once a minute; poll while the tab is visible.
        hub.timer = setInterval(() => {
            if (!section.isConnected) { clearInterval(hub.timer); return; }
            if (document.visibilityState === 'visible') load();
        }, 10e3);
    }

    function renderHub(add, page, tab) {
        // Hide the "Page not found" content and take over the native page.
        [...page.children].forEach((c) => { if (!c.dataset.sbKey) { c.classList.add('hide'); c.dataset.sbHidden = '1'; } });
        add(hubTabs(tab));
        if (tab === 'requests') renderRequests(add); else renderDiscover(add);
        setHubTitle(tab);
    }

    function setHubTitle(tab) {
        const title = tab === 'requests' ? 'Requests' : 'Discover';
        const el = document.querySelector('.skinHeader .pageTitle');
        if (el && el.textContent !== title) el.textContent = title;
        if (document.title !== title) document.title = title;
    }

    // Navigation. The "Discover" entry comes from config.json's menuLinks (added server-side), which jellyfin-web
    // renders natively: in the top navigation of the modern layout and in the side menu of both layouts.
    // menuLinks open in a new tab by design, so clicks on ours are kept in the app. A "Requests" button is added
    // next to the search button: a copy of Jellyfin's own button in the modern (MUI) header, or a classic
    // headerButton in the legacy header.

    const DOWNLOAD_ICON_PATH = 'M19 9h-4V3H9v6H5l7 7 7-7zM5 18v2h14v-2z';
    const REQUESTS_HASH = '#/' + HUB_ROUTE + '?tab=requests';

    function interceptMenuLinks() {
        document.addEventListener('click', (e) => {
            const a = e.target.closest && e.target.closest('a[href]');
            if (!a || a.classList.contains('sb-link-external')) return;
            const href = a.getAttribute('href') || '';
            if (!/^#\/seerr(\?|$)/.test(href)) return;
            e.preventDefault();
            e.stopPropagation();
            if (location.hash !== href) location.hash = href;
        }, true);
    }

    function ensureModernHeaderButton() {
        const search = document.querySelector('.MuiToolbar-root a[href^="#/search"]');
        if (!search || search.parentElement.querySelector('.sb-headerButton')) return;
        const btn = search.cloneNode(true);
        btn.classList.add('sb-headerButton');
        btn.classList.remove('Mui-disabled');
        btn.removeAttribute('aria-disabled');
        btn.removeAttribute('tabindex');
        btn.setAttribute('href', REQUESTS_HASH);
        btn.setAttribute('aria-label', 'Requests');
        btn.setAttribute('title', 'Requests & downloads');
        const svg = btn.querySelector('svg');
        if (svg) {
            svg.setAttribute('data-testid', 'FileDownloadIcon');
            svg.innerHTML = '<path d="' + DOWNLOAD_ICON_PATH + '"></path>';
        }
        search.before(btn);
    }

    function ensureLegacyHeaderButton() {
        const headerRight = document.querySelector('.skinHeader .headerRight');
        if (!headerRight || headerRight.querySelector('.sb-headerButton')) return;
        const btn = h('button', {
            type: 'button', class: 'headerButton headerButtonRight paper-icon-button-light sb-headerButton',
            title: 'Requests & downloads', 'aria-label': 'Requests',
            onclick: () => { location.hash = REQUESTS_HASH; },
        }, icon('file_download'));
        const search = headerRight.querySelector('.headerSearchButton');
        if (search) search.before(btn); else headerRight.prepend(btn);
    }

    function ensureNavigation() {
        if (!cfg.hub) return;
        ensureModernHeaderButton();
        ensureLegacyHeaderButton();
        // Strip target=_blank from our menu link so middle-click / keyboard also stay in the app.
        document.querySelectorAll('a[href^="#/seerr"][target]').forEach((a) => { a.removeAttribute('target'); a.removeAttribute('rel'); });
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
        if (cfg.hub) interceptMenuLinks();
        setInterval(tick, TICK_MS);
        window.addEventListener('hashchange', () => { closeModal(); setTimeout(tick, 50); });
        document.addEventListener('viewshow', () => setTimeout(tick, 50));
        tick();
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot);
    else boot();
})();
