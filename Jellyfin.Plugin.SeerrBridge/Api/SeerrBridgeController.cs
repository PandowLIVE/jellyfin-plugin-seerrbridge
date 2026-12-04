using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    private readonly ILogger<SeerrBridgeController> _logger;

    public SeerrBridgeController(SeerrClient seerr, IUserManager userManager, ILogger<SeerrBridgeController> logger)
    {
        _seerr = seerr;
        _userManager = userManager;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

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
            var data = await _seerr.GetAsync($"search?query={q}&page={Math.Max(1, page)}", TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            return Json(new { results = MapResults(data?["results"]) });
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

            var data = await _seerr.GetAsync($"{path}?page={Math.Max(1, page)}", TimeSpan.FromMinutes(15), ct).ConfigureAwait(false);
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
    public Task<IActionResult> CreateRequest([FromQuery] string mediaType, [FromQuery] int tmdbId, CancellationToken ct = default)
    {
        return Guard(async () =>
        {
            var type = NormalizeType(mediaType);
            if (type is null || tmdbId <= 0)
            {
                return BadRequest(new { message = "Invalid media." });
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
                    message = "Your Jellyfin account is not linked to Seerr. Sign in to Seerr once with your Jellyfin account, or ask an admin to import you."
                });
            }

            // 2. Where will it go, and is there room?
            var target = await _seerr.GetArrTargetAsync(type == "movie" ? "radarr" : "sonarr", ct).ConfigureAwait(false);
            if (target is null)
            {
                return StatusCode(StatusCodes.Status409Conflict, new { message = $"No {(type == "movie" ? "Radarr" : "Sonarr")} server is configured in Seerr." });
            }

            var body = new JsonObject
            {
                ["mediaType"] = type,
                ["mediaId"] = tmdbId,
                ["is4k"] = false,
            };

            double requiredGb;
            string what = "Movie";
            if (type == "tv")
            {
                var show = await _seerr.GetAsync($"tv/{tmdbId}", null, ct).ConfigureAwait(false);
                var (seasons, episodes) = MissingSeasons(show, Config.TvFirstSeasonOnly);
                if (seasons.Count == 0)
                {
                    return StatusCode(StatusCodes.Status409Conflict, new { message = "Every season is already available or requested." });
                }

                body["seasons"] = new JsonArray(seasons.Select(s => (JsonNode)s).ToArray());
                requiredGb = Math.Max(1, episodes) * Config.EpisodeSizeGb;
                what = seasons.Count == 1
                    ? $"Season {seasons[0]}"
                    : $"Seasons {string.Join(", ", seasons)}";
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
                        message = string.Format(CultureInfo.InvariantCulture, "Not enough storage: {0:0} GB free, ~{1:0} GB needed (+{2:0} GB kept in reserve).", freeGb, requiredGb, Config.ReserveFreeSpaceGb)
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
                    ? $"{what} requested in {target.ProfileName ?? "1080p"} — download starting."
                    : $"{what} requested — waiting for approval.",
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
        var data = await _seerr.GetAsync($"{type}/{tmdbId}/recommendations?page=1", TimeSpan.FromHours(6), ct).ConfigureAwait(false);
        var results = MapResults(data?["results"], type);
        if (results.Count == 0)
        {
            data = await _seerr.GetAsync($"{type}/{tmdbId}/similar?page=1", TimeSpan.FromHours(6), ct).ConfigureAwait(false);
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
            return StatusCode(ex.StatusCode is >= 400 and < 600 ? ex.StatusCode : 502, new { message = ex.Message });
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
