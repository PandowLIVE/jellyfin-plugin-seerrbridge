using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using Jellyfin.Plugin.SeerrBridge.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrBridge.Api;

/// <summary>
/// Endpoints used by the injected web UI. Every Seerr call is proxied here so the API key stays on the server.
/// </summary>
[ApiController]
[Route("SeerrBridge")]
public class SeerrBridgeController : ControllerBase
{
    private const string TmdbImage = "https://image.tmdb.org/t/p/";
    private const double Gb = 1_000_000_000d;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Dictionary<string, string> DiscoverPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["trending"] = "discover/trending",
        ["movies"] = "discover/movies",
        ["tv"] = "discover/tv",
        ["upcoming"] = "discover/movies/upcoming",
    };

    private readonly SeerrClient _seerr;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly SonarrClient _sonarr;
    private readonly ILogger<SeerrBridgeController> _logger;

    public SeerrBridgeController(
        SeerrClient seerr,
        SonarrClient sonarr,
        IUserManager userManager,
        ILibraryManager libraryManager,
        ILogger<SeerrBridgeController> logger)
    {
        _sonarr = sonarr;
        _libraryManager = libraryManager;
        _seerr = seerr;
        _userManager = userManager;
        _logger = logger;
    }

    private static readonly Regex LanguagePattern = new("^[a-zA-Z]{2,3}([-_][a-zA-Z0-9]{2,4})?$", RegexOptions.Compiled);

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>Gets the user's Jellyfin display language, sent by the web client (e.g. "fr", "en-US").</summary>
    private string? UserLanguage
    {
        get
        {
            var lang = Request.Headers["X-SeerrBridge-Lang"].ToString();
            return LanguagePattern.IsMatch(lang) ? lang.Replace('_', '-') : null;
        }
    }

    /// <summary>Message in the user's language.</summary>
    private string L(string key, params object?[] args) => Texts.Get(UserLanguage, key, args);

    /// <summary>Query string fragment so Seerr returns titles and overviews in the user's language.</summary>
    private string Lq => UserLanguage is { } l ? "&language=" + Uri.EscapeDataString(l) : string.Empty;

    /// <summary>Adds the user's language to a Seerr path that has no query string yet.</summary>
    private string WithLang(string path) => UserLanguage is { } l ? path + "?language=" + Uri.EscapeDataString(l) : path;

    /// <summary>The browser-side script (loaded by jellyfin-web).</summary>
    [HttpGet("client.js")]
    [AllowAnonymous]
    public IActionResult GetClientScript()
    {
        var stream = typeof(SeerrBridgeController).Assembly
            .GetManifestResourceStream("Jellyfin.Plugin.SeerrBridge.Web.seerr-bridge.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(stream, "application/javascript; charset=utf-8");
    }

    /// <summary>Feature flags for the web UI.</summary>
    [HttpGet("Config")]
    [Authorize]
    public IActionResult GetClientConfig()
    {
        var c = Config;
        return Json(new
        {
            configured = SeerrClient.IsConfigured,
            homeRows = c.EnableHomeRows,
            forYou = c.EnablePersonalRecommendations,
            search = c.EnableSearch,
            details = c.EnableDetailRecommendations,
            hub = c.EnableRequestsPage,
            publicUrl = string.IsNullOrWhiteSpace(c.PublicSeerrUrl) ? null : c.PublicSeerrUrl.TrimEnd('/'),
            tvFirstSeasonOnly = c.TvFirstSeasonOnly,
        });
    }

    [HttpGet("Search")]
    [Authorize]
    public Task<IActionResult> Search([FromQuery] string query, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return Json(new { results = Array.Empty<object>() });
            }

            var q = Uri.EscapeDataString(query.Trim());
            var data = await _seerr.GetAsync($"search?query={q}&page={Math.Max(1, page)}{Lq}", TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            return Json(new
            {
                results = MapResults(data?["results"]),
                page = SeerrClient.Int(data?["page"]) ?? 1,
                totalPages = SeerrClient.Int(data?["totalPages"]) ?? 1,
            });
        });
    }

    [HttpGet("Discover/{kind}")]
    [Authorize]
    public Task<IActionResult> Discover([FromRoute] string kind, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            if (!DiscoverPaths.TryGetValue(kind, out var path))
            {
                return NotFound();
            }

            var data = await _seerr.GetAsync($"{path}?page={Math.Max(1, page)}{Lq}", TimeSpan.FromMinutes(15), ct).ConfigureAwait(false);
            return Json(new { results = MapResults(data?["results"]) });
        });
    }

    /// <summary>"More like this" for a TMDB movie/show.</summary>
    [HttpGet("Recommendations/{mediaType}/{tmdbId:int}")]
    [Authorize]
    public Task<IActionResult> Recommendations([FromRoute] string mediaType, [FromRoute] int tmdbId, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var type = NormalizeType(mediaType);
            if (type is null)
            {
                return BadRequest();
            }

            var results = await RecommendationsFor(type, tmdbId, ct).ConfigureAwait(false);
            return Json(new { results });
        });
    }

    /// <summary>
    /// Personal recommendations: aggregates Seerr recommendations of the titles the user recently watched/favourited
    /// (the browser sends their TMDB ids), ranks them by how often and how highly they appear, and drops what's already in the library.
    /// </summary>
    [HttpGet("ForYou")]
    [Authorize]
    public Task<IActionResult> ForYou([FromQuery] string? movies, [FromQuery] string? tv, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var seeds = ParseIds(movies).Select(id => (Type: "movie", Id: id))
                .Concat(ParseIds(tv).Select(id => (Type: "tv", Id: id)))
                .Distinct()
                .Take(12)
                .ToList();

            var seedKeys = seeds.Select(s => s.Type + ":" + s.Id).ToHashSet();
            var lists = await Task.WhenAll(seeds.Select(async s =>
            {
                try
                {
                    return await RecommendationsFor(s.Type, s.Id, ct).ConfigureAwait(false);
                }
                catch (SeerrException)
                {
                    return new List<MediaCard>();
                }
            })).ConfigureAwait(false);

            var scores = new Dictionary<string, (MediaCard Card, double Score)>();
            foreach (var list in lists)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var card = list[i];
                    var key = card.MediaType + ":" + card.Id;
                    if (seedKeys.Contains(key) || card.Status == 5)
                    {
                        continue;
                    }

                    var weight = 1.0 + ((20.0 - Math.Min(i, 19)) / 20.0) + ((card.Rating ?? 0) / 20.0);
                    scores[key] = scores.TryGetValue(key, out var prev) ? (prev.Card, prev.Score + weight) : (card, weight);
                }
            }

            var results = scores.Values.OrderByDescending(v => v.Score).Take(40).Select(v => v.Card).ToList();
            return Json(new { results });
        });
    }

    /// <summary>Whether there is room on the download disks for a 1080p movie / season.</summary>
    [HttpGet("Storage")]
    [Authorize]
    public Task<IActionResult> Storage(CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var movie = await _seerr.GetArrTargetAsync("radarr", ct).ConfigureAwait(false);
            var tv = await _seerr.GetArrTargetAsync("sonarr", ct).ConfigureAwait(false);
            return Json(new
            {
                movie = StorageInfo(movie, Config.MovieSizeGb),
                tv = StorageInfo(tv, Config.EpisodeSizeGb * 10),
            });
        });
    }

    /// <summary>Requests a movie, or every missing season of a show, in 1080p.</summary>
    [HttpPost("Request")]
    [Authorize]
    public Task<IActionResult> CreateRequest([FromQuery] string mediaType, [FromQuery] int tmdbId, [FromQuery] int? season = null, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var type = NormalizeType(mediaType);
            if (type is null || tmdbId <= 0)
            {
                return BadRequest(new { message = L("invalid_media") });
            }

            // 1. Who is asking?
            var (jfUserId, username) = CurrentUser();
            int? seerrUser = null;
            if (jfUserId.HasValue)
            {
                seerrUser = await _seerr.ResolveSeerrUserAsync(jfUserId.Value, username, ct).ConfigureAwait(false);
            }

            if (seerrUser is null && !Config.AllowUnmappedUsers)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    message = L("not_linked")
                });
            }

            // 2. Where will it go, and is there room?
            var target = await _seerr.GetArrTargetAsync(type == "movie" ? "radarr" : "sonarr", ct).ConfigureAwait(false);
            if (target is null)
            {
                return StatusCode(StatusCodes.Status409Conflict, new { message = L("no_arr", type == "movie" ? "Radarr" : "Sonarr") });
            }

            var body = new JsonObject
            {
                ["mediaType"] = type,
                ["mediaId"] = tmdbId,
                ["is4k"] = false,
            };

            double requiredGb;
            string what = L("what_movie");
            if (type == "tv")
            {
                var show = await _seerr.GetAsync($"tv/{tmdbId}", null, ct).ConfigureAwait(false);
                List<int> seasons;
                int episodes;
                if (season is > 0)
                {
                    // A specific season, from the seasons panel.
                    var target1 = (show?["seasons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                        .FirstOrDefault(s => SeerrClient.Int(s["seasonNumber"]) == season);
                    if (target1 is null)
                    {
                        return NotFound(new { message = L("season_not_found", season) });
                    }

                    seasons = new List<int> { season.Value };
                    episodes = SeerrClient.Int(target1["episodeCount"]) ?? 10;
                    _seerr.ForgetSeasonDeleted(tmdbId, season.Value);
                }
                else
                {
                    (seasons, episodes) = MissingSeasons(show, Config.TvFirstSeasonOnly);
                }

                if (seasons.Count == 0)
                {
                    return StatusCode(StatusCodes.Status409Conflict, new { message = L("all_requested") });
                }

                body["seasons"] = new JsonArray(seasons.Select(s => (JsonNode)s).ToArray());
                requiredGb = Math.Max(1, episodes) * Config.EpisodeSizeGb;
                what = seasons.Count == 1
                    ? L("what_season", seasons[0])
                    : L("what_seasons", string.Join(", ", seasons));
            }
            else
            {
                requiredGb = Config.MovieSizeGb;
            }

            if (target.FreeBytes.HasValue)
            {
                var freeGb = target.FreeBytes.Value / Gb;
                if (freeGb - requiredGb < Config.ReserveFreeSpaceGb)
                {
                    return StatusCode(StatusCodes.Status507InsufficientStorage, new
                    {
                        message = L("no_space", freeGb, requiredGb, Config.ReserveFreeSpaceGb)
                    });
                }
            }

            if (Config.SendProfileOverride)
            {
                body["serverId"] = target.ServerId;
                body["profileId"] = target.ProfileId;
                if (!string.IsNullOrEmpty(target.RootFolder))
                {
                    body["rootFolder"] = target.RootFolder;
                }
            }

            // 3. Request it, attributed to the user's Seerr account (quotas, approvals and notifications apply).
            var created = await _seerr.PostAsync("request", body, seerrUser, ct).ConfigureAwait(false);
            _seerr.ClearCache();

            var requestStatus = SeerrClient.Int(created?["status"]) ?? 1; // 1 pending approval, 2 approved
            var mediaStatus = SeerrClient.Int(created?["media"]?["status"]) ?? (requestStatus == 2 ? 3 : 2);
            _logger.LogInformation("Seerr Bridge: {User} requested {Type} {TmdbId} ({Profile})", username, type, tmdbId, target.ProfileName);

            return Json(new
            {
                requestStatus,
                mediaStatus,
                profile = target.ProfileName,
                message = requestStatus == 2
                    ? L("requested_approved", what, target.ProfileName ?? "1080p")
                    : L("requested_pending", what),
            });
        });
    }

    /// <summary>Admin: checks the connection and lists quality profiles for the settings page.</summary>
    [HttpGet("Admin/Test")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<IActionResult> Test(CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            _seerr.ClearCache();
            var status = await _seerr.GetAsync("status", null, ct).ConfigureAwait(false);
            var radarr = await SafeTarget("radarr", ct).ConfigureAwait(false);
            var sonarr = await SafeTarget("sonarr", ct).ConfigureAwait(false);

            var (jfId, name) = CurrentUser();
            int? me = jfId.HasValue ? await _seerr.ResolveSeerrUserAsync(jfId.Value, name, ct).ConfigureAwait(false) : null;

            return Json(new
            {
                ok = true,
                version = SeerrClient.Str(status?["version"]),
                linkedUsers = _seerr.MappedUserCount,
                adminLinked = me.HasValue,
                radarr = TargetInfo(radarr),
                sonarr = TargetInfo(sonarr),
            });
        });
    }

    /// <summary>
    /// Latest requests with live download progress (from Radarr/Sonarr's queue, via Seerr).
    /// Users see their own requests; Jellyfin administrators can also see everyone's (scope=all).
    /// </summary>
    [HttpGet("Requests")]
    [Authorize]
    public Task<IActionResult> Requests([FromQuery] string? scope, [FromQuery] int take = 20, [FromQuery] int skip = 0, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var (jfId, name) = CurrentUser();
            var isAdmin = User.IsInRole("Administrator");
            int? seerrUser = jfId.HasValue ? await _seerr.ResolveSeerrUserAsync(jfId.Value, name, ct).ConfigureAwait(false) : null;
            var everyone = isAdmin && string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);

            var storage = new
            {
                movie = StorageInfo(await SafeTarget("radarr", ct).ConfigureAwait(false), Config.MovieSizeGb),
                tv = StorageInfo(await SafeTarget("sonarr", ct).ConfigureAwait(false), Config.EpisodeSizeGb * 10),
            };

            if (!everyone && seerrUser is null)
            {
                return Json(new { canSeeAll = isAdmin, linked = false, total = 0, storage, items = Array.Empty<object>() });
            }

            take = Math.Clamp(take, 1, 50);
            skip = Math.Max(0, skip);
            var path = $"request?take={take}&skip={skip}&filter=all&sort=added&sortDirection=desc"
                + (everyone ? string.Empty : $"&requestedBy={seerrUser}");
            var data = await _seerr.GetAsync(path, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            var results = (data?["results"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var items = await Task.WhenAll(results.Select(r => MapRequest(r, seerrUser, isAdmin, ct))).ConfigureAwait(false);

            return Json(new
            {
                canSeeAll = isAdmin,
                linked = seerrUser.HasValue,
                total = SeerrClient.Int(data?["pageInfo"]?["results"]) ?? items.Length,
                storage,
                items,
            });
        });
    }

    /// <summary>Cancels a pending request (Seerr allows this for your own pending requests; admins can cancel any).</summary>
    [HttpPost("Requests/{requestId:int}/Cancel")]
    [Authorize]
    public Task<IActionResult> CancelRequest([FromRoute] int requestId, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var (jfId, name) = CurrentUser();
            var isAdmin = User.IsInRole("Administrator");
            int? seerrUser = jfId.HasValue ? await _seerr.ResolveSeerrUserAsync(jfId.Value, name, ct).ConfigureAwait(false) : null;
            if (!isAdmin && seerrUser is null)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = L("not_linked_short") });
            }

            // Admins act as the API key owner; everyone else as themselves, so Seerr's own rules apply.
            await _seerr.DeleteAsync($"request/{requestId}", isAdmin ? null : seerrUser, ct).ConfigureAwait(false);
            _seerr.ClearCache();
            _logger.LogInformation("Seerr Bridge: {User} cancelled request {RequestId}", name, requestId);
            return Json(new { ok = true });
        });
    }

    private async Task<object> MapRequest(JsonObject r, int? seerrUser, bool isAdmin, CancellationToken ct)
    {
        var media = r["media"];
        var type = SeerrClient.Str(media?["mediaType"]) ?? SeerrClient.Str(r["type"]) ?? "movie";
        var tmdbId = SeerrClient.Int(media?["tmdbId"]) ?? 0;

        JsonNode? details = null;
        if (tmdbId > 0)
        {
            try
            {
                details = await _seerr.GetAsync(WithLang($"{type}/{tmdbId}"), TimeSpan.FromHours(6), ct).ConfigureAwait(false);
            }
            catch (SeerrException)
            {
                // Title lookup is cosmetic; keep the request.
            }
        }

        var date = SeerrClient.Str(type == "movie" ? details?["releaseDate"] : details?["firstAirDate"]);
        var poster = SeerrClient.Str(details?["posterPath"]);
        var status = SeerrClient.Int(r["status"]) ?? 1;
        var ownerId = SeerrClient.Int(r["requestedBy"]?["id"]);
        var downloads = (media?["downloadStatus"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Select(MapDownload)
            .ToList();

        return new
        {
            requestId = SeerrClient.Int(r["id"]) ?? 0,
            status,
            mediaStatus = SeerrClient.Int(media?["status"]) ?? 1,
            mediaType = type,
            tmdbId,
            title = SeerrClient.Str(type == "movie" ? details?["title"] : details?["name"]) ?? $"TMDB {tmdbId}",
            year = date is { Length: >= 4 } ? date[..4] : null,
            poster = poster is null ? null : TmdbImage + "w185" + poster,
            jellyfinId = SeerrClient.Str(media?["jellyfinMediaId"]),
            requestedBy = SeerrClient.Str(r["requestedBy"]?["displayName"]),
            createdAt = SeerrClient.Str(r["createdAt"]),
            seasons = (r["seasons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(s => SeerrClient.Int(s["seasonNumber"]) ?? 0).Where(n => n > 0).OrderBy(n => n).ToList(),
            canCancel = status == 1 && (isAdmin || (seerrUser.HasValue && ownerId == seerrUser)),
            downloads,
        };
    }

    private static object MapDownload(JsonObject d)
    {
        var size = SeerrClient.Long(d["size"]) ?? 0;
        var left = SeerrClient.Long(d["sizeLeft"]) ?? 0;
        var eta = SeerrClient.Str(d["estimatedCompletionTime"]);

        // Radarr/Sonarr report time left as "hh:mm:ss" or "d.hh:mm:ss"; fall back to the ETA.
        double? seconds = null;
        if (TimeSpan.TryParse(SeerrClient.Str(d["timeLeft"]), CultureInfo.InvariantCulture, out var span))
        {
            seconds = span.TotalSeconds;
        }
        else if (DateTimeOffset.TryParse(eta, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
        {
            seconds = Math.Max(0, (at - DateTimeOffset.UtcNow).TotalSeconds);
        }

        // Seerr doesn't report speed; the download client's time-left estimate is based on the current rate.
        double? speed = seconds is > 0 && left > 0 ? left / seconds.Value : null;
        var ep = d["episode"];
        var s = SeerrClient.Int(ep?["seasonNumber"]);
        var e = SeerrClient.Int(ep?["episodeNumber"]);

        return new
        {
            title = SeerrClient.Str(d["title"]),
            status = SeerrClient.Str(d["status"]),
            size,
            sizeLeft = left,
            progress = size > 0 ? Math.Clamp(1 - ((double)left / size), 0, 1) : (double?)null,
            speedBps = speed,
            timeLeftSec = seconds,
            eta,
            episode = s.HasValue && e.HasValue ? string.Format(CultureInfo.InvariantCulture, "S{0:00}E{1:00}", s, e) : null,
        };
    }

    /// <summary>
    /// Every season of a series with its state for the current user: available, downloading (with progress, speed and
    /// time left), requested, waiting for approval or missing; whether it can be downloaded, and whether the user may
    /// delete it (only seasons from their own requests).
    /// </summary>
    [HttpGet("Series/{tmdbId:int}/Seasons")]
    [Authorize]
    public Task<IActionResult> Seasons([FromRoute] int tmdbId, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var (jfId, name) = CurrentUser();
            int? seerrUser = jfId.HasValue ? await _seerr.ResolveSeerrUserAsync(jfId.Value, name, ct).ConfigureAwait(false) : null;
            var show = await _seerr.GetAsync(WithLang($"tv/{tmdbId}"), null, ct).ConfigureAwait(false);
            var info = show?["mediaInfo"];

            var seasonStatus = (info?["seasons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .GroupBy(s => SeerrClient.Int(s["seasonNumber"]) ?? -1)
                .ToDictionary(g => g.Key, g => SeerrClient.Int(g.First()["status"]) ?? 1);
            var downloads = (info?["downloadStatus"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var requests = ActiveRequests(info);

            var seasons = new List<object>();
            foreach (var s in (show?["seasons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                         .OrderBy(s => SeerrClient.Int(s["seasonNumber"]) ?? 0))
            {
                var n = SeerrClient.Int(s["seasonNumber"]) ?? 0;
                if (n <= 0)
                {
                    continue;
                }

                var request = requests.FirstOrDefault(r => RequestSeasons(r).Contains(n));
                var requestStatus = SeerrClient.Int(request?["status"]);
                var mine = request is not null && seerrUser.HasValue && SeerrClient.Int(request["requestedBy"]?["id"]) == seerrUser;
                var status = seasonStatus.TryGetValue(n, out var st) ? st : 1;
                var dl = downloads.Where(d => SeerrClient.Int(d["episode"]?["seasonNumber"]) == n).Select(MapDownloadNode).ToList();
                var deleted = _seerr.WasSeasonDeleted(tmdbId, n);

                string state;
                if (deleted)
                {
                    state = "deleted";
                }
                else if (status == 5)
                {
                    state = "available";
                }
                else if (dl.Count > 0)
                {
                    state = "downloading";
                }
                else if (status == 4)
                {
                    state = "partial";
                }
                else if (requestStatus == 1)
                {
                    state = "pending";
                }
                else if (request is not null || status is 2 or 3)
                {
                    state = "requested";
                }
                else
                {
                    state = "missing";
                }

                seasons.Add(new
                {
                    number = n,
                    name = SeerrClient.Str(s["name"]),
                    episodes = SeerrClient.Int(s["episodeCount"]) ?? 0,
                    state,
                    mine,
                    requestedBy = SeerrClient.Str(request?["requestedBy"]?["displayName"]),
                    canDownload = state == "missing" && request is null,
                    canDelete = mine && !deleted && state != "missing",
                    downloads = dl,
                });
            }

            return Json(new
            {
                linked = seerrUser.HasValue,
                storage = StorageInfo(await SafeTarget("sonarr", ct).ConfigureAwait(false), Config.EpisodeSizeGb * 10),
                seasons,
            });
        });
    }

    /// <summary>
    /// Deletes one season, only if it comes from the current user's own request (applies to administrators too).
    /// Waiting for approval: the season is removed from the request (or the request cancelled).
    /// Approved / downloading / downloaded: Sonarr stops monitoring it, cancels its downloads and deletes its files.
    /// </summary>
    [HttpPost("Series/{tmdbId:int}/Seasons/{seasonNumber:int}/Delete")]
    [Authorize]
    public Task<IActionResult> DeleteSeason([FromRoute] int tmdbId, [FromRoute] int seasonNumber, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var (jfId, name) = CurrentUser();
            int? seerrUser = jfId.HasValue ? await _seerr.ResolveSeerrUserAsync(jfId.Value, name, ct).ConfigureAwait(false) : null;
            if (seerrUser is null)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = L("not_linked_short") });
            }

            var show = await _seerr.GetAsync($"tv/{tmdbId}", null, ct).ConfigureAwait(false);
            var info = show?["mediaInfo"];
            var own = ActiveRequests(info).FirstOrDefault(r =>
                SeerrClient.Int(r["requestedBy"]?["id"]) == seerrUser && RequestSeasons(r).Contains(seasonNumber));
            if (own is null)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = L("only_own_seasons", seasonNumber) });
            }

            var requestId = SeerrClient.Int(own["id"]) ?? 0;
            var showName = SeerrClient.Str(show?["name"]) ?? $"TMDB {tmdbId}";

            if (SeerrClient.Int(own["status"]) == 1)
            {
                // Still waiting for approval: nothing was downloaded, just take the season out of the request.
                var remaining = RequestSeasons(own).Where(n => n != seasonNumber).ToList();
                if (remaining.Count == 0)
                {
                    await _seerr.DeleteAsync($"request/{requestId}", seerrUser, ct).ConfigureAwait(false);
                }
                else
                {
                    var edit = new JsonObject
                    {
                        ["mediaType"] = "tv",
                        ["seasons"] = new JsonArray(remaining.Select(n => (JsonNode)n).ToArray()),
                    };
                    await _seerr.PutAsync($"request/{requestId}", edit, seerrUser, ct).ConfigureAwait(false);
                }

                _seerr.ClearCache();
                _logger.LogInformation("Seerr Bridge: {User} cancelled season {Season} of {Show}", name, seasonNumber, showName);
                return Json(new { action = "cancelled", message = L("season_removed", seasonNumber) });
            }

            var sonarrServer = SeerrClient.Int(info?["serviceId"]);
            var seriesId = SeerrClient.Int(info?["externalServiceId"]);
            if (sonarrServer is null || seriesId is null)
            {
                return StatusCode(StatusCodes.Status409Conflict, new { message = L("not_in_sonarr") });
            }

            var result = await _sonarr.DeleteSeasonAsync(sonarrServer.Value, seriesId.Value, seasonNumber, ct).ConfigureAwait(false);
            _seerr.MarkSeasonDeleted(tmdbId, seasonNumber);
            _seerr.ClearCache();

            // Let Jellyfin drop the files from the library, then let Seerr notice the season is gone.
            _libraryManager.QueueLibraryScan();
            _seerr.RunJobLater("availability-sync", TimeSpan.FromMinutes(2));

            _logger.LogInformation("Seerr Bridge: {User} deleted season {Season} of {Show}", name, seasonNumber, showName);
            return Json(new
            {
                action = "deleted",
                filesDeleted = result.FilesDeleted,
                bytesFreed = result.BytesFreed,
                downloadsCancelled = result.DownloadsCancelled,
                message = result.DownloadsCancelled > 0
                    ? L("season_deleted_dl", seasonNumber, result.FilesDeleted, result.BytesFreed / Gb, result.DownloadsCancelled)
                    : L("season_deleted", seasonNumber, result.FilesDeleted, result.BytesFreed / Gb),
            });
        });
    }

    /// <summary>Non-4K requests on a media item that are not declined.</summary>
    private static List<JsonObject> ActiveRequests(JsonNode? mediaInfo) =>
        (mediaInfo?["requests"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(r => !SeerrClient.Bool(r["is4k"]) && SeerrClient.Int(r["status"]) != 3)
            .ToList();

    private static HashSet<int> RequestSeasons(JsonObject request) =>
        (request["seasons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(s => SeerrClient.Int(s["seasonNumber"]) ?? -1)
            .ToHashSet();

    private static object MapDownloadNode(JsonObject d) => MapDownload(d);

    // ---------------------------------------------------------------- helpers

    private async Task<ArrTarget?> SafeTarget(string kind, CancellationToken ct)
    {
        try
        {
            return await _seerr.GetArrTargetAsync(kind, ct).ConfigureAwait(false);
        }
        catch (SeerrException)
        {
            return null;
        }
    }

    private static object? TargetInfo(ArrTarget? t) => t is null
        ? null
        : new
        {
            server = t.ServerName,
            profileId = t.ProfileId,
            profileName = t.ProfileName,
            rootFolder = t.RootFolder,
            freeGb = t.FreeBytes.HasValue ? Math.Round(t.FreeBytes.Value / Gb) : (double?)null,
            profiles = t.Profiles.Select(p => new { id = p.Id, name = p.Name }),
        };

    private static object StorageInfo(ArrTarget? t, double requiredGb)
    {
        if (t is null)
        {
            return new { ok = false, reason = "not-configured" };
        }

        if (!t.FreeBytes.HasValue)
        {
            return new { ok = true, profile = t.ProfileName };
        }

        var freeGb = t.FreeBytes.Value / Gb;
        return new
        {
            ok = freeGb - requiredGb >= Config.ReserveFreeSpaceGb,
            freeGb = Math.Round(freeGb),
            profile = t.ProfileName,
        };
    }

    private async Task<List<MediaCard>> RecommendationsFor(string type, int tmdbId, CancellationToken ct)
    {
        var data = await _seerr.GetAsync($"{type}/{tmdbId}/recommendations?page=1{Lq}", TimeSpan.FromHours(6), ct).ConfigureAwait(false);
        var results = MapResults(data?["results"], type);
        if (results.Count == 0)
        {
            data = await _seerr.GetAsync($"{type}/{tmdbId}/similar?page=1{Lq}", TimeSpan.FromHours(6), ct).ConfigureAwait(false);
            results = MapResults(data?["results"], type);
        }

        return results;
    }

    /// <summary>
    /// Seasons (excluding specials) not yet requested/available, lowest first, and their episode count.
    /// With <paramref name="firstOnly"/>, only the first missing season (season 1 for a new show, the next one otherwise).
    /// </summary>
    private static (List<int> Seasons, int Episodes) MissingSeasons(JsonNode? show, bool firstOnly)
    {
        var taken = new HashSet<int>();
        if (show?["mediaInfo"]?["seasons"] is JsonArray known)
        {
            foreach (var s in known.OfType<JsonObject>())
            {
                var status = SeerrClient.Int(s["status"]) ?? 1;
                if (status is >= 2 and <= 5)
                {
                    taken.Add(SeerrClient.Int(s["seasonNumber"]) ?? -1);
                }
            }
        }

        var seasons = new List<int>();
        var episodes = 0;
        if (show?["seasons"] is JsonArray all)
        {
            foreach (var s in all.OfType<JsonObject>().OrderBy(s => SeerrClient.Int(s["seasonNumber"]) ?? 0))
            {
                var n = SeerrClient.Int(s["seasonNumber"]) ?? 0;
                if (n <= 0 || taken.Contains(n))
                {
                    continue;
                }

                seasons.Add(n);
                episodes += SeerrClient.Int(s["episodeCount"]) ?? 10;
                if (firstOnly)
                {
                    break;
                }
            }
        }

        return (seasons, episodes);
    }

    private static List<MediaCard> MapResults(JsonNode? results, string? forcedType = null)
    {
        var list = new List<MediaCard>();
        if (results is not JsonArray arr)
        {
            return list;
        }

        foreach (var r in arr.OfType<JsonObject>())
        {
            var type = SeerrClient.Str(r["mediaType"]) ?? forcedType;
            if (type is not ("movie" or "tv"))
            {
                continue; // skip people/collections
            }

            var id = SeerrClient.Int(r["id"]);
            if (id is null)
            {
                continue;
            }

            var date = SeerrClient.Str(type == "movie" ? r["releaseDate"] : r["firstAirDate"]);
            var poster = SeerrClient.Str(r["posterPath"]);
            var backdrop = SeerrClient.Str(r["backdropPath"]);
            var info = r["mediaInfo"];

            list.Add(new MediaCard(
                id.Value,
                type,
                SeerrClient.Str(type == "movie" ? r["title"] : r["name"]) ?? "Untitled",
                date is { Length: >= 4 } ? date[..4] : null,
                SeerrClient.Str(r["overview"]),
                poster is null ? null : TmdbImage + "w342" + poster,
                backdrop is null ? null : TmdbImage + "w1280" + backdrop,
                SeerrClient.Dbl(r["voteAverage"]),
                SeerrClient.Int(info?["status"]) ?? 1,
                SeerrClient.Str(info?["jellyfinMediaId"])));
        }

        return list;
    }

    private static string? NormalizeType(string? t) => t?.ToLowerInvariant() switch
    {
        "movie" or "movies" => "movie",
        "tv" or "series" or "show" => "tv",
        _ => null,
    };

    private static IEnumerable<int> ParseIds(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0)
            .Where(i => i > 0);

    private (Guid? Id, string? Username) CurrentUser()
    {
        var claim = User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(claim, out var id))
        {
            return (null, null);
        }

        var user = _userManager.GetUserById(id);
        return (id, user?.Username);
    }

    private ContentResult Json(object value) => new()
    {
        Content = JsonSerializer.Serialize(value, JsonOptions),
        ContentType = "application/json; charset=utf-8",
        StatusCode = 200,
    };

    private async Task<IActionResult> Guard(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (SeerrException ex)
        {
            return StatusCode(ex.StatusCode is >= 400 and < 600 ? ex.StatusCode : 502, new { message = ex.Key is null ? ex.Message : L(ex.Key, ex.Args) });
        }
        catch (OperationCanceledException)
        {
            return StatusCode(499);
        }
    }

    /// <summary>Compact media item sent to the browser.</summary>
    private sealed record MediaCard(
        int Id,
        string MediaType,
        string Title,
        string? Year,
        string? Overview,
        string? Poster,
        string? Backdrop,
        double? Rating,
        int Status,
        string? JellyfinId);
}
