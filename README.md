# Seerr Bridge for Jellyfin

Brings Seerr (Jellyseerr / Overseerr) into the Jellyfin web UI:

| Where | What you get |
|---|---|
| **Home** | *Recommended for you* (from what you watch or favourite), *Trending*, *Popular movies*, *Popular series* and *Coming soon* rows. Titles you already have are hidden. |
| **Search** | A "Not in your library? Request it" row under Jellyfin's own results. |
| **Movie/series page** | A *More like "…"* row. |
| **Discover page** (`#/seerr`, *Discover* in the top navigation / side menu) | A search bar for anything on Seerr, with results in a grid. With an empty search, it shows the discovery rows. |
| **Requests page** (`#/seerr?tab=requests`, ⬇ button next to search in the header) | Your latest requests and their status: waiting for approval, searching, downloading, available, declined or failed. Downloads show a progress bar, size, **speed**, **time left** and an estimated finish time, refreshed every 10 s. You can cancel pending requests. Jellyfin admins can switch between *Mine* and *Everyone*. Series have a **Seasons** panel: each season's status and download progress, ⬇ to request a missing season, and 🗑 to delete a season **only if it comes from your own request**. |
| **Any card** | A **⬇ Download 1080p** button, status badges (Requested / Downloading / In library), and a details popup. Titles already in the library open the Jellyfin item. |

When the Radarr/Sonarr root folder doesn't have room for the title plus your reserve, the button shows **Storage full** and is disabled. The server checks again on every request.

## How it works

```
jellyfin-web ──(Jellyfin auth)──► /SeerrBridge/* (this plugin) ──(API key, X-Api-User)──► Seerr ──► Radarr / Sonarr
```

* The Seerr API key stays on the Jellyfin server.
* Each request is sent as **the user's own Seerr account**. The plugin matches users by Jellyfin user ID, then by username, so Seerr's permissions, quotas, approval rules and notifications all still apply.
* **1080p:** the request includes the Radarr/Sonarr quality profile you pick in settings. With *Auto-detect*, it uses the first profile whose name contains "1080". It's applied for every user, as long as *Send quality profile with each request* is on (see [Download language](#download-language) for how).
* **Storage:** free space is read live from Radarr/Sonarr's root folder (subtracting active queue downloads and recent in-flight requests, serialized under a lock so rapid requests cannot race past the limit). Space needed = estimated size (one movie, or the episode count of the missing seasons × the per-episode size) + the reserve you set. If the reserve is > 0 and free space cannot be verified, downloads are blocked (fail-closed).
* **Explicit user-initiated downloads only:** there is no auto-download. Clicking a poster opens its details popup (no hover instant-download button), every download requires an explicit trusted user click and confirmation (with `X-SeerrBridge-User-Action: 1` enforced server-side), and Seerr Bridge's Radarr/Sonarr language profiles disable automatic background quality upgrades (`upgradeAllowed = false`).
* **TV:** by default only **one season at a time** is requested: season 1 for a new series, then the next missing season once you have it. Turn off *Series: download only one season at a time* in the settings to request every missing season (except specials) at once.

## Requirements

* Jellyfin **10.11.x**. For 10.10, change the target to `net8.0` and the package versions to `10.10.*`.
* Seerr, or Jellyseerr, with Jellyfin users imported (Seerr → Users → Import Jellyfin Users), or users who have signed in to Seerr once.
* Recommended: the [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) plugin. With it, the UI script is added in memory, which survives Jellyfin updates and works when the web folder is read-only (Docker). Without it, the plugin edits `jellyfin-web/index.html` directly.

## Install (from the Jellyfin dashboard)

1. **Dashboard → Plugins → Repositories (⚙) → +** and add:
   - Name: `Seerr Bridge`
   - URL: `https://raw.githubusercontent.com/PandowLIVE/jellyfin-plugin-seerrbridge/main/manifest.json`
2. **Dashboard → Plugins → Catalog** → *Seerr Bridge* → **Install**, then restart Jellyfin.
3. **Dashboard → Plugins → Seerr Bridge**: enter the Seerr URL (as the Jellyfin *server* reaches it) and API key → **Save & test connection**, pick the 1080p profiles, save.
4. Hard-refresh the web client (Ctrl/Cmd+Shift+R).

Updates show up in the dashboard automatically when a new version is released.

If the logs say index.html can't be written: install File Transformation, or add `<script src="../SeerrBridge/client.js"></script>` with the JavaScript Injector plugin.

## Releasing a new version

```sh
git tag v1.0.1 && git push origin v1.0.1
```

The `release` workflow builds the plugin, attaches `seerr-bridge_1.0.1.0.zip` to a GitHub release, and adds the version (with its MD5 checksum) to `manifest.json`.

## Build locally

```sh
dotnet publish Jellyfin.Plugin.SeerrBridge/Jellyfin.Plugin.SeerrBridge.csproj -c Release -o dist
# copy dist/Jellyfin.Plugin.SeerrBridge.dll to <jellyfin config>/plugins/SeerrBridge_1.0.0.0/ and restart
```

Download progress comes from Radarr/Sonarr's queue, through Seerr, which refreshes it about once a minute. Seerr doesn't report speed, so it's calculated as size left ÷ time left, based on the download client's own estimate.

The Discover / Requests page uses jellyfin-web's built-in page for unknown routes, so the header, back button and theme work as on any other page. The *Discover* link is added to the `menuLinks` list in `config.json` as it's served, so jellyfin-web shows it natively in both the modern and classic layouts. The ⬇ Requests button is a copy of the header's own search button.

### Download language

*Download language* (Dashboard → Plugins → Seerr Bridge, defaults to **French**) makes every request only grab releases
with that audio language. For example, *French* only grabs VF / VFF / VFQ / MULTi releases and rejects VOSTFR / SUBFRENCH.
*Original language* only grabs releases in the title's original language.

When a language is set, Seerr Bridge configures the full Radarr and Sonarr pipeline (using the servers configured in Seerr):

* **Custom formats:** it creates/updates **Seerr Bridge · French** matching releases with that audio language (and for French,
  explicitly excluding `VOSTFR` / `SUBFRENCH` subtitle-only releases). For French, it also adds preference formats
  **Seerr Bridge · MULTi** (+50) and **Seerr Bridge · VFF** (+25) so Radarr and Sonarr prefer `MULTi` and France French
  (`VFF` / `TRUEFRENCH`) over `VFQ` without blocking `VFQ` when it's the only French release available.
* **Quality profile copy:** it adds a copy of your 1080p quality profile named **HD-1080p · French**. The copy scores the
  primary language format +1000 and requires that score, so releases without the language are rejected while your other scores
  are kept. In Radarr, the copy's native *Language* is also set to the chosen language. On Sonarr v3 (without Custom Formats),
  it falls back to a Sonarr language profile.
* **Indexer Multi Languages:** when *Configure indexers' Multi Languages automatically* is enabled (default), enabled
  Radarr/Sonarr indexers whose *Multi Languages* setting is empty are updated to include the download language so `MULTi`
  releases are recognized automatically. Indexers that already have custom *Multi Languages* are left untouched.
* **Existing items:** when requesting a new season of a series already in Sonarr (or re-requesting a movie in Radarr), Seerr
  Bridge ensures the existing item in Radarr/Sonarr is switched to the language profile before searching.
* Requests then use the copy. Your existing base profiles are never changed. Each time you test the settings or after
  10 minutes, the copy is rebuilt from the 1080p profile, so later changes to that profile carry over.

Click **Save & test connection** to create them straight away and check they work (including indexer `MULTi` readiness).

Seerr only accepts a chosen profile from users with the *Advanced Requests* permission. So that it applies to
everyone, Seerr Bridge:

* **Users with Advanced Requests:** requests as the user.
* **Users Seerr would approve automatically anyway:** requests on the user's behalf (still attributed to them, and
  their quota still applies).
* **Everyone else:** requests as the user. The request stays *pending* as your Seerr rules require, and Seerr Bridge
  then sets the profile on it, so it's used once an admin approves it.

### Deleting requests

On the Requests page, the 🗑 button deletes one of **your own** requests. This applies to administrators too.

* **Waiting for approval or declined:** the request is cancelled.
* **Movie:**
  * Its downloads are cancelled, and it's removed from Radarr **with its files**.
  * It's reset in Seerr, so it shows as not requested and can be requested again.
  * This is refused if someone else also requested it.
* **Series:**
  * The seasons of that request are deleted, as described below, and the request is removed.
  * Other seasons are never touched: those already in the library, or requested by someone else.

### Deleting a season

Only seasons from **your own** Seerr request can be deleted. This applies to administrators too.

* **Waiting for approval:** the season is taken out of the request, or the request is cancelled if it was the only season. No files exist yet.
* **Requested, downloading or downloaded:** through Sonarr, the season stops being monitored (so it isn't downloaded again), its queued downloads are removed from the download client, and its episode files are **deleted from disk**. Jellyfin then rescans the library, and Seerr's *availability sync* job runs two minutes later so Seerr also sees the season as gone. Until then the season shows as *Deleted*.

Radarr and Sonarr are reached with the address and API key configured in Seerr (Seerr → Settings → Services), so those addresses must also be reachable from the Jellyfin server.

## Phones, tablets and TVs

The interface follows the layout Jellyfin is using (desktop, mobile or TV):

- **Phones and tablets**:
  - Tapping a Seerr poster opens its popup. Cards have no hover buttons, so a tap never starts a download by itself.
  - On phones the popup is a full-screen sheet that respects notches and home indicators.
  - Back (gesture, button or browser) closes the popup, the same way Jellyfin's own dialogs close.
  - On the Requests page, rows are compact and the season list uses the full width.
- **TVs (remote control)**:
  - Seerr cards, tabs and buttons can all be reached with the arrow keys, and show the same focus effect as Jellyfin's.
  - The popup keeps the remote's focus inside it, the remote's Back closes it, and focus returns to the card you came from.
  - The Requests page keeps your place when it refreshes every 10 seconds.
  - "Open in Seerr" is hidden on TV.

This applies wherever the Jellyfin **web** interface runs: browsers, the official Jellyfin Android and iOS apps, the
desktop app, and the LG webOS / Samsung Tizen TV apps. Native clients that don't use the web interface (the Android TV
app, Swiftfin, Findroid, Infuse, Roku…) can't load web plugins, so Seerr Bridge doesn't show up in them.

## Languages

The interface is available in **English** and **French** and follows each user's Jellyfin display language
(Profile → Display → Language), falling back to the browser language and then English. This covers:

- the buttons, rows, Discover/Requests pages, the season list, confirmations and toasts,
- the messages from the server (request sent, not enough storage, season deleted, errors),
- the plugin settings page in the dashboard,
- numbers, sizes (GB / Go), speeds, dates and relative times, formatted for that language.

Titles, overviews and posters from Seerr (search, trending, upcoming, recommendations, seasons) are requested in the
user's language too. The **Popular movies** and **Popular series** rows are the exception: Seerr returns them in
its own display language (Seerr → Settings → General → Display Language).

To add a language, copy the `en` block in `Web/seerr-bridge.js` (`I18N`), `Services/Texts.cs` and
`Configuration/configPage.html`, translate it, and give it the two-letter language code. Missing keys fall back to English.

## Styling & other plugins

Seerr rows reuse jellyfin-web's own components, so themes, skins and plugins such as Jellyfin Enhanced style and enhance them like built-in rows:

* **Sections** copy the native markup for their page: home (`.verticalSection` directly inside `.homeSectionsContainer`), search (the `SearchResultsRow` layout next to `.searchResults`) and movie/series pages (`.detailVerticalSection` after *More like this*). Each one uses Jellyfin's `emby-scroller`, with its arrow buttons and hidden scrollbar.
* **Cards** use the same structure as cardBuilder: `.card.overflowPortraitCard > .cardBox > .cardScalable > .cardImageContainer`, plus `.cardOverlayContainer` and `.cardFooter > .cardText`. Status icons use `.cardIndicators .indicator`.
* Titles **already in your library** carry their real `data-id`, `data-type` and `data-serverid`, so plugins that work on library items apply to them. Titles that aren't in the library have no `data-id`, so those plugins skip them.
* Extra hooks for your own CSS: `.sb-section`, `.sb-card`, `[data-sb="movie:603"]`, `[data-sb-type="tv"]`, `[data-sb-status="2"]` (1 unknown, 2 requested, 3 downloading, 4 partially available, 5 available).

## API (all need a Jellyfin login)

| Endpoint | Purpose |
|---|---|
| `GET /SeerrBridge/client.js` | Web UI script (anonymous) |
| `GET /SeerrBridge/Config` | Feature flags |
| `GET /SeerrBridge/Search?query=` | Seerr search |
| `GET /SeerrBridge/Discover/{trending\|movies\|tv\|upcoming}` | Discover rows |
| `GET /SeerrBridge/Recommendations/{movie\|tv}/{tmdbId}` | More like this |
| `GET /SeerrBridge/ForYou?movies=&tv=` | Personal recommendations |
| `GET /SeerrBridge/Storage` | Free-space status |
| `POST /SeerrBridge/Request?mediaType=&tmdbId=` | Request in 1080p as the current user |
| `GET /SeerrBridge/Requests?scope=mine\|all&take=` | Latest requests with download progress, speed and time left |
| `POST /SeerrBridge/Requests/{id}/Cancel` | Cancel a pending request |
| `POST /SeerrBridge/Requests/{id}/Delete` | Delete one of your own requests (cancels it, or deletes the movie / the request's seasons with their files) |
| `GET /SeerrBridge/Series/{tmdbId}/Seasons` | Per-season state, progress and allowed actions for the current user |
| `POST /SeerrBridge/Request?mediaType=tv&tmdbId=&season=` | Request one specific season |
| `POST /SeerrBridge/Series/{tmdbId}/Seasons/{n}/Delete` | Delete a season from your own request |
| `GET /SeerrBridge/Admin/Test` | Connection test (admins only) |

The web UI works in browsers and the Jellyfin desktop and mobile apps that use jellyfin-web. Native clients such as Android TV, Swiftfin and Infuse don't load web plugins.
