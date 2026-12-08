using System;
using System.Collections.Concurrent;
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
    private const double GiB = 1_073_741_824d;
    private static readonly TimeSpan PendingReservationTtl = TimeSpan.FromMinutes(3);
    private static readonly SemaphoreSlim RequestSpaceLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, (DateTime Expires, long Bytes)> PendingSpaceReservations = new();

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
    private readonly ArrClient _arr;
    private readonly ILogger<SeerrBridgeController> _logger;

    public SeerrBridgeController(
        SeerrClient seerr,
        ArrClient arr,
        IUserManager userManager,
        ILibraryManager libraryManager,
        ILogger<SeerrBridgeController> logger)
    {
        _arr = arr;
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

        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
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
                movie = await StorageInfoAsync("radarr", movie, Config.MovieSizeGb, ct).ConfigureAwait(false),
                tv = await StorageInfoAsync("sonarr", tv, Config.EpisodeSizeGb * 10, ct).ConfigureAwait(false),
            });
        });
    }

    /// <summary>Requests a movie, or every missing season of a show, in 1080p.</summary>
    [HttpPost("Request")]
    [Authorize]
    public Task<IActionResult> CreateRequest([FromQuery] string mediaType, [FromQuery] int tmdbId, [FromQuery] int? season = null, [FromQuery] bool confirm = false, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            // Only allow downloads explicitly started by a user action in the UI (no auto-downloads or background triggers).
            var userAction = confirm || string.Equals(Request.Headers["X-SeerrBridge-User-Action"].ToString(), "1", StringComparison.Ordinal);
            if (!userAction)
            {
                return BadRequest(new { message = L("user_action_required") });
            }

            var type = NormalizeType(mediaType);
            if (type is null || tmdbId <= 0)
            {
                return BadRequest(new { message = L("invalid_media") });
            }

            // 1. Who is asking?
            var (jfUserId, username) = CurrentUser();
            if (!jfUserId.HasValue)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = L("user_action_required") });
            }

            var seerrUser = await _seerr.ResolveSeerrUserAsync(jfUserId.Value, username, ct).ConfigureAwait(false);
            if (seerrUser is null && !Config.AllowUnmappedUsers)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    message = L("not_linked")
                });
            }

            // Serialize space check + submission so concurrent/rapid clicks cannot race past the free-space reserve.
            await RequestSpaceLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 2. Where will it go, and is there room?
                var kind = type == "movie" ? "radarr" : "sonarr";
                var target = await _seerr.GetArrTargetAsync(kind, ct, bypassCache: true).ConfigureAwait(false);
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
                int? existingServiceId = null;
                int? existingArrId = null;
                if (type == "tv")
                {
                    var show = await _seerr.GetAsync($"tv/{tmdbId}", null, ct).ConfigureAwait(false);
                    existingServiceId = SeerrClient.Int(show?["mediaInfo"]?["serviceId"]);
                    existingArrId = SeerrClient.Int(show?["mediaInfo"]?["externalServiceId"]);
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

                var effectiveFreeBytes = await GetEffectiveFreeBytesAsync(kind, target, ct).ConfigureAwait(false);
                if (Config.ReserveFreeSpaceGb > 0 && !effectiveFreeBytes.HasValue)
                {
                    return StatusCode(StatusCodes.Status507InsufficientStorage, new { message = L("space_unknown") });
                }

                if (effectiveFreeBytes.HasValue)
                {
                    var freeGb = effectiveFreeBytes.Value / GiB;
                    if (freeGb - requiredGb < Config.ReserveFreeSpaceGb)
                    {
                        return StatusCode(StatusCodes.Status507InsufficientStorage, new
                        {
                            message = L("no_space", freeGb, requiredGb, Config.ReserveFreeSpaceGb)
                        });
                    }
                }

                // 3. Which quality profile: the 1080p one, or its copy that requires the download language.
                var profileId = target.ProfileId;
                var profileName = target.ProfileName;
                int? languageProfileId = null;
                var language = Config.DownloadLanguage?.Trim();
                if (Config.SendProfileOverride && !string.IsNullOrEmpty(language) && target.ProfileId > 0)
                {
                    var lp = await _arr.EnsureLanguageProfileAsync(
                        kind,
                        target.ServerId,
                        target.ProfileId,
                        language,
                        Config.ConfigureIndexerMultiLanguages,
                        ct).ConfigureAwait(false);
                    profileId = lp.ProfileId;
                    profileName = lp.ProfileName;
                    languageProfileId = lp.LanguageProfileId;

                    // If the series is already in Sonarr (e.g. requesting season 2), update its profile before Seerr triggers a search.
                    if (existingServiceId is >= 0 && existingArrId is > 0)
                    {
                        try
                        {
                            if (await _arr.EnsureMediaProfileAsync(kind, existingServiceId.Value, existingArrId.Value, profileId, languageProfileId, ct).ConfigureAwait(false))
                            {
                                await _arr.TriggerSearchAsync(kind, existingServiceId.Value, existingArrId.Value, season, ct).ConfigureAwait(false);
                            }
                        }
                        catch (SeerrException ex)
                        {
                            _logger.LogWarning("Seerr Bridge: couldn't sync {Kind} profile on existing item {ArrId}: {Message}", kind, existingArrId, ex.Message);
                        }
                    }
                }

                // 4. Request it, attributed to the user's Seerr account (quotas, approvals and notifications apply).
                var created = await SubmitRequestAsync(body, type, seerrUser, target, profileId, languageProfileId, ct).ConfigureAwait(false);
                PendingSpaceReservations[$"{kind}:{tmdbId}:{season ?? 0}"] = (DateTime.UtcNow + PendingReservationTtl, (long)(requiredGb * GiB));
                _seerr.ClearCache();

                var requestStatus = SeerrClient.Int(created?["status"]) ?? 1; // 1 pending approval, 2 approved
                if (requestStatus == 2 && Config.SendProfileOverride && !string.IsNullOrEmpty(language))
                {
                    var createdServiceId = SeerrClient.Int(created?["media"]?["serviceId"]) ?? target.ServerId;
                    var createdArrId = SeerrClient.Int(created?["media"]?["externalServiceId"]);
                    if (createdArrId is > 0 && (createdArrId != existingArrId || createdServiceId != existingServiceId))
                    {
                        try
                        {
                            if (await _arr.EnsureMediaProfileAsync(kind, createdServiceId, createdArrId.Value, profileId, languageProfileId, ct).ConfigureAwait(false))
                            {
                                await _arr.TriggerSearchAsync(kind, createdServiceId, createdArrId.Value, season, ct).ConfigureAwait(false);
                            }
                        }
                        catch (SeerrException ex)
                        {
                            _logger.LogDebug("Seerr Bridge: couldn't verify {Kind} profile on item {ArrId}: {Message}", kind, createdArrId, ex.Message);
                        }
                    }
                }

                var mediaStatus = SeerrClient.Int(created?["media"]?["status"]) ?? (requestStatus == 2 ? 3 : 2);
                _logger.LogInformation("Seerr Bridge: {User} requested {Type} {TmdbId} ({Profile})", username, type, tmdbId, profileName);

                return Json(new
                {
                    requestStatus,
                    mediaStatus,
                    profile = profileName,
                    message = requestStatus == 2
                        ? L("requested_approved", what, profileName ?? "1080p")
                        : L("requested_pending", what),
                });
            }
            finally
            {
                RequestSpaceLock.Release();
            }
        });
    }

    /// <summary>
    /// Creates the Seerr request so that the chosen server / quality profile / root folder are really used.
    /// Seerr only honours them from someone with the Advanced Requests (or Manage Requests) permission, so:
    /// users who have it request as themselves; users Seerr would auto-approve anyway are requested on behalf of
    /// (as the API key owner, with userId = the user: same outcome, and their quota still applies); everyone else
    /// requests as themselves (it stays pending, as Seerr's rules say) and the API key owner then sets the profile on
    /// that pending request, so it is used once an admin approves it.
    /// </summary>
    private async Task<JsonNode?> SubmitRequestAsync(JsonObject body, string type, int? seerrUser, ArrTarget target, int profileId, int? languageProfileId, CancellationToken ct)
    {
        if (!Config.SendProfileOverride)
        {
            return await _seerr.PostAsync("request", body, seerrUser, ct).ConfigureAwait(false);
        }

        var overrides = new JsonObject { ["serverId"] = target.ServerId, ["profileId"] = profileId };
        if (!string.IsNullOrEmpty(target.RootFolder))
        {
            overrides["rootFolder"] = target.RootFolder;
        }

        if (type == "tv" && languageProfileId is > 0)
        {
            overrides["languageProfileId"] = languageProfileId.Value;
        }

        void ApplyOverrides(JsonObject o)
        {
            foreach (var (k, v) in overrides)
            {
                o[k] = v?.DeepClone();
            }
        }

        if (seerrUser is null)
        {
            // Unlinked user allowed by the settings: the request is the API key owner's.
            ApplyOverrides(body);
            return await _seerr.PostAsync("request", body, null, ct).ConfigureAwait(false);
        }

        // Seerr permission bits: ADMIN 2, MANAGE_REQUESTS 16, AUTO_APPROVE 128 / _MOVIE 256 / _TV 512, REQUEST_ADVANCED 8192.
        var perms = await _seerr.GetUserPermissionsAsync(seerrUser.Value, ct).ConfigureAwait(false) ?? 0;
        bool Has(long bits) => (perms & 2) != 0 || (perms & bits) != 0;

        if (Has(16 | 8192))
        {
            ApplyOverrides(body);
            return await _seerr.PostAsync("request", body, seerrUser, ct).ConfigureAwait(false);
        }

        if (Has(128 | (type == "movie" ? 256 : 512)))
        {
            ApplyOverrides(body);
            body["userId"] = seerrUser.Value;
            return await _seerr.PostAsync("request", body, null, ct).ConfigureAwait(false);
        }

        var created = await _seerr.PostAsync("request", body, seerrUser, ct).ConfigureAwait(false);
        var requestId = SeerrClient.Int(created?["id"]);
        if (requestId is not null && (SeerrClient.Int(created?["status"]) ?? 1) == 1)
        {
            var update = new JsonObject { ["mediaType"] = type };
            if (body["seasons"] is JsonArray seasons)
            {
                update["seasons"] = seasons.DeepClone();
            }

            ApplyOverrides(update);
            try
            {
                await _seerr.PutAsync($"request/{requestId}", update, null, ct).ConfigureAwait(false);
            }
            catch (SeerrException ex)
            {
                _logger.LogWarning("Seerr Bridge: couldn't set the quality profile on pending request {Id}: {Message}", requestId, ex.Message);
            }
        }

        return created;
    }

    /// <summary>Admin: checks the connection and lists quality profiles for the settings page.</summary>
    [HttpGet("Admin/Test")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<IActionResult> Test(CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            _seerr.ClearCache();
            _arr.ClearLanguageProfiles();
            var status = await _seerr.GetAsync("status", null, ct).ConfigureAwait(false);
            var radarr = await SafeTarget("radarr", ct).ConfigureAwait(false);
            var sonarr = await SafeTarget("sonarr", ct).ConfigureAwait(false);
            var radarrLanguage = await LanguageCheck("radarr", radarr, ct).ConfigureAwait(false);
            var sonarrLanguage = await LanguageCheck("sonarr", sonarr, ct).ConfigureAwait(false);

            var (jfId, name) = CurrentUser();
            int? me = jfId.HasValue ? await _seerr.ResolveSeerrUserAsync(jfId.Value, name, ct).ConfigureAwait(false) : null;

            var radarrDisk = radarr is not null ? await DiskDetailsAsync("radarr", radarr, ct).ConfigureAwait(false) : null;
            var sonarrDisk = sonarr is not null ? await DiskDetailsAsync("sonarr", sonarr, ct).ConfigureAwait(false) : null;
            var radarrDiagnostics = radarr is not null ? await _arr.GetDiagnosticsAsync("radarr", radarr.ServerId, ct).ConfigureAwait(false) : null;
            var sonarrDiagnostics = sonarr is not null ? await _arr.GetDiagnosticsAsync("sonarr", sonarr.ServerId, ct).ConfigureAwait(false) : null;

            return Json(new
            {
                ok = true,
                version = SeerrClient.Str(status?["version"]),
                linkedUsers = _seerr.MappedUserCount,
                adminLinked = me.HasValue,
                radarr = TargetInfo(radarr),
                sonarr = TargetInfo(sonarr),
                language = string.IsNullOrWhiteSpace(Config.DownloadLanguage) ? null : Config.DownloadLanguage.Trim(),
                radarrLanguage,
                sonarrLanguage,
                radarrDisk,
                sonarrDisk,
                radarrDiagnostics,
                sonarrDiagnostics,
            });
        });
    }

    private async Task<object?> DiskDetailsAsync(string kind, ArrTarget target, CancellationToken ct)
    {
        var disk = await _arr.GetDiskStatusAsync(kind, target.ServerId, target.RootFolder, ct).ConfigureAwait(false);
        var effective = await GetEffectiveFreeBytesAsync(kind, target, ct).ConfigureAwait(false);
        return new
        {
            rawFreeGb = disk?.FreeBytes is { } raw ? Math.Round(raw / GiB, 2) : (double?)null,
            queuedGb = disk is not null ? Math.Round(disk.QueuedBytes / GiB, 2) : (double?)null,
            effectiveFreeGb = effective is { } eff ? Math.Round(eff / GiB, 2) : (double?)null,
            queueRecords = disk?.QueueRecordCount ?? 0,
            distinctDownloads = disk?.DistinctDownloads ?? 0,
        };
    }

    /// <summary>Settings page: prepares the download language profile now, so problems show up there and not on a request.</summary>
    private async Task<object?> LanguageCheck(string kind, ArrTarget? target, CancellationToken ct)
    {
        var language = Config.DownloadLanguage?.Trim();
        if (string.IsNullOrEmpty(language) || target is null || target.ProfileId <= 0)
        {
            return null;
        }

        if (!Config.SendProfileOverride)
        {
            return new { ok = false, error = (string?)null, profile = (string?)null, disabled = true };
        }

        try
        {
            var lp = await _arr.EnsureLanguageProfileAsync(
                kind,
                target.ServerId,
                target.ProfileId,
                language,
                Config.ConfigureIndexerMultiLanguages,
                ct).ConfigureAwait(false);
            return new
            {
                ok = true,
                error = (string?)null,
                profile = lp.ProfileName,
                disabled = false,
                indexersReady = lp.IndexersReady,
                indexersTotal = lp.IndexersTotal,
            };
        }
        catch (SeerrException ex)
        {
            return new
            {
                ok = false,
                error = ex.Key is null ? ex.Message : L(ex.Key, ex.Args),
                profile = (string?)null,
                disabled = false,
                indexersReady = 0,
                indexersTotal = 0,
            };
        }
    }

    /// <summary>Active download progress keyed by "{mediaType}:{tmdbId}" (lightweight, cached 10 s).</summary>
    [HttpGet("Downloads")]
    [Authorize]
    public Task<IActionResult> ActiveDownloads(CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var data = await _seerr.GetAsync("request?take=50&filter=approved&sort=added&sortDirection=desc", TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var results = (data?["results"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();
            var map = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var r in results)
            {
                var media = r["media"];
                var type = SeerrClient.Str(media?["mediaType"]) ?? SeerrClient.Str(r["type"]);
                var tmdbId = SeerrClient.Int(media?["tmdbId"]) ?? 0;
                if (string.IsNullOrEmpty(type) || tmdbId <= 0)
                {
                    continue;
                }

                var dls = (media?["downloadStatus"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
                if (dls.Count == 0)
                {
                    continue;
                }

                var mapped = dls.Select(MapDownload).ToList();
                var key = $"{type}:{tmdbId}";
                if (!map.ContainsKey(key))
                {
                    map[key] = mapped;
                }
            }

            return Json(new { items = map });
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
                movie = await StorageInfoAsync("radarr", await SafeTarget("radarr", ct).ConfigureAwait(false), Config.MovieSizeGb, ct).ConfigureAwait(false),
                tv = await StorageInfoAsync("sonarr", await SafeTarget("sonarr", ct).ConfigureAwait(false), Config.EpisodeSizeGb * 10, ct).ConfigureAwait(false),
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

    /// <summary>
    /// Deletes one of the current user's own requests, whatever its state:
    /// pending / declined: the request is cancelled;
    /// movie: removed from Radarr with its files and downloads, and reset in Seerr so it can be requested again
    /// (refused if someone else requested it too);
    /// series: the seasons of this request are deleted (files, downloads, monitoring), then the request is removed.
    /// Seasons that came from elsewhere or from other people's requests are never touched.
    /// </summary>
    [HttpPost("Requests/{requestId:int}/Delete")]
    [Authorize]
    public Task<IActionResult> DeleteRequest([FromRoute] int requestId, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var (jfId, name) = CurrentUser();
            int? seerrUser = jfId.HasValue ? await _seerr.ResolveSeerrUserAsync(jfId.Value, name, ct).ConfigureAwait(false) : null;
            if (seerrUser is null)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = L("not_linked_short") });
            }

            JsonNode? request;
            try
            {
                request = await _seerr.GetAsync($"request/{requestId}", null, ct).ConfigureAwait(false);
            }
            catch (SeerrException ex) when (ex.StatusCode == 404)
            {
                return NotFound(new { message = L("request_not_found") });
            }

            if (request is null)
            {
                return NotFound(new { message = L("request_not_found") });
            }

            if (SeerrClient.Int(request["requestedBy"]?["id"]) != seerrUser)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = L("not_own_request") });
            }

            var media = request["media"];
            var type = NormalizeType(SeerrClient.Str(media?["mediaType"]) ?? SeerrClient.Str(request["type"])) ?? "movie";
            var tmdbId = SeerrClient.Int(media?["tmdbId"]) ?? 0;
            var mediaId = SeerrClient.Int(media?["id"]);
            var status = SeerrClient.Int(request["status"]) ?? 1;

            // Fresh details: title, every request on this title, and where it lives in Radarr/Sonarr.
            var details = tmdbId > 0 ? await _seerr.GetAsync(WithLang($"{type}/{tmdbId}"), null, ct).ConfigureAwait(false) : null;
            var title = SeerrClient.Str(type == "movie" ? details?["title"] : details?["name"]) ?? $"TMDB {tmdbId}";
            var info = details?["mediaInfo"] ?? media;
            var serviceId = SeerrClient.Int(info?["serviceId"]) ?? SeerrClient.Int(media?["serviceId"]);
            var arrId = SeerrClient.Int(info?["externalServiceId"]) ?? SeerrClient.Int(media?["externalServiceId"]);

            if (status is 1 or 3)
            {
                // Pending or declined: nothing was downloaded for it.
                await _seerr.DeleteAsync($"request/{requestId}", null, ct).ConfigureAwait(false);
                _seerr.ClearCache();
                _logger.LogInformation("Seerr Bridge: {User} cancelled request {RequestId}", name, requestId);
                return Json(new { action = "cancelled", message = L("request_cancelled", title) });
            }

            long bytes = 0;
            var cancelled = 0;
            var touchedArr = false;

            if (type == "movie")
            {
                var others = ActiveRequests(info).Any(r => SeerrClient.Int(r["requestedBy"]?["id"]) != seerrUser);
                if (others)
                {
                    return StatusCode(StatusCodes.Status409Conflict, new { message = L("shared_movie", title) });
                }

                if (serviceId is >= 0 && arrId is > 0)
                {
                    var res = await _arr.DeleteMediaAsync("radarr", serviceId.Value, arrId.Value, ct).ConfigureAwait(false);
                    bytes = res.BytesFreed;
                    cancelled = res.DownloadsCancelled;
                    touchedArr = res.WasInArr;
                }

                // Removes the title and its requests from Seerr, so it shows as not requested and can be requested again.
                if (mediaId is not null)
                {
                    await _seerr.DeleteAsync($"media/{mediaId}", null, ct).ConfigureAwait(false);
                }
                else
                {
                    await _seerr.DeleteAsync($"request/{requestId}", null, ct).ConfigureAwait(false);
                }
            }
            else
            {
                var seasons = RequestSeasons(request.AsObject()).OrderBy(n => n).ToList();
                if (serviceId is >= 0 && arrId is > 0)
                {
                    foreach (var n in seasons)
                    {
                        var res = await _arr.DeleteSeasonAsync(serviceId.Value, arrId.Value, n, ct).ConfigureAwait(false);
                        bytes += res.BytesFreed;
                        cancelled += res.DownloadsCancelled;
                        _seerr.MarkSeasonDeleted(tmdbId, n);
                    }

                    touchedArr = true;
                }

                await _seerr.DeleteAsync($"request/{requestId}", null, ct).ConfigureAwait(false);
                _seerr.RunJobLater("availability-sync", TimeSpan.FromMinutes(2));
            }

            _seerr.ClearCache();
            _libraryManager.QueueLibraryScan();
            _logger.LogInformation("Seerr Bridge: {User} deleted request {RequestId} ({Type} {TmdbId}): {Bytes} bytes, {Queue} downloads cancelled", name, requestId, type, tmdbId, bytes, cancelled);

            return Json(new
            {
                action = "deleted",
                bytesFreed = bytes,
                downloadsCancelled = cancelled,
                message = !touchedArr
                    ? L("media_removed", title)
                    : cancelled > 0 ? L("media_deleted_dl", title, bytes / Gb, cancelled) : L("media_deleted", title, bytes / Gb),
            });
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
            canDelete = status != 1 && seerrUser.HasValue && ownerId == seerrUser,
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

            var sonarrTarget = await SafeTarget("sonarr", ct).ConfigureAwait(false);
            var sonarrFreeBytes = sonarrTarget is not null ? await GetEffectiveFreeBytesAsync("sonarr", sonarrTarget, ct).ConfigureAwait(false) : null;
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
                var epCount = SeerrClient.Int(s["episodeCount"]) ?? 0;
                var seasonRequiredGb = Math.Max(1, epCount > 0 ? epCount : 10) * Config.EpisodeSizeGb;
                var hasSpace = sonarrTarget is not null && (sonarrFreeBytes.HasValue
                    ? (sonarrFreeBytes.Value / GiB) - seasonRequiredGb >= Config.ReserveFreeSpaceGb
                    : Config.ReserveFreeSpaceGb <= 0);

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
                    episodes = epCount,
                    state,
                    mine,
                    requestedBy = SeerrClient.Str(request?["requestedBy"]?["displayName"]),
                    canDownload = state == "missing" && request is null,
                    hasSpace,
                    canDelete = mine && !deleted && state != "missing",
                    downloads = dl,
                });
            }

            return Json(new
            {
                linked = seerrUser.HasValue,
                storage = BuildStorageInfo(sonarrTarget, sonarrFreeBytes, Config.EpisodeSizeGb * 10),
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

            var result = await _arr.DeleteSeasonAsync(sonarrServer.Value, seriesId.Value, seasonNumber, ct).ConfigureAwait(false);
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

    private async Task<long?> GetEffectiveFreeBytesAsync(string kind, ArrTarget target, CancellationToken ct)
    {
        var disk = await _arr.GetDiskStatusAsync(kind, target.ServerId, target.RootFolder, ct).ConfigureAwait(false);
        var rawFree = disk?.FreeBytes ?? target.FreeBytes;
        if (!rawFree.HasValue)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        long reserved = 0;
        var prefix = kind + ":";
        foreach (var (k, v) in PendingSpaceReservations)
        {
            if (v.Expires <= now)
            {
                PendingSpaceReservations.TryRemove(k, out _);
            }
            else if (k.StartsWith(prefix, StringComparison.Ordinal))
            {
                reserved += v.Bytes;
            }
        }

        var pendingBytes = Math.Max(disk?.QueuedBytes ?? 0, reserved);
        return Math.Max(0, rawFree.Value - pendingBytes);
    }

    private async Task<object> StorageInfoAsync(string kind, ArrTarget? t, double requiredGb, CancellationToken ct)
    {
        if (t is null)
        {
            return new { ok = false, reason = "not-configured" };
        }

        var effectiveFree = await GetEffectiveFreeBytesAsync(kind, t, ct).ConfigureAwait(false);
        return BuildStorageInfo(t, effectiveFree, requiredGb);
    }

    private static object BuildStorageInfo(ArrTarget? t, long? effectiveFreeBytes, double requiredGb)
    {
        if (t is null)
        {
            return new { ok = false, reason = "not-configured" };
        }

        var profile = t.ProfileName;
        var lang = Config.DownloadLanguage?.Trim();
        if (Config.SendProfileOverride && !string.IsNullOrEmpty(lang) && !string.IsNullOrEmpty(profile)
            && !profile.EndsWith($" · {lang}", StringComparison.OrdinalIgnoreCase))
        {
            profile = $"{profile} · {lang}";
        }

        if (!effectiveFreeBytes.HasValue)
        {
            // Fail closed when a reserve is configured and free space cannot be determined.
            if (Config.ReserveFreeSpaceGb > 0)
            {
                return new { ok = false, reason = "space-unknown", profile };
            }

            return new { ok = true, profile };
        }

        var freeGb = effectiveFreeBytes.Value / GiB;
        return new
        {
            ok = freeGb - requiredGb >= Config.ReserveFreeSpaceGb,
            freeGb = Math.Round(freeGb),
            profile,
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
        if (!Guid.TryParse(claim, out var id) || id == Guid.Empty)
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
