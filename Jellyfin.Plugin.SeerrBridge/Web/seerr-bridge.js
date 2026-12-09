/*
 * Seerr Bridge — web client.
 * Adds Seerr-powered rows to Jellyfin's home, search and item pages, with one-click 1080p requests.
 * Talks only to this Jellyfin server (/SeerrBridge/*); the Seerr API key never reaches the browser.
 */
(function () {
    'use strict';

    if (window.__seerrBridge) return;
    window.__seerrBridge = { version: '1.14.1' };

    const S = { UNKNOWN: 1, PENDING: 2, PROCESSING: 3, PARTIAL: 4, AVAILABLE: 5, BLOCKED: 6, DELETED: 7 };
    const TICK_MS = 500;
    const SEARCH_DEBOUNCE_MS = 450;

    let cfg = null;
    let storage = null;
    let storageAt = 0;
    let activeDownloads = {};
    let downloadsAt = 0;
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
/* Fallbacks matching jellyfin-web's own tab, indicator and progress styles: those stylesheets are loaded lazily, and
   may not be there yet when the Discover/Requests page is the first page opened. :where() keeps them at zero
   specificity, so Jellyfin's real rules and any theme always win once loaded. */
:where(.sb-hub-tabs) .emby-tab-button { box-sizing: border-box; background: transparent; box-shadow: none; border: 0; cursor: pointer; outline: none; width: auto; font-family: inherit; font-size: inherit; display: inline-block; vertical-align: middle; flex-shrink: 0; margin: 0; padding: 1.5em 1.5em; position: relative; height: auto; min-width: initial; line-height: 1.25; border-radius: 0; overflow: hidden; font-weight: 600; }
:where(.sb-card .indicator, .sb-card .countIndicator, .sb-card .playedIndicator) { border-radius: 100em; display: flex; align-items: center; justify-content: center; width: 2em; height: 2em; color: #fff; }
:where(.sb-card .sb-pct-indicator) { width: auto; min-width: 2em; padding: 0 .45em; font-size: .78em; font-weight: 700; }
:where(.sb-card .indicatorIcon) { width: auto; height: auto; font-size: 1.6em; }
:where(.sb-dl .sb-progress) { background: rgba(51,51,51,.8); }
:where(.sb-dl .itemProgressBarForeground) { position: absolute; top: 0; bottom: 0; left: 0; }
.sb-hub-tabs { margin: .5em 0 1em; }
.sb-hub-tabs .emby-tabs-slider { display: flex; gap: .25em; }
.sb-hub-search { margin-bottom: 1em; }
.sb-more { margin: 1em 0 2em; }
.sb-req-head { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: .5em; }
.sb-req-scope { display: flex; gap: .4em; padding: 0 !important; }
.sb-req-scope .emby-button { margin: 0; }
.sb-req-summary { margin: -.3em 0 1em; }
.sb-req { align-items: flex-start; flex-wrap: wrap; }
.sb-req > .listItemBody { flex: 1 1 0; min-width: 0; }
.sb-req > .sb-seasons { flex: 0 0 100%; box-sizing: border-box; padding-left: 5.5em; }
.sb-req-img { cursor: pointer; }
.sb-req-img:focus { outline: none; }
.sb-req-img:focus-visible, .layout-tv .sb-req-img:focus { outline: .2em solid currentColor; outline-offset: .15em; }
.sb-req .sb-req-img { width: 4.5em; height: 6.75em; flex: 0 0 auto; background-size: cover; background-position: center; border-radius: .2em; }
.sb-req h3 { margin: 0 0 .2em; font-size: 1.1em; font-weight: 500; }
.sb-req-state { display: flex; align-items: center; gap: .35em; margin-top: .3em; }
.sb-req-state .material-icons { font-size: 1.1em; }
.sb-dl { margin-top: .5em; max-width: 40em; }
.sb-dl-card { margin-top: .65em; padding: .65em .85em; border-radius: var(--atv-r-md, 14px); background: var(--atv-surface-2, rgba(255,255,255,.06)); border: 1px solid var(--atv-separator, rgba(255,255,255,.1)); }
.sb-dl .sb-progress { position: relative; height: .4em; border-radius: 999px; overflow: hidden; }
.sb-dl .sb-progress .itemProgressBarForeground { height: 100%; background: var(--atv-accent, #0A84FF); }
.sb-dl-facts { margin-top: .4em; font-variant-numeric: tabular-nums; }
.sb-req-actions { display: flex; align-items: center; flex: 0 0 auto; }
.sb-summary-bar { display: flex; flex-wrap: wrap; gap: .45em; margin: .1em 0 1em; }
.sb-summary-pill { display: inline-flex; align-items: center; gap: .35em; padding: .32em .75em; border-radius: 999px; background: var(--atv-surface-1, #16161A); border: 1px solid var(--atv-separator, rgba(255,255,255,.1)); font-size: .86em; font-weight: 500; color: var(--atv-label-secondary, #AEAEB2); font-variant-numeric: tabular-nums; }
.sb-summary-pill.warn { color: #FFD07B; border-color: rgba(255, 159, 10, .35); background: rgba(255, 159, 10, .12); }
.sb-summary-pill.active { color: #82C4FF; border-color: rgba(10, 132, 255, .38); background: rgba(10, 132, 255, .14); }
.sb-tab-badge { display: inline-flex; align-items: center; justify-content: center; min-width: 1.35em; height: 1.35em; padding: 0 .38em; margin-left: .4em; border-radius: 999px; background: var(--atv-accent, #0A84FF); color: #fff; font-size: .75em; font-weight: 700; font-variant-numeric: tabular-nums; }
.sb-seasons { margin-top: .8em; border-top: 1px solid var(--atv-separator, rgba(128,128,128,.25)); }
.sb-modal-seasons { margin: .5em 0 1.25em; }
.sb-modal-seasons h3 { margin: 0 0 .55em; font-size: 1.08em; font-weight: 700; }
.sb-modal-seasons .sb-seasons { margin-top: 0; border-top: none; background: var(--atv-surface-1, #16161A); border: 1px solid var(--atv-separator, rgba(255,255,255,.09)); border-radius: var(--atv-r-lg, 18px); padding: .25em 1em; }
.sb-season { display: flex; align-items: center; gap: 1em; padding: .65em 0; border-bottom: 1px solid var(--atv-separator, rgba(128,128,128,.15)); }
.sb-season:last-child { border-bottom: none; }
.sb-season-main { flex: 1 1 auto; min-width: 0; }
.sb-season .sb-req-state { margin-top: .15em; }
.sb-season .sb-dl { margin-top: .35em; }
.sb-season-actions { display: flex; align-items: center; flex: 0 0 auto; }
html.sb-modal-open, html.sb-modal-open body { overflow: hidden; }
.sb-modal { position: fixed; inset: 0; z-index: 1100; display: flex; align-items: center; justify-content: center; background: rgba(0,0,0,.68); }
.sb-modal .sb-dialog { position: relative; width: min(960px, 94vw); max-height: 90vh; max-height: 90dvh; margin: 0; overflow-x: hidden; overflow-y: auto; overscroll-behavior: contain; -webkit-overflow-scrolling: touch; background: var(--atv-bg-elevated, #141418); border-radius: var(--atv-r-xl, 24px); border: 1px solid var(--atv-glass-border, rgba(255,255,255,.14)); }
.sb-modal-tv .sb-dialog { width: min(1500px, 88vw); }
.sb-sheet-grabber { display: none; width: 38px; height: 5px; border-radius: 999px; background: rgba(255,255,255,.32); margin: 10px auto 0; }
.sb-hero { position: relative; background: center / cover no-repeat; }
.sb-hero::after { content: ''; position: absolute; inset: 0; background: linear-gradient(180deg, rgba(20,20,24,.22), rgba(20,20,24,.88)); }
.sb-hero-inner { position: relative; z-index: 1; display: flex; gap: 1.5em; align-items: flex-end; padding: 2.5em 2em 1.2em; color: #fff; }
.sb-hero-inner .card { width: 150px; flex: 0 0 auto; margin: 0; }
.sb-hero h2 { margin: 0 0 .3em; font-size: 1.8em; }
.sb-meta-pills { display: flex; flex-wrap: wrap; align-items: center; gap: .45em; margin-bottom: 1em; }
.sb-meta-pill { display: inline-flex; align-items: center; gap: .25em; padding: .24em .65em; border-radius: 999px; background: rgba(255,255,255,.11); border: 1px solid rgba(255,255,255,.14); font-size: .84em; font-weight: 600; color: var(--atv-label-secondary, #D1D1D6); font-variant-numeric: tabular-nums; }
.sb-meta-pill .material-icons { font-size: 1em; color: var(--atv-amber, #FF9F0A); }
.sb-hero .sb-meta { opacity: .85; margin-bottom: 1em; }
.sb-hero .sb-buttons { display: flex; flex-wrap: wrap; gap: .5em; }
.sb-hero .sb-buttons .emby-button { margin: 0; }
.sb-body { padding: 0 2em 1em; }
.sb-body p { line-height: 1.5; max-width: 70ch; }
.sb-close { position: absolute; top: .5em; right: .5em; z-index: 2; color: #fff; background: rgba(0,0,0,.35) !important; border-radius: 50%; }
.sb-toast { position: fixed; left: 50%; bottom: calc(2em + env(safe-area-inset-bottom, 0px)); z-index: 1200; transform: translateX(-50%); max-width: 90vw; padding: .8em 1.3em; border-radius: .3em; background: #333; color: #fff; box-shadow: 0 .3em 1em rgba(0,0,0,.4); }
.sb-toast.err { background: #a12222; }
/* Phones: the popup becomes a full-screen sheet; request rows get compact. */
@media (max-width: 600px), (max-height: 500px) and (max-width: 950px) {
  .sb-modal { align-items: stretch; }
  .sb-modal .sb-dialog { width: 100vw; max-width: none; height: 100%; max-height: none; border-radius: 0; }
  .sb-sheet-grabber { display: block; position: relative; z-index: 3; }
  .sb-close { top: calc(.5em + env(safe-area-inset-top, 0px)); right: calc(.5em + env(safe-area-inset-right, 0px)); }
  .sb-body { padding: 0 1em calc(1em + env(safe-area-inset-bottom, 0px)); }
}
@media (max-width: 600px) {
  .sb-hero-inner { flex-direction: column; align-items: flex-start; gap: 1em; padding: calc(3em + env(safe-area-inset-top, 0px)) 1em 1em; }
  .sb-hero-inner .card { width: 110px; }
  .sb-hero h2 { font-size: 1.45em; }
  .sb-hero .sb-buttons, .sb-hero .sb-buttons .emby-button { width: 100%; }
  .sb-hero .sb-buttons .emby-button { justify-content: center; }
  .sb-req .sb-req-img { width: 3.6em; height: 5.4em; }
  .sb-req h3 { font-size: 1em; }
  .sb-req-actions { flex-direction: column; }
  .sb-req > .sb-seasons { padding-left: 0; }
  .sb-season { gap: .5em; }
  .sb-req-head .sectionTitle { margin-bottom: .2em; }
}
`;

    // ------------------------------------------------------------------ i18n
    //
    // The language follows the user's Jellyfin display language (jellyfin-web sets it on <html lang>),
    // falling back to the browser's. To add a language, add a block with the same keys; missing keys fall
    // back to English. Plurals use Intl.PluralRules categories (one / other).

    const I18N = {
        en: {
            play: 'Play', inLibrary: 'In library', requested: 'Requested', downloading: 'Downloading', unavailable: 'Unavailable',
            noArrServer: 'No {arr} server in Seerr', noSpace: 'Not enough free space', noSpaceLeft: 'Not enough free space ({gb} left)',
            spaceUnknown: 'Free space could not be checked', storageUnknown: 'Storage unknown',
            confirmDownload: 'Start downloading “{title}”?', confirmDownloadSeason: 'Start downloading season {n} of “{title}”?',
            storageFull: 'Storage full', dlNextSeason: 'Download next season · 1080p', dlSeason1: 'Download season 1 · 1080p',
            getRest: 'Get the rest in 1080p', download1080: 'Download 1080p', qualityProfile: 'Quality profile: {name}',
            inYourLibrary: 'In your library', partlyInLibrary: 'Partly in your library', requestFailed: 'Request failed',
            requestedFallback: 'requested', openInSeerr: 'Open in Seerr', moreLikeThis: 'More like this', close: 'Close',
            series: 'Series', movie: 'Movie', recommended: 'Recommended for you', trending: 'Trending',
            popularMovies: 'Popular movies', popularSeries: 'Popular series', comingSoon: 'Coming soon',
            notInLibrary: 'Not in your library? Request it', noResults: 'No results on Seerr for “{q}”.',
            moreLike: 'More like “{name}”', discover: 'Discover', requests: 'Requests', requestsAndDownloads: 'Requests & downloads',
            searchPlaceholder: 'Search movies & series to request…', searchAria: 'Search Seerr', moreResults: 'More results',
            resultsFor: 'Results for “{q}”', declined: 'Declined', failed: 'Failed', available: 'Available',
            waitingApproval: 'Waiting for approval', partiallyAvailable: 'Partially available', completed: 'Completed',
            searchingRelease: 'Searching for a release', timeLeft: '{d} left', doneAt: 'done ~{t}',
            requestedLooking: 'Requested — looking for a release', notRequested: 'Not requested', deleted: 'Deleted',
            requestedBy: 'requested by {name}', downloadSeasonTitle: 'Download season {n} in 1080p', downloadSeasonAria: 'Download season {n}',
            removeSeasonTitle: 'Remove season {n} from your request', deleteSeasonTitle: 'Delete season {n} from disk',
            deleteSeasonAria: 'Delete season {n}', confirmRemoveSeason: 'Remove season {n} of “{title}” from your request?',
            confirmDeleteSeason: 'Delete season {n} of “{title}”?\n\nIts episode files will be permanently removed from disk, any download in progress is cancelled, and it won\'t be downloaded again unless you request it.',
            seasonDeleted: 'Season deleted', seasonN: 'Season {n}', seasonsN: 'Seasons {list}',
            episodes: { one: '{count} episode', other: '{count} episodes' },
            noSeasons: 'No seasons found.', loadingSeasons: 'Loading seasons…', openInLibrary: 'Open in library', seasons: 'Seasons',
            cancelRequest: 'Cancel request', confirmCancel: 'Cancel the request for “{title}”?', requestCancelled: 'Request cancelled',
            deleteRequest: 'Delete', deleteRequestMovie: 'Delete this movie from the server', deleteRequestSeries: 'Delete the seasons of this request from the server',
            confirmDeleteMovie: 'Delete “{title}”?\n\nThe movie and its files will be permanently removed from the server, and any download in progress is cancelled. You can request it again later.',
            confirmDeleteSeries: 'Delete your request for “{title}” ({what})?\n\nThe episode files of these seasons will be permanently removed from the server, and any download in progress is cancelled. Other seasons are kept.',
            loading: 'Loading…', showMore: 'Show more', latestRequests: 'Latest requests', mine: 'Mine', everyone: 'Everyone',
            moviesDisk: 'Movies disk: {gb} free', seriesDisk: 'Series disk: {gb} free',
            moviesDiskFull: 'Movies disk: full', seriesDiskFull: 'Series disk: full',
            showAllRequests: "Show everyone's requests",
            downloadingCount: { one: '{count} downloading', other: '{count} downloading' }, atSpeed: ' at {speed}',
            nothingDownloading: 'Nothing downloading right now', notLinked: 'Your Jellyfin account is not linked to Seerr yet.',
            noRequests: 'No requests yet — find something in Discover.', seerrError: 'Seerr: {msg}',
            units: ['B', 'KB', 'MB', 'GB', 'TB'], perSecond: '/s', dur: { s: 's', min: 'min', h: 'h', d: 'd' },
            allTypes: 'All', moviesOnly: 'Movies', seriesOnly: 'Series',
            allPlatforms: 'All platforms', allGenres: 'All genres',
            sortPopular: 'Popular', sortRating: 'Top rated', clearFilters: 'Clear filters',
            onPlatform: 'On {name}', noBrowseResults: 'No matching titles found for these filters.',
        },
        fr: {
            play: 'Lire', inLibrary: 'Dans la bibliothèque', requested: 'Demandé', downloading: 'En téléchargement', unavailable: 'Indisponible',
            noArrServer: 'Aucun serveur {arr} dans Seerr', noSpace: 'Espace disque insuffisant', noSpaceLeft: 'Espace disque insuffisant ({gb} restants)',
            spaceUnknown: 'Impossible de vérifier l\'espace libre', storageUnknown: 'Stockage inconnu',
            confirmDownload: 'Lancer le téléchargement de « {title} » ?', confirmDownloadSeason: 'Lancer le téléchargement de la saison {n} de « {title} » ?',
            storageFull: 'Stockage plein', dlNextSeason: 'Télécharger la saison suivante · 1080p', dlSeason1: 'Télécharger la saison 1 · 1080p',
            getRest: 'Télécharger le reste en 1080p', download1080: 'Télécharger en 1080p', qualityProfile: 'Profil de qualité : {name}',
            inYourLibrary: 'Dans votre bibliothèque', partlyInLibrary: 'En partie dans votre bibliothèque', requestFailed: 'La demande a échoué',
            requestedFallback: 'demandé', openInSeerr: 'Ouvrir dans Seerr', moreLikeThis: 'Titres similaires', close: 'Fermer',
            series: 'Série', movie: 'Film', recommended: 'Recommandé pour vous', trending: 'Tendances',
            popularMovies: 'Films populaires', popularSeries: 'Séries populaires', comingSoon: 'Prochainement',
            notInLibrary: 'Pas dans votre bibliothèque ? Demandez-le', noResults: 'Aucun résultat sur Seerr pour « {q} ».',
            moreLike: 'Dans la lignée de « {name} »', discover: 'Découvrir', requests: 'Demandes', requestsAndDownloads: 'Demandes et téléchargements',
            searchPlaceholder: 'Rechercher des films et séries à demander…', searchAria: 'Rechercher sur Seerr', moreResults: 'Plus de résultats',
            resultsFor: 'Résultats pour « {q} »', declined: 'Refusée', failed: 'Échec', available: 'Disponible',
            waitingApproval: 'En attente de validation', partiallyAvailable: 'Partiellement disponible', completed: 'Terminée',
            searchingRelease: 'Recherche d\'une version', timeLeft: 'encore {d}', doneAt: 'fin vers {t}',
            requestedLooking: 'Demandée — recherche d\'une version', notRequested: 'Non demandée', deleted: 'Supprimée',
            requestedBy: 'demandé par {name}', downloadSeasonTitle: 'Télécharger la saison {n} en 1080p', downloadSeasonAria: 'Télécharger la saison {n}',
            removeSeasonTitle: 'Retirer la saison {n} de votre demande', deleteSeasonTitle: 'Supprimer la saison {n} du disque',
            deleteSeasonAria: 'Supprimer la saison {n}', confirmRemoveSeason: 'Retirer la saison {n} de « {title} » de votre demande ?',
            confirmDeleteSeason: 'Supprimer la saison {n} de « {title} » ?\n\nSes fichiers d\'épisodes seront définitivement supprimés du disque, tout téléchargement en cours sera annulé, et elle ne sera plus téléchargée sauf si vous la redemandez.',
            seasonDeleted: 'Saison supprimée', seasonN: 'Saison {n}', seasonsN: 'Saisons {list}',
            episodes: { one: '{count} épisode', other: '{count} épisodes' },
            noSeasons: 'Aucune saison trouvée.', loadingSeasons: 'Chargement des saisons…', openInLibrary: 'Ouvrir dans la bibliothèque', seasons: 'Saisons',
            cancelRequest: 'Annuler la demande', confirmCancel: 'Annuler la demande pour « {title} » ?', requestCancelled: 'Demande annulée',
            deleteRequest: 'Supprimer', deleteRequestMovie: 'Supprimer ce film du serveur', deleteRequestSeries: 'Supprimer les saisons de cette demande du serveur',
            confirmDeleteMovie: 'Supprimer « {title} » ?\n\nLe film et ses fichiers seront définitivement supprimés du serveur, et tout téléchargement en cours sera annulé. Vous pourrez le redemander plus tard.',
            confirmDeleteSeries: 'Supprimer votre demande pour « {title} » ({what}) ?\n\nLes fichiers d\'épisodes de ces saisons seront définitivement supprimés du serveur, et tout téléchargement en cours sera annulé. Les autres saisons sont conservées.',
            loading: 'Chargement…', showMore: 'Afficher plus', latestRequests: 'Dernières demandes', mine: 'Les miennes', everyone: 'Tout le monde',
            moviesDisk: 'Disque films : {gb} libres', seriesDisk: 'Disque séries : {gb} libres',
            moviesDiskFull: 'Disque films : plein', seriesDiskFull: 'Disque séries : plein',
            showAllRequests: 'Voir toutes les demandes',
            downloadingCount: { one: '{count} en téléchargement', other: '{count} en téléchargement' }, atSpeed: ' à {speed}',
            nothingDownloading: 'Aucun téléchargement en cours', notLinked: 'Votre compte Jellyfin n\'est pas encore lié à Seerr.',
            noRequests: 'Aucune demande pour l\'instant — trouvez quelque chose dans Découvrir.', seerrError: 'Seerr : {msg}',
            units: ['o', 'Ko', 'Mo', 'Go', 'To'], perSecond: '/s', dur: { s: 's', min: 'min', h: 'h', d: 'j' },
            allTypes: 'Tout', moviesOnly: 'Films', seriesOnly: 'Séries',
            allPlatforms: 'Toutes les plateformes', allGenres: 'Tous les genres',
            sortPopular: 'Populaires', sortRating: 'Mieux notés', clearFilters: 'Réinitialiser',
            onPlatform: 'Sur {name}', noBrowseResults: 'Aucun titre trouvé pour ces filtres.',
        },
    };

    /** Full locale of the Jellyfin UI, e.g. "fr", "en-US". */
    function locale() {
        return document.documentElement.getAttribute('lang') || navigator.language || 'en';
    }

    function langCode() {
        const two = locale().split(/[-_]/)[0].toLowerCase();
        return I18N[two] ? two : 'en';
    }

    /** Translates a key, filling {placeholders}. Pass { count } for plural keys. */
    function t(key, vars) {
        const dict = I18N[langCode()];
        let s = dict[key] != null ? dict[key] : I18N.en[key];
        if (s == null) return key;
        if (typeof s === 'object' && !Array.isArray(s)) {
            const cat = new Intl.PluralRules(locale()).select((vars && vars.count) || 0);
            s = s[cat] || s.other;
        }
        return String(s).replace(/\{(\w+)\}/g, (_, k) => (vars && vars[k] != null ? vars[k] : ''));
    }

    const word = (key) => I18N[langCode()][key] || I18N.en[key];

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
        tvFocus(node);
        return node;
    }

    /** On TV, jellyfin-web's buttons carry `show-focus`, which styles the one the remote is on (accent colour, scale). */
    function tvFocus(node) {
        if ((node.tagName === 'BUTTON' || node.tagName === 'A') && /\b(emby-button|paper-icon-button-light)\b/.test(node.className)
            && document.documentElement.classList.contains('layout-tv')) {
            node.classList.add('show-focus');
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

    async function call(path, query, method, extraHeaders) {
        const client = api();
        const url = client.getUrl(path, query);
        const headers = Object.assign(
            { Authorization: 'MediaBrowser Token="' + client.accessToken() + '"', Accept: 'application/json', 'X-SeerrBridge-Lang': locale() },
            extraHeaders || {});
        const res = await fetch(url, {
            method: method || 'GET',
            headers,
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
        const key = locale() + '|' + path + '?' + new URLSearchParams(query || {}).toString();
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

    async function refreshDownloads(force) {
        if (!force && Date.now() - downloadsAt < 10e3) return activeDownloads;
        try {
            const data = await call('SeerrBridge/Downloads');
            activeDownloads = (data && data.items) || {};
            downloadsAt = Date.now();
        } catch (e) {
            /* keep previous snapshot */
        }
        return activeDownloads;
    }

    function downloadPercent(dls) {
        if (!dls || !dls.length) return null;
        const total = dls.reduce((a, d) => a + (d.size || 0), 0);
        const left = dls.reduce((a, d) => a + (d.sizeLeft || 0), 0);
        if (total <= 0) return null;
        return Math.max(0, Math.min(100, Math.floor((1 - left / total) * 100)));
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
        // Leave the popup's history entry first, so Back from the item page returns here rather than to a closed popup.
        closeModal(() => { location.hash = '#/details?id=' + encodeURIComponent(id); });
    }

    // ------------------------------------------------------------------ cards (native Jellyfin markup)

    const key = (m) => m.mediaType + ':' + m.id;
    const icon = (name) => h('span', { class: 'material-icons ' + name, 'aria-hidden': 'true' });

    function state(m) {
        if (m.status === S.AVAILABLE) {
            return m.jellyfinId ? { label: t('play'), icon: 'play_arrow', primary: true } : { label: t('inLibrary'), icon: 'check', disabled: true };
        }
        if (m.status === S.PENDING) return { label: t('requested'), icon: 'schedule', disabled: true };
        const dls = activeDownloads[key(m)];
        const pct = downloadPercent(dls);
        if (m.status === S.PROCESSING || (dls && dls.length)) {
            return { label: pct != null ? t('downloading') + ' · ' + pct + '%' : t('downloading'), icon: 'file_download', disabled: true };
        }
        if (m.status === S.BLOCKED) return { label: t('unavailable'), icon: 'block', disabled: true };

        const st = storage && storage[m.mediaType];
        if (!st) {
            return { label: t('storageUnknown'), icon: 'block', disabled: true, title: t('spaceUnknown') };
        }
        if (!st.ok) {
            const why = st.reason === 'not-configured'
                ? t('noArrServer', { arr: m.mediaType === 'movie' ? 'Radarr' : 'Sonarr' })
                : st.reason === 'space-unknown'
                    ? t('spaceUnknown')
                    : (st.freeGb != null ? t('noSpaceLeft', { gb: fmtBytes(st.freeGb * 1e9) }) : t('noSpace'));
            return { label: st.reason === 'space-unknown' ? t('storageUnknown') : t('storageFull'), icon: 'block', disabled: true, title: why };
        }
        return {
            label: m.mediaType === 'tv' && cfg.tvFirstSeasonOnly
                ? (m.status === S.PARTIAL ? t('dlNextSeason') : t('dlSeason1'))
                : (m.status === S.PARTIAL ? t('getRest') : t('download1080')),
            icon: 'file_download',
            primary: true,
            title: st && st.profile ? t('qualityProfile', { name: st.profile }) : null,
        };
    }

    function indicator(m) {
        const dls = activeDownloads[key(m)];
        const pct = downloadPercent(dls);
        if (pct != null && m.status !== S.AVAILABLE) {
            return h('div', { class: 'countIndicator indicator sb-pct-indicator', title: t('downloading') + ' · ' + pct + '%' }, pct + '%');
        }
        const map = {
            [S.AVAILABLE]: ['playedIndicator', 'check', t('inYourLibrary')],
            [S.PARTIAL]: ['playedIndicator', 'check', t('partlyInLibrary')],
            [S.PROCESSING]: ['countIndicator', 'hourglass_empty', t('downloading')],
            [S.PENDING]: ['countIndicator', 'schedule', t('requested')],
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
            btn.className = 'sb-action emby-button raised' + (s.primary && !s.disabled ? ' button-submit' : '');
            tvFocus(btn);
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

    async function onAction(m, btn, e) {
        if (!e || !e.isTrusted) return;
        if (m.status === S.AVAILABLE && m.jellyfinId) return goToItem(m.jellyfinId);
        if (btn.disabled || btn.dataset.busy) return;
        btn.dataset.busy = '1';
        btn.disabled = true;
        try {
            const res = await call('SeerrBridge/Request', { mediaType: m.mediaType, tmdbId: m.id, confirm: 'true' }, 'POST', { 'X-SeerrBridge-User-Action': '1' });
            m.status = res.mediaStatus || (res.requestStatus === 2 ? S.PROCESSING : S.PENDING);
            toast('“' + m.title + '” — ' + (res.message || t('requestedFallback')));
            memo.clear();
        } catch (err) {
            toast(err.message || t('requestFailed'), 'err');
            if (err.status === 507) await refreshStorage(true);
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
        btn.addEventListener('click', (e) => { e.preventDefault(); e.stopPropagation(); onAction(m, btn, e); });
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

    // jellyfin-web puts the active layout on <html>: layout-desktop, layout-mobile or layout-tv.
    const isTV = () => document.documentElement.classList.contains('layout-tv');
    const isHoverLayout = () => !/\blayout-(mobile|tv)\b/.test(document.documentElement.className);

    /** Same TV sizing/focus classes jellyfin-web's emby-itemscontainer adds to its own containers. */
    function layoutContainer(el) {
        if (isTV()) el.classList.add('itemsContainer-tv');
        return asItemsContainer(el);
    }

    /**
     * Same DOM as jellyfin-web's cardBuilder for an overflow portrait card, so themes and other plugins
     * (e.g. Jellyfin Enhanced) treat it like any other card. Titles already in the library carry their real
     * Jellyfin data-id/data-type/data-serverid; titles that aren't don't get a data-id, so plugins that look
     * items up by id leave them alone. Extra hooks: data-sb (mediaType:tmdbId), data-sb-type, data-sb-status.
     */
    function card(m, opts) {
        opts = opts || {};
        const shape = opts.shape || 'overflowPortrait';
        // Clicking a card always opens the details popup (no hover instant-download button that could be clicked by mistake).
        const tv = isTV() && !opts.noOverlay;
        const attrs = {
            class: 'card ' + shape + 'Card' + (tv ? ' show-focus show-animation' : '') + ' card-withuserdata sb-card',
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
        if (tv) attrs.type = 'button';
        const node = h(tv ? 'button' : 'div', attrs,
            h('div', { class: 'cardBox cardBox-bottompadded' },
                h('div', { class: 'cardScalable' },
                    h('div', { class: 'cardPadder cardPadder-' + shape }),
                    cardImage(m)),
                opts.noFooter ? null : h('div', { class: 'cardFooter' },
                    h('div', { class: 'cardText cardTextCentered cardText-first' }, h('bdi', null, m.title)),
                    h('div', { class: 'cardText cardTextCentered cardText-secondary' }, h('bdi', null, m.year || ' ')))));
        node._sbMedia = m;
        if (!opts.noOverlay) {
            const open = () => (m.status === S.AVAILABLE && m.jellyfinId ? goToItem(m.jellyfinId) : openModal(m, node));
            node.addEventListener('click', open);
            if (!tv) {
                node.tabIndex = 0;
                node.addEventListener('keydown', (e) => { if (e.key === 'Enter' && e.target === node) open(); });
            }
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
        const list = layoutContainer(section.querySelector('.scrollSlider'));
        const scroller = section.querySelector('[is="emby-scroller"]');
        list.append(...placeholders(8));
        // jellyfin-web normally takes over the scroller (arrow buttons, hidden scrollbar). If it hasn't
        // once the row is on screen, fall back to plain horizontal scrolling with a hidden scrollbar.
        setTimeout(() => { if (!scroller.scroller) scroller.classList.add('emby-scroller', 'sb-fallback'); }, 1500);
        const relayout = () => { try { if (scroller.scroller) scroller.scroller.reload(); } catch (e) { /* ignore */ } };
        const drop = () => { section.dataset.sbDropped = '1'; section.remove(); };

        const note = (text) => list.replaceChildren(h('div', { class: 'sb-note' }, text));
        Promise.all([loader(), refreshStorage(), refreshDownloads()])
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
            .catch((e) => { if (opts.quiet) drop(); else note(t('seerrError', { msg: e.message })); });
        return section;
    }

    // ------------------------------------------------------------------ modal

    // The popup behaves like Jellyfin's own dialogs: it adds a history entry (same URL) so the phone's / browser's
    // Back closes it, closes on the TV remote's Back (jellyfin-web's "back" command) and Escape, keeps the remote's
    // arrow navigation inside it (focuscontainer), locks the page scroll, and gives focus back to the card on close.
    const modal = { el: null, opener: null, history: false, then: null, timer: null };

    function removeModal() {
        if (!modal.el) return;
        clearInterval(modal.timer);
        modal.timer = null;
        modal.el.remove();
        modal.el = null;
        document.documentElement.classList.remove('sb-modal-open');
        document.removeEventListener('keydown', escClose, true);
        document.removeEventListener('command', backClose, true);
        const opener = modal.opener;
        modal.opener = null;
        if (opener && opener.isConnected && !modal.then) {
            try { opener.focus({ preventScroll: true }); } catch (e) { /* ignore */ }
        }
    }

    /** Closes the popup; `then` runs once its history entry is gone (e.g. to navigate somewhere else). */
    function closeModal(then) {
        const fn = typeof then === 'function' ? then : null;
        if (modal.el && modal.history && history.state && history.state.sbModal) {
            modal.then = fn;
            modal.history = false;
            removeModal();
            history.back(); // the popstate handler runs `then`
            return;
        }
        modal.history = false;
        removeModal();
        if (fn) fn();
    }

    window.addEventListener('popstate', () => {
        if (modal.then) {
            const fn = modal.then;
            modal.then = null;
            setTimeout(fn, 0);
            return;
        }
        if (modal.el && !(history.state && history.state.sbModal)) {
            modal.history = false;
            removeModal();
        }
    });

    function escClose(e) {
        if (e.key === 'Escape') { e.stopPropagation(); e.preventDefault(); closeModal(); }
    }

    function backClose(e) {
        if (e.detail && e.detail.command === 'back' && modal.el) { e.preventDefault(); e.stopPropagation(); closeModal(); }
    }

    function openModal(m, opener) {
        const btn = actionButton(m, 'text');
        const buttons = h('div', { class: 'sb-buttons', 'data-sb': key(m) }, btn,
            cfg.publicUrl && !isTV() ? h('a', { class: 'emby-button raised button-alt sb-link-external', href: cfg.publicUrl + '/' + m.mediaType + '/' + m.id, target: '_blank', rel: 'noopener' },
                icon('open_in_new'), h('span', null, t('openInSeerr'))) : null);
        const dlSlot = h('div', { class: 'sb-modal-dl' });
        const paintModalDl = () => {
            const dls = activeDownloads[key(m)];
            const block = dls && dls.length ? downloadBlock({ downloads: dls }) : null;
            dlSlot.replaceChildren(...(block ? [h('div', { class: 'sb-dl-card' }, block)] : []));
            if (btn.isConnected) paintButton(btn, m);
        };
        paintModalDl();
        const metaPills = h('div', { class: 'sb-meta-pills' },
            m.year ? h('span', { class: 'sb-meta-pill' }, String(m.year)) : null,
            h('span', { class: 'sb-meta-pill' }, m.mediaType === 'tv' ? t('series') : t('movie')),
            m.rating ? h('span', { class: 'sb-meta-pill' }, icon('star'), h('span', null, new Intl.NumberFormat(locale(), { maximumFractionDigits: 1, minimumFractionDigits: 1 }).format(m.rating))) : null);
        const hero = h('div', { class: 'sb-hero', style: m.backdrop ? 'background-image:url("' + m.backdrop + '")' : null },
            h('div', { class: 'sb-sheet-grabber', 'aria-hidden': 'true' }),
            h('div', { class: 'sb-hero-inner' },
                card(m, { noOverlay: true, noFooter: true }),
                h('div', { style: 'flex:1 1 auto;min-width:0' },
                    h('h2', null, m.title),
                    metaPills,
                    buttons,
                    dlSlot)));
        let modalSeasonsBox = null;
        if (m.mediaType === 'tv') {
            const seasonsList = h('div', { class: 'sb-seasons' });
            const reloadModalSeasons = () => {
                hub.seasonCache.delete(m.id);
                loadSeasons({ tmdbId: m.id, title: m.title }, seasonsList, () => {
                    reloadModalSeasons();
                    refreshDownloads(true).then(() => { if (dlSlot.isConnected) { paintModalDl(); syncMedia(m); } });
                });
            };
            loadSeasons({ tmdbId: m.id, title: m.title }, seasonsList, reloadModalSeasons);
            modalSeasonsBox = h('div', { class: 'sb-modal-seasons' },
                h('h3', null, t('seasons')),
                seasonsList);
        }
        const body = h('div', { class: 'sb-body' },
            m.overview ? h('p', null, m.overview) : null,
            modalSeasonsBox,
            row(t('moreLikeThis'), () => bridge('Recommendations/' + m.mediaType + '/' + m.id, null, 30 * 60e3), { variant: 'details', quiet: true, limit: 20 }));
        const closeBtn = h('button', { class: 'paper-icon-button-light sb-close', type: 'button', 'aria-label': t('close'), title: t('close'), onclick: () => closeModal() }, icon('close'));
        const dialog = h('div', { class: 'dialog sb-dialog focuscontainer', role: 'dialog', 'aria-modal': 'true', 'aria-label': m.title },
            closeBtn,
            hero, body);
        const overlay = h('div', { class: 'sb-modal' + (isTV() ? ' sb-modal-tv' : ''), onclick: (e) => { if (e.target === overlay) closeModal(); } }, dialog);

        if (modal.el) {
            // Opened from "More like this" inside the popup: swap the content, keep the history entry and the opener.
            modal.el.replaceWith(overlay);
            modal.el = overlay;
        } else {
            modal.el = overlay;
            modal.opener = opener || (document.activeElement !== document.body ? document.activeElement : null);
            document.body.append(overlay);
            document.documentElement.classList.add('sb-modal-open');
            document.addEventListener('keydown', escClose, true);
            document.addEventListener('command', backClose, true);
            try {
                // Same URL, so jellyfin-web's router doesn't navigate; keep its state ({ usr, key, idx }) consistent.
                const st = Object.assign({}, history.state, { sbModal: true, key: Math.random().toString(36).slice(2, 10) });
                if (typeof st.idx === 'number') st.idx += 1;
                history.pushState(st, '');
                modal.history = true;
            } catch (e) {
                modal.history = false;
            }
        }
        dialog.scrollTop = 0;
        // Focus Close rather than Download so pressing Enter to open a card can never accidentally trigger a download.
        try { closeBtn.focus({ preventScroll: true }); } catch (e) { closeBtn.focus(); }
        // Refresh live disk space and active download progress when opening the details modal.
        refreshStorage(true).then(() => { if (btn.isConnected) paintButton(btn, m); });
        refreshDownloads(true).then(() => { if (dlSlot.isConnected) { paintModalDl(); syncMedia(m); } });
        clearInterval(modal.timer);
        modal.timer = setInterval(() => {
            if (!dlSlot.isConnected) { clearInterval(modal.timer); modal.timer = null; return; }
            if (document.visibilityState === 'visible') {
                refreshDownloads(true).then(() => { if (dlSlot.isConnected) { paintModalDl(); syncMedia(m); } });
            }
        }, 10e3);
    }

    // ------------------------------------------------------------------ personal seeds

    async function personalSeeds() {
        const client = api();
        const userId = client.getCurrentUserId();
        const items = (q) => call('Items', Object.assign({ userId, Recursive: true, Fields: 'ProviderIds', EnableImages: false, EnableUserData: false }, q))
            .then((r) => (r && r.Items) || []).catch(() => []);

        const [movies, resumable, favourites, episodes, nextUp] = await Promise.all([
            items({ IncludeItemTypes: 'Movie', Filters: 'IsPlayed', SortBy: 'DatePlayed', SortOrder: 'Descending', Limit: 8 }),
            items({ IncludeItemTypes: 'Movie,Episode', Filters: 'IsResumable', SortBy: 'DatePlayed', SortOrder: 'Descending', Limit: 8, Fields: 'ProviderIds,SeriesId' }),
            items({ IncludeItemTypes: 'Movie,Series', Filters: 'IsFavorite', SortBy: 'Random', Limit: 8 }),
            items({ IncludeItemTypes: 'Episode', Filters: 'IsPlayed', SortBy: 'DatePlayed', SortOrder: 'Descending', Limit: 40, Fields: 'SeriesId' }),
            call('Shows/NextUp', { UserId: userId, Limit: 6, Fields: 'ProviderIds', EnableImages: false, EnableUserData: false }).then((r) => (r && r.Items) || []).catch(() => []),
        ]);
        const seriesIds = [...new Set([...episodes, ...resumable.filter((r) => r.SeriesId), ...nextUp].map((e) => e.SeriesId).filter(Boolean))].slice(0, 6);
        const series = seriesIds.length ? await items({ Ids: seriesIds.join(',') }) : [];

        const out = { movies: new Set(), tv: new Set(), favMovies: new Set(), favTv: new Set() };
        for (const it of favourites) {
            const tmdb = it.ProviderIds && (it.ProviderIds.Tmdb || it.ProviderIds.tmdb);
            if (!tmdb) continue;
            (it.Type === 'Series' ? out.favTv : out.favMovies).add(tmdb);
        }
        for (const it of [...movies, ...resumable.filter((r) => r.Type === 'Movie'), ...series]) {
            const tmdb = it.ProviderIds && (it.ProviderIds.Tmdb || it.ProviderIds.tmdb);
            if (!tmdb) continue;
            (it.Type === 'Series' ? out.tv : out.movies).add(tmdb);
        }
        return {
            movies: [...out.movies].join(','),
            tv: [...out.tv].join(','),
            favMovies: [...out.favMovies].join(','),
            favTv: [...out.favTv].join(','),
        };
    }

    function forYouLoader() {
        const key = 'sb-foryou-' + api().getCurrentUserId() + '-' + locale();
        try {
            const c = JSON.parse(sessionStorage.getItem(key) || 'null');
            if (c && Date.now() - c.at < 30 * 60e3) return Promise.resolve(c.data);
        } catch (e) { /* ignore */ }
        return personalSeeds().then((seeds) => {
            if (!seeds.movies && !seeds.tv && !seeds.favMovies && !seeds.favTv) return { results: [] };
            return call('SeerrBridge/ForYou', {
                movies: [seeds.favMovies, seeds.movies].filter(Boolean).join(','),
                tv: [seeds.favTv, seeds.tv].filter(Boolean).join(','),
            }).then((data) => {
                try { sessionStorage.setItem(key, JSON.stringify({ at: Date.now(), data })); } catch (e) { /* quota */ }
                return data;
            });
        });
    }

    function forYouShelvesLoader(maxShelves) {
        const limit = maxShelves || 5;
        const key = 'sb-shelves-' + api().getCurrentUserId() + '-' + locale() + '-' + limit;
        try {
            const c = JSON.parse(sessionStorage.getItem(key) || 'null');
            if (c && Date.now() - c.at < 20 * 60e3) return Promise.resolve(c.data);
        } catch (e) { /* ignore */ }
        return personalSeeds().then((seeds) => {
            return call('SeerrBridge/ForYou/Shelves', Object.assign({ maxShelves: limit }, seeds)).then((data) => {
                try { sessionStorage.setItem(key, JSON.stringify({ at: Date.now(), data })); } catch (e) { /* quota */ }
                return data;
            });
        }).catch(() => ({ shelves: [] }));
    }

    // ------------------------------------------------------------------ page renderers

    const notInLibrary = (m) => m.status !== S.AVAILABLE;

    function renderPersonalShelvesInto(container, maxShelves) {
        const holder = h('div', { class: 'sb-personal-shelves' });
        container.append(holder);
        forYouShelvesLoader(maxShelves).then((data) => {
            if (!holder.isConnected) return;
            const shelves = (data && data.shelves) || [];
            if (!shelves.length) return;
            const nodes = shelves.map((s) => row(s.title, () => Promise.resolve({ results: s.results || [] }), { quiet: true }));
            holder.replaceChildren(...nodes);
        });
    }

    function renderHome(add) {
        if (cfg.forYou) {
            const holder = h('div', { class: 'sb-home-personal' });
            add(holder);
            forYouShelvesLoader(2).then((data) => {
                if (!holder.isConnected) return;
                const shelves = (data && data.shelves) || [];
                if (!shelves.length) return;
                holder.replaceChildren(...shelves.map((s) => row(s.title, () => Promise.resolve({ results: s.results || [] }), { quiet: true })));
            });
        }
        add(row(t('trending'), () => bridge('Discover/trending'), { filter: notInLibrary }));
        add(row(t('popularMovies'), () => bridge('Discover/movies'), { filter: notInLibrary }));
        add(row(t('popularSeries'), () => bridge('Discover/tv'), { filter: notInLibrary }));
        add(row(t('comingSoon'), () => bridge('Discover/upcoming'), { quiet: true }));
    }

    function renderSearch(add, query) {
        add(row(t('notInLibrary'), () => bridge('Search', { query }, 2 * 60e3),
            { variant: 'search', emptyText: t('noResults', { q: query }) }));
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
        add(row(t('moreLike', { name: item.Name }), () => bridge('Recommendations/' + type + '/' + tmdb, null, 30 * 60e3), { variant: 'details', quiet: true }));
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
        [...page.children].forEach((c) => {
            if (c.dataset && c.dataset.sbHidden && !c.classList.contains('bg-page')) {
                c.classList.remove('hide');
                delete c.dataset.sbHidden;
            }
        });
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
    const hub = {
        timer: null,
        query: sessionStorage.getItem('sb-hub-q') || '',
        type: 'all',
        provider: 0,
        genre: 0,
        tvGenre: 0,
        sort: 'popularity',
        scope: 'mine',
        scopeUserChosen: false,
        take: 20,
        expanded: new Set(),
        seasonCache: new Map(),
    };

    function fmtBytes(n) {
        if (n == null) return '';
        const u = word('units');
        let i = 0;
        while (n >= 1000 && i < u.length - 1) { n /= 1000; i++; }
        const digits = n >= 100 || i === 0 ? 0 : 1;
        return new Intl.NumberFormat(locale(), { maximumFractionDigits: digits, minimumFractionDigits: digits }).format(n) + '\u00a0' + u[i];
    }

    const fmtSpeed = (bps) => fmtBytes(bps) + word('perSecond');

    function fmtDuration(sec) {
        if (sec == null || !isFinite(sec)) return '';
        const u = word('dur');
        sec = Math.round(sec);
        if (sec < 60) return sec + '\u00a0' + u.s;
        const m = Math.round(sec / 60);
        if (m < 60) return m + '\u00a0' + u.min;
        const hrs = Math.floor(m / 60);
        if (hrs < 24) return hrs + '\u00a0' + u.h + ' ' + String(m % 60).padStart(2, '0') + '\u00a0' + u.min;
        return Math.floor(hrs / 24) + '\u00a0' + u.d + ' ' + (hrs % 24) + '\u00a0' + u.h;
    }

    function fmtAgo(iso) {
        const t = Date.parse(iso);
        if (!t) return '';
        const rtf = new Intl.RelativeTimeFormat(locale(), { numeric: 'auto' });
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
        return sameDay ? d.toLocaleTimeString(locale(), { hour: '2-digit', minute: '2-digit' })
            : d.toLocaleString(locale(), { weekday: 'short', hour: '2-digit', minute: '2-digit' });
    }

    function hubTabs(active) {
        const dlCount = Object.keys(activeDownloads || {}).length;
        const tab = (id, label, badge) => h('button', {
            type: 'button',
            class: 'emby-tab-button emby-button' + (isTV() ? ' show-focus' : '') + (active === id ? ' emby-tab-button-active' : ''),
            onclick: () => { location.hash = '#/' + HUB_ROUTE + '?tab=' + id; },
        }, h('div', { class: 'emby-button-foreground' }, label, badge > 0 ? h('span', { class: 'sb-tab-badge' }, String(badge)) : null));
        return h('div', { class: 'sb-hub-tabs padded-left padded-right' },
            h('div', { class: 'emby-tabs-slider' }, tab('discover', t('discover'), 0), tab('requests', t('requests'), dlCount)));
    }

    // ---- Discover tab: search bar + results grid, or discovery rows when the search is empty

    function renderDiscover(add) {
        const input = h('input', { type: 'text', class: 'searchfields-txtSearch emby-input', placeholder: t('searchPlaceholder'), autocomplete: 'off', 'aria-label': t('searchAria') });
        input.value = hub.query;
        add(h('div', { class: 'padded-left padded-right searchFields sb-hub-search' },
            h('div', { class: 'searchFieldsInner flex align-items-center justify-content-center' },
                h('span', { class: 'searchfields-icon material-icons search', 'aria-hidden': 'true' }),
                h('div', { class: 'inputContainer flex-grow', style: 'margin-bottom:0' }, input))));

        const filtersWrap = h('div', { class: 'padded-left padded-right sb-filters' });
        add(filtersWrap);

        const results = h('div', { class: 'sb-hub-results' });
        add(results);

        let filtersData = {
            region: 'FR',
            platforms: [
                { id: 8, name: 'Netflix' },
                { id: 350, name: 'Apple TV+' },
                { id: 337, name: 'Disney+' },
                { id: 119, name: 'Prime Video' },
                { id: 1899, name: 'Max' },
                { id: 381, name: 'Canal+' },
                { id: 283, name: 'Crunchyroll' },
            ],
            genres: [],
        };

        let timer = null;
        let seq = 0;

        const hasActiveFilter = () => hub.type !== 'all' || hub.provider > 0 || hub.genre > 0 || hub.tvGenre > 0 || hub.sort !== 'popularity';

        const paintFilters = () => {
            if (!filtersWrap.isConnected) return;
            const searching = !!input.value.trim();
            filtersWrap.classList.toggle('hide', searching);
            if (searching) return;

            const pill = (label, active, onclick, cls) => h('button', {
                type: 'button',
                class: 'sb-pill' + (cls ? ' ' + cls : '') + (active ? ' active' : ''),
                onclick,
            }, label);

            const typeRow = h('div', { class: 'sb-filter-row' },
                h('div', { class: 'sb-filter-pills sb-type-pills' },
                    pill(t('allTypes'), hub.type === 'all', () => { hub.type = 'all'; show(); }),
                    pill(t('moviesOnly'), hub.type === 'movie', () => { hub.type = 'movie'; show(); }),
                    pill(t('seriesOnly'), hub.type === 'tv', () => { hub.type = 'tv'; show(); })),
                h('div', { class: 'sb-filter-pills sb-sort-pills' },
                    pill(t('sortPopular'), hub.sort === 'popularity', () => { hub.sort = 'popularity'; show(); }),
                    pill(t('sortRating'), hub.sort === 'rating', () => { hub.sort = 'rating'; show(); }),
                    hasActiveFilter() ? h('button', {
                        type: 'button',
                        class: 'sb-pill sb-clear-filters',
                        onclick: () => {
                            hub.type = 'all'; hub.provider = 0; hub.genre = 0; hub.tvGenre = 0; hub.sort = 'popularity';
                            show();
                        },
                    }, t('clearFilters')) : null));

            const platformRow = h('div', { class: 'sb-filter-pills sb-platform-pills' },
                pill(t('allPlatforms'), !hub.provider, () => { hub.provider = 0; show(); }),
                ...filtersData.platforms.map((p) => pill(p.name, hub.provider === p.id, () => {
                    hub.provider = hub.provider === p.id ? 0 : p.id;
                    show();
                })));

            const genreRow = filtersData.genres.length
                ? h('div', { class: 'sb-filter-pills sb-genre-pills' },
                    pill(t('allGenres'), !hub.genre && !hub.tvGenre, () => { hub.genre = 0; hub.tvGenre = 0; show(); }),
                    ...filtersData.genres.slice(0, 18).map((g) => {
                        const isActive = (hub.genre > 0 && hub.genre === g.movieId) || (hub.tvGenre > 0 && hub.tvGenre === g.tvId) || (hub.genre === g.id && g.id > 0);
                        return pill(g.name, isActive, () => {
                            if (isActive) { hub.genre = 0; hub.tvGenre = 0; }
                            else { hub.genre = g.movieId || 0; hub.tvGenre = g.tvId || 0; if (!hub.genre && !hub.tvGenre) hub.genre = g.id; }
                            show();
                        });
                    }))
                : null;

            filtersWrap.replaceChildren(typeRow, platformRow, genreRow);
        };

        const show = () => {
            const q = input.value.trim();
            hub.query = q;
            sessionStorage.setItem('sb-hub-q', q);
            const my = ++seq;
            paintFilters();
            results.replaceChildren();

            if (!q && !hasActiveFilter()) {
                if (cfg.forYou) renderPersonalShelvesInto(results, 5);
                results.append(
                    row(t('trending'), () => bridge('Discover/trending'), { filter: notInLibrary }),
                    row(t('popularMovies'), () => bridge('Discover/movies'), { filter: notInLibrary }),
                    row(t('popularSeries'), () => bridge('Discover/tv'), { filter: notInLibrary }),
                    row(t('onPlatform', { name: 'Netflix' }), () => bridge('Browse', { mediaType: 'all', provider: 8, region: 'FR', page: 1 }, 15 * 60e3), { filter: notInLibrary, quiet: true }),
                    row(t('onPlatform', { name: 'Apple TV+' }), () => bridge('Browse', { mediaType: 'all', provider: 350, region: 'FR', page: 1 }, 15 * 60e3), { filter: notInLibrary, quiet: true }),
                    row(t('onPlatform', { name: 'Disney+' }), () => bridge('Browse', { mediaType: 'all', provider: 337, region: 'FR', page: 1 }, 15 * 60e3), { filter: notInLibrary, quiet: true }),
                    row(t('onPlatform', { name: 'Canal+' }), () => bridge('Browse', { mediaType: 'all', provider: 381, region: 'FR', page: 1 }, 15 * 60e3), { filter: notInLibrary, quiet: true }),
                    row(t('comingSoon'), () => bridge('Discover/upcoming'), { quiet: true }));
                return;
            }

            const titleParts = [];
            if (q) titleParts.push(t('resultsFor', { q }));
            else {
                const plat = filtersData.platforms.find((p) => p.id === hub.provider);
                const gen = filtersData.genres.find((g) => (hub.genre > 0 && g.movieId === hub.genre) || (hub.tvGenre > 0 && g.tvId === hub.tvGenre));
                if (plat) titleParts.push(plat.name);
                if (gen) titleParts.push(gen.name);
                if (hub.type === 'movie') titleParts.push(t('moviesOnly'));
                else if (hub.type === 'tv') titleParts.push(t('seriesOnly'));
                if (!titleParts.length) titleParts.push(hub.sort === 'rating' ? t('sortRating') : t('sortPopular'));
            }

            const grid = layoutContainer(h('div', { class: 'itemsContainer vertical-wrap padded-left padded-right focuscontainer-x' }, placeholders(12, 'portrait')));
            const more = h('button', { type: 'button', class: 'emby-button raised sb-more hide' }, h('span', null, t('moreResults')));
            results.append(h('div', { class: 'verticalSection sb-section' },
                h('h2', { class: 'sectionTitle sectionTitle-cards padded-left padded-right' }, titleParts.join(' · ')),
                grid, h('div', { class: 'padded-left padded-right' }, more)));

            let page = 1;
            const load = (first) => {
                const req = q
                    ? bridge('Search', { query: q, page }, 2 * 60e3)
                    : bridge('Browse', {
                        mediaType: hub.type,
                        genre: hub.genre || undefined,
                        tvGenre: hub.tvGenre || undefined,
                        provider: hub.provider || undefined,
                        region: filtersData.region || 'FR',
                        sort: hub.sort,
                        page,
                    }, 5 * 60e3);
                Promise.all([req, refreshStorage(), refreshDownloads()]).then(([data]) => {
                    if (my !== seq) return;
                    const items = (data && data.results) || [];
                    const cards = items.map((m, index) => card(m, { index, shape: 'portrait' }));
                    const emptyMsg = q ? t('noResults', { q }) : t('noBrowseResults');
                    if (first) grid.replaceChildren(...(cards.length ? cards : [h('div', { class: 'sb-note' }, emptyMsg)]));
                    else grid.append(...cards);
                    more.classList.toggle('hide', !(data && data.totalPages > page));
                }).catch((e) => { if (my === seq) grid.replaceChildren(h('div', { class: 'sb-note' }, t('seerrError', { msg: e.message }))); });
            };
            more.onclick = () => { page++; load(false); };
            load(true);
        };

        bridge('Filters', null, 60 * 60e3).then((f) => {
            if (f && (f.genres || f.platforms)) {
                filtersData = f;
                paintFilters();
            }
        }).catch(() => {});

        input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(show, SEARCH_DEBOUNCE_MS); });
        input.addEventListener('keydown', (e) => { if (e.key === 'Enter') { clearTimeout(timer); show(); } });
        show();
    }

    // ---- Requests tab: latest requests, status, download progress, speed and time left

    function requestState(r) {
        if (r.status === 3) return [t('declined'), 'block', 'declined'];
        if (r.status === 4) return [t('failed'), 'error_outline', 'failed'];
        if (r.mediaStatus === S.AVAILABLE) return [t('available'), 'check', 'available'];
        if (r.downloads.length) {
            const pct = downloadPercent(r.downloads);
            return [pct != null ? t('downloading') + ' · ' + pct + '%' : t('downloading'), 'file_download', 'downloading'];
        }
        if (r.status === 1) return [t('waitingApproval'), 'schedule', 'pending'];
        if (r.mediaStatus === S.PARTIAL) return [t('partiallyAvailable'), 'check', 'partial'];
        if (r.status === 5) return [t('completed'), 'check', 'completed'];
        return [t('searchingRelease'), 'search', 'searching'];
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
            new Intl.NumberFormat(locale(), { style: 'percent' }).format(Math.floor(p * 100) / 100),
            fmtBytes(total - left) + ' / ' + fmtBytes(total),
            speed ? fmtSpeed(speed) : (stalled ? r.downloads[0].status : null),
            secs ? t('timeLeft', { d: fmtDuration(secs) }) : null,
            eta && secs ? t('doneAt', { t: fmtEta(eta) }) : null,
        ].filter(Boolean).join(' · ');
        const eps = r.downloads.map((d) => d.episode).filter(Boolean);
        return h('div', { class: 'sb-dl' },
            progressBar(p),
            h('div', { class: 'listItemBodyText secondary sb-dl-facts' }, facts),
            eps.length ? h('div', { class: 'listItemBodyText secondary' }, eps.slice(0, 6).join(', ') + (eps.length > 6 ? ' +' + (eps.length - 6) : '')) : null);
    }

    // ---- Seasons panel (series on the Requests page)

    const SEASON_STATES = () => ({
        available: [t('inYourLibrary'), 'check'],
        partial: [t('partlyInLibrary'), 'check'],
        downloading: [t('downloading'), 'file_download'],
        pending: [t('waitingApproval'), 'schedule'],
        requested: [t('requestedLooking'), 'search'],
        missing: [t('notRequested'), 'remove'],
        deleted: [t('deleted'), 'delete_outline'],
    });

    function seasonRow(r, s, storageInfo, reload) {
        let [label, ic] = SEASON_STATES()[s.state] || [s.state, 'help_outline'];
        const spct = downloadPercent(s.downloads);
        if (s.state === 'downloading' && spct != null) label += ' · ' + spct + '%';
        const who = !s.mine && s.requestedBy && s.state !== 'missing' ? ' · ' + t('requestedBy', { name: s.requestedBy }) : '';
        const actions = h('div', { class: 'sb-season-actions' });

        if (s.canDownload) {
            const full = !storageInfo || storageInfo.ok === false || s.hasSpace === false;
            actions.append(h('button', {
                type: 'button', class: 'paper-icon-button-light', disabled: full, 'data-sb-act': 'download-' + s.number,
                title: full ? (storageInfo && storageInfo.reason === 'space-unknown' ? t('spaceUnknown') : t('noSpace')) : t('downloadSeasonTitle', { n: s.number }),
                'aria-label': t('downloadSeasonAria', { n: s.number }),
                onclick: async (e) => {
                    if (!e || !e.isTrusted) return;
                    const btn = e.currentTarget;
                    btn.disabled = true;
                    try {
                        const res = await call('SeerrBridge/Request', { mediaType: 'tv', tmdbId: r.tmdbId, season: s.number, confirm: 'true' }, 'POST', { 'X-SeerrBridge-User-Action': '1' });
                        toast('“' + r.title + '” — ' + (res.message || t('requestedFallback')));
                        memo.clear();
                        refreshStorage(true);
                        reload();
                    } catch (err) {
                        btn.disabled = false;
                        toast(err.message, 'err');
                        if (err.status === 507) { refreshStorage(true); reload(); }
                    }
                },
            }, icon('file_download')));
        }

        if (s.canDelete) {
            const pending = s.state === 'pending';
            actions.append(h('button', {
                type: 'button', class: 'paper-icon-button-light sb-season-delete', 'data-sb-act': 'delete-' + s.number,
                title: pending ? t('removeSeasonTitle', { n: s.number }) : t('deleteSeasonTitle', { n: s.number }),
                'aria-label': t('deleteSeasonAria', { n: s.number }),
                onclick: async (e) => {
                    const question = pending
                        ? t('confirmRemoveSeason', { n: s.number, title: r.title })
                        : t('confirmDeleteSeason', { n: s.number, title: r.title });
                    if (!confirm(question)) return;
                    const btn = e.currentTarget;
                    btn.disabled = true;
                    try {
                        const res = await call('SeerrBridge/Series/' + r.tmdbId + '/Seasons/' + s.number + '/Delete', null, 'POST');
                        toast(res.message || t('seasonDeleted'));
                        memo.clear();
                        refreshStorage(true);
                        reload();
                    } catch (err) { btn.disabled = false; toast(err.message, 'err'); }
                },
            }, icon(pending ? 'close' : 'delete')));
        }

        return h('div', { class: 'sb-season', 'data-sb-season': s.number, 'data-sb-state': s.state, 'data-sb-mine': s.mine ? 'true' : 'false' },
            h('div', { class: 'sb-season-main' },
                h('div', { class: 'listItemBodyText' }, s.name || t('seasonN', { n: s.number }),
                    s.episodes ? h('span', { class: 'secondary' }, ' · ' + t('episodes', { count: s.episodes })) : null),
                h('div', { class: 'listItemBodyText secondary sb-req-state' }, icon(ic), h('span', null, label + who)),
                s.downloads && s.downloads.length ? downloadBlock({ downloads: s.downloads }) : null),
            actions);
    }

    function loadSeasons(r, panel, reloadList) {
        const render = (data) => {
            const seasons = (data && data.seasons) || [];
            panel.replaceChildren(...(seasons.length
                ? seasons.map((s) => seasonRow(r, s, data.storage, reload))
                : [h('div', { class: 'sb-note' }, t('noSeasons'))]));
        };
        const reload = () => { hub.seasonCache.delete(r.tmdbId); reloadList(); };
        const cached = hub.seasonCache.get(r.tmdbId);
        if (cached) render(cached); else panel.replaceChildren(h('div', { class: 'sb-note' }, t('loadingSeasons')));
        call('SeerrBridge/Series/' + r.tmdbId + '/Seasons')
            .then((data) => { hub.seasonCache.set(r.tmdbId, data); if (panel.isConnected) render(data); })
            .catch((e) => { if (panel.isConnected && !cached) panel.replaceChildren(h('div', { class: 'sb-note' }, t('seerrError', { msg: e.message }))); });
    }

    function requestItem(r, onChange) {
        const [label, ic, stateKey] = requestState(r);
        const what = r.mediaType === 'tv'
            ? (r.seasons.length ? (r.seasons.length === 1 ? t('seasonN', { n: r.seasons[0] }) : t('seasonsN', { list: r.seasons.join(', ') })) : t('series'))
            : t('movie');
        const meta = [what, hub.scope === 'all' && r.requestedBy ? t('requestedBy', { name: r.requestedBy }) : null, fmtAgo(r.createdAt)].filter(Boolean).join(' · ');

        const actions = h('div', { class: 'listViewUserDataButtons sb-req-actions' });
        if (r.jellyfinId && (r.mediaStatus === S.AVAILABLE || r.mediaStatus === S.PARTIAL)) {
            actions.append(h('button', { type: 'button', class: 'paper-icon-button-light', title: t('openInLibrary'), 'aria-label': t('openInLibrary'), 'data-sb-act': 'play', onclick: () => goToItem(r.jellyfinId) }, icon('play_arrow')));
        }
        let seasonsPanel = null;
        if (r.mediaType === 'tv') {
            const open = hub.expanded.has(r.requestId);
            seasonsPanel = h('div', { class: 'sb-seasons' + (open ? '' : ' hide') });
            const toggle = h('button', {
                type: 'button', class: 'paper-icon-button-light sb-seasons-toggle', title: t('seasons'), 'aria-label': t('seasons'), 'data-sb-act': 'seasons', 'aria-expanded': open ? 'true' : 'false',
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
                type: 'button', class: 'paper-icon-button-light', title: t('cancelRequest'), 'aria-label': t('cancelRequest'), 'data-sb-act': 'cancel',
                onclick: async (e) => {
                    const btn = e.currentTarget;
                    if (!confirm(t('confirmCancel', { title: r.title }))) return;
                    btn.disabled = true;
                    try { await call('SeerrBridge/Requests/' + r.requestId + '/Cancel', null, 'POST'); memo.clear(); toast(t('requestCancelled')); onChange(); }
                    catch (err) { btn.disabled = false; toast(err.message, 'err'); }
                },
            }, icon('close')));
        }

        if (r.canDelete) {
            actions.append(h('button', {
                type: 'button', class: 'paper-icon-button-light sb-req-delete', 'data-sb-act': 'delete',
                title: r.mediaType === 'movie' ? t('deleteRequestMovie') : t('deleteRequestSeries'), 'aria-label': t('deleteRequest'),
                onclick: async (e) => {
                    const btn = e.currentTarget;
                    const question = r.status === 3
                        ? t('confirmCancel', { title: r.title })
                        : r.mediaType === 'movie' ? t('confirmDeleteMovie', { title: r.title }) : t('confirmDeleteSeries', { title: r.title, what });
                    if (!confirm(question)) return;
                    btn.disabled = true;
                    try {
                        const res = await call('SeerrBridge/Requests/' + r.requestId + '/Delete', null, 'POST');
                        memo.clear();
                        hub.seasonCache.delete(r.tmdbId);
                        toast(res.message || t('requestCancelled'));
                        refreshStorage(true);
                        onChange();
                    } catch (err) { btn.disabled = false; toast(err.message, 'err'); }
                },
            }, icon('delete')));
        }

        const image = h('div', {
            class: 'listItemImage listItemImage-large sb-req-img' + (r.poster ? '' : ' defaultCardBackground defaultCardBackground' + (1 + (r.tmdbId % 5))),
            style: r.poster ? 'background-image:url("' + r.poster + '")' : null,
        });
        const item = h('div', {
            class: 'listItem listItem-border sb-req', 'data-sb': r.mediaType + ':' + r.tmdbId, 'data-sb-request': r.requestId,
            'data-sb-state': stateKey,
        },
        image,
        h('div', { class: 'listItemBody' },
            h('h3', { class: 'listItemBodyText' }, h('bdi', null, r.title), r.year ? h('span', { class: 'secondary' }, ' (' + r.year + ')') : null),
            h('div', { class: 'listItemBodyText secondary' }, meta),
            h('div', { class: 'listItemBodyText sb-req-state' }, icon(ic), h('span', null, label)),
            downloadBlock(r)),
        actions,
        seasonsPanel);
        const openIt = () => (r.jellyfinId ? goToItem(r.jellyfinId)
            : openModal({ id: r.tmdbId, mediaType: r.mediaType, title: r.title, year: r.year, poster: r.poster, status: r.mediaStatus }, image));
        // Reachable with a TV remote / keyboard like a button.
        Object.assign(image, { tabIndex: 0, title: r.title });
        image.classList.add('focusable');
        image.setAttribute('role', 'button');
        image.setAttribute('aria-label', r.title);
        image.dataset.sbAct = 'open-item';
        image.addEventListener('click', openIt);
        image.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); openIt(); } });
        return item;
    }

    function renderRequests(add) {
        const summary = h('div', { class: 'padded-left padded-right sb-req-summary secondary' });
        const scope = h('div', { class: 'padded-left padded-right sb-req-scope' });
        const list = asItemsContainer(h('div', { class: 'itemsContainer vertical-list padded-left padded-right sb-req-list focuscontainer-x' }, h('div', { class: 'sb-note' }, t('loading'))));
        const more = h('button', { type: 'button', class: 'emby-button raised sb-more hide' }, h('span', null, t('showMore')));
        const section = h('div', { class: 'verticalSection sb-section sb-requests' },
            h('div', { class: 'sectionTitleContainer padded-left padded-right sb-req-head' },
                h('h2', { class: 'sectionTitle' }, t('latestRequests')),
                scope),
            summary, list, h('div', { class: 'padded-left padded-right' }, more));
        add(section);

        let busy = false;
        let lastJson = null;
        const load = async (opts) => {
            if (busy || !section.isConnected) return;
            busy = true;
            try {
                const data = await call('SeerrBridge/Requests', { scope: hub.scope, take: hub.take });
                // The list refreshes every 10 s: only re-render when something changed (and fmtAgo's minute ticks), and
                // put focus back where it was, so a TV remote or keyboard user doesn't lose their place.
                const json = JSON.stringify(data) + '|' + Math.floor(Date.now() / 60e3);
                if (json === lastJson && !(opts && opts.force)) return;
                lastJson = json;
                const focus = document.activeElement && section.contains(document.activeElement) ? document.activeElement : null;
                const focusReq = focus && focus.closest('[data-sb-request]');
                const focusAct = focus && (focus.dataset.sbAct || (focus.closest('[data-sb-act]') || {}).dataset?.sbAct);
                const focusScope = focus && focus.closest('.sb-req-scope') ? focus.dataset.sbScope : null;
                if (!data.linked && data.canSeeAll && !hub.scopeUserChosen && hub.scope === 'mine') {
                    hub.scope = 'all';
                    busy = false;
                    load({ force: true });
                    return;
                }
                const items = data.items || [];
                if (data.canSeeAll) {
                    const opt = (id, label) => h('button', {
                        type: 'button', class: 'emby-button ' + (hub.scope === id ? 'raised button-submit' : 'button-flat'), 'data-sb-scope': id,
                        onclick: () => { hub.scope = id; hub.scopeUserChosen = true; hub.take = 20; load({ force: true }); },
                    }, h('span', null, label));
                    scope.replaceChildren(opt('mine', t('mine')), opt('all', t('everyone')));
                }
                const active = items.filter((r) => r.downloads.length);
                const speed = active.reduce((a, r) => a + r.downloads.reduce((b, d) => b + (d.speedBps || 0), 0), 0);
                const st = data.storage || {};
                const pills = [
                    h('span', { class: 'sb-summary-pill' + (active.length ? ' active' : '') },
                        icon(active.length ? 'downloading' : 'check_circle_outline'),
                        h('span', null, active.length ? t('downloadingCount', { count: active.length }) + (speed ? t('atSpeed', { speed: fmtSpeed(speed) }) : '') : t('nothingDownloading'))),
                ];
                if (st.movie && st.movie.freeGb != null) {
                    const mFull = st.movie.ok === false || st.movie.freeGb <= 0;
                    pills.push(h('span', { class: 'sb-summary-pill' + (mFull ? ' warn' : '') },
                        icon('movie'),
                        h('span', null, mFull ? t('moviesDiskFull') : t('moviesDisk', { gb: fmtBytes(st.movie.freeGb * 1e9) }))));
                }
                if (st.tv && st.tv.freeGb != null && (!st.movie || st.tv.freeGb !== st.movie.freeGb)) {
                    const tFull = st.tv.ok === false || st.tv.freeGb <= 0;
                    pills.push(h('span', { class: 'sb-summary-pill' + (tFull ? ' warn' : '') },
                        icon('tv'),
                        h('span', null, tFull ? t('seriesDiskFull') : t('seriesDisk', { gb: fmtBytes(st.tv.freeGb * 1e9) }))));
                }
                summary.replaceChildren(h('div', { class: 'sb-summary-bar' }, ...pills));
                if (!data.linked && hub.scope !== 'all') {
                    list.replaceChildren(h('div', { class: 'sb-note' },
                        h('span', null, t('notLinked')),
                        data.canSeeAll ? h('button', {
                            type: 'button', class: 'emby-button raised', style: 'margin-left:1em;',
                            onclick: () => { hub.scope = 'all'; hub.scopeUserChosen = true; load({ force: true }); },
                        }, t('showAllRequests')) : null));
                } else if (!items.length) {
                    list.replaceChildren(h('div', { class: 'sb-note' }, t('noRequests')));
                } else {
                    list.replaceChildren(...items.map((r) => requestItem(r, () => load({ force: true }))));
                }
                more.classList.toggle('hide', !(data.total > items.length));
                if (focus && !focus.isConnected) {
                    const target = (focusScope && scope.querySelector('[data-sb-scope="' + focusScope + '"]'))
                        || (focusReq && list.querySelector('[data-sb-request="' + focusReq.dataset.sbRequest + '"] [data-sb-act="' + focusAct + '"]'))
                        || (focusReq && list.querySelector('[data-sb-request="' + focusReq.dataset.sbRequest + '"] [data-sb-act]'));
                    if (target) { try { target.focus({ preventScroll: true }); } catch (e) { /* ignore */ } }
                }
            } catch (e) {
                list.replaceChildren(h('div', { class: 'sb-note' }, t('seerrError', { msg: e.message })));
            } finally {
                busy = false;
            }
        };
        more.onclick = () => { hub.take += 20; load({ force: true }); };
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
        // jellyfin-web auto-focuses a page when it is shown, before our content exists; on TV start on the active tab.
        if (isTV()) {
            const a = document.activeElement;
            if (!a || a === document.body || !a.isConnected || page.contains(a)) {
                const tabBtn = page.querySelector('.sb-hub-tabs .emby-tab-button-active');
                if (tabBtn) setTimeout(() => { try { tabBtn.focus(); } catch (e) { /* ignore */ } }, 0);
            }
        }
    }

    function setHubTitle(tab) {
        const title = tab === 'requests' ? t('requests') : t('discover');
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
        btn.setAttribute('aria-label', t('requests'));
        btn.setAttribute('title', t('requestsAndDownloads'));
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
            title: t('requestsAndDownloads'), 'aria-label': t('requests'),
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
        // config.json's menuLinks label is the same for everyone ("Discover"); show it in the user's language.
        const label = t('discover');
        if (label !== 'Discover') {
            document.querySelectorAll('a[href="#/seerr"]').forEach((a) => {
                const walker = document.createTreeWalker(a, NodeFilter.SHOW_TEXT);
                for (let n = walker.nextNode(); n; n = walker.nextNode()) {
                    if (n.nodeValue.trim() === 'Discover') n.nodeValue = n.nodeValue.replace('Discover', label);
                }
            });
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
        if (cfg.hub) interceptMenuLinks();
        setInterval(tick, TICK_MS);
        window.addEventListener('hashchange', () => { modal.history = false; removeModal(); setTimeout(tick, 50); });
        document.addEventListener('viewshow', () => setTimeout(tick, 50));
        tick();
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot);
    else boot();
})();
