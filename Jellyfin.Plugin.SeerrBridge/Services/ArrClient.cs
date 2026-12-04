using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrBridge.Services;

/// <summary>Outcome of deleting one season.</summary>
public sealed record SeasonDeleteResult(int FilesDeleted, long BytesFreed, int DownloadsCancelled);

/// <summary>Outcome of deleting a whole movie or series.</summary>
public sealed record MediaDeleteResult(bool WasInArr, long BytesFreed, int DownloadsCancelled);

/// <summary>A quality profile that only accepts releases in one language (see <see cref="ArrClient.EnsureLanguageProfileAsync"/>).</summary>
public sealed record LanguageProfile(int ProfileId, string ProfileName, string Language, bool Created);

/// <summary>
/// Minimal Radarr / Sonarr v3 API client. Connection details (host, port, API key) come from the servers configured in
/// Seerr (settings/radarr, settings/sonarr), so nothing extra needs to be set up in the plugin.
/// <c>kind</c> is "radarr" or "sonarr" everywhere.
/// </summary>
public sealed class ArrClient
{
    /// <summary>Score given to the language custom format in the language profile; also its minimum score.</summary>
    private const int LanguageScore = 1000;

    private static readonly TimeSpan LanguageProfileTtl = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SeerrClient _seerr;
    private readonly ILogger<ArrClient> _logger;
    private readonly ConcurrentDictionary<string, (DateTime Expires, LanguageProfile Profile)> _languageProfiles = new();
    private readonly SemaphoreSlim _languageLock = new(1, 1);

    public ArrClient(IHttpClientFactory httpClientFactory, SeerrClient seerr, ILogger<ArrClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _seerr = seerr;
        _logger = logger;
    }

    // ------------------------------------------------------------------ language profiles

    /// <summary>
    /// Returns a quality profile identical to <paramref name="baseProfileId"/> but that only grabs releases in
    /// <paramref name="language"/> (an Arr language name such as "French", or "Original"). It is created on first use:
    /// a custom format "Seerr Bridge · {language}" (language condition, required) and a copy of the base profile named
    /// "{base} · {language}" that scores it +1000 and requires that score. Existing profiles are never modified.
    /// </summary>
    public async Task<LanguageProfile> EnsureLanguageProfileAsync(string kind, int serverId, int baseProfileId, string language, CancellationToken ct)
    {
        var cacheKey = $"{kind}:{serverId}:{baseProfileId}:{language.ToLowerInvariant()}";
        if (_languageProfiles.TryGetValue(cacheKey, out var hit) && hit.Expires > DateTime.UtcNow)
        {
            return hit.Profile;
        }

        await _languageLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_languageProfiles.TryGetValue(cacheKey, out hit) && hit.Expires > DateTime.UtcNow)
            {
                return hit.Profile;
            }

            var conn = await GetConnectionAsync(kind, serverId, ct).ConfigureAwait(false);
            var arrName = kind == "radarr" ? "Radarr" : "Sonarr";

            // 1. The language, as this Radarr/Sonarr names it.
            var languages = (await SendAsync(kind, conn, HttpMethod.Get, "language", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
                .OfType<JsonObject>().ToList();
            var lang = languages.FirstOrDefault(l => string.Equals(SeerrClient.Str(l["name"]), language, StringComparison.OrdinalIgnoreCase))
                ?? throw SeerrException.Keyed(409, "language_unknown", arrName, language);
            var langId = SeerrClient.Int(lang["id"]) ?? 0;
            var langName = SeerrClient.Str(lang["name"]) ?? language;

            // 2. Custom format matching releases in that language.
            var formatName = $"Seerr Bridge · {langName}";
            var formats = await SendAsync(kind, conn, HttpMethod.Get, "customformat", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
            var format = formats.OfType<JsonObject>().FirstOrDefault(f => SeerrClient.Str(f["name"]) == formatName);
            if (format is null)
            {
                var spec = new JsonObject
                {
                    ["name"] = langName,
                    ["implementation"] = "LanguageSpecification",
                    ["negate"] = false,
                    ["required"] = true,
                    ["fields"] = new JsonArray(new JsonObject { ["name"] = "value", ["value"] = langId }),
                };
                format = await SendAsync(kind, conn, HttpMethod.Post, "customformat", new JsonObject
                {
                    ["name"] = formatName,
                    ["includeCustomFormatWhenRenaming"] = false,
                    ["specifications"] = new JsonArray(spec),
                }, ct).ConfigureAwait(false) as JsonObject ?? throw SeerrException.Keyed(502, "language_failed", arrName);
                _logger.LogInformation("Seerr Bridge: created custom format \"{Format}\" in {Arr}", formatName, arrName);
            }

            var formatId = SeerrClient.Int(format["id"]) ?? throw SeerrException.Keyed(502, "language_failed", arrName);

            // 3. A copy of the base profile that requires the custom format.
            var profiles = (await SendAsync(kind, conn, HttpMethod.Get, "qualityprofile", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
                .OfType<JsonObject>().ToList();
            var baseProfile = profiles.FirstOrDefault(p => SeerrClient.Int(p["id"]) == baseProfileId)
                ?? throw SeerrException.Keyed(409, "language_failed", arrName);
            var baseName = SeerrClient.Str(baseProfile["name"]) ?? "Profile";
            var copyName = $"{baseName} · {langName}";
            var copy = profiles.FirstOrDefault(p => SeerrClient.Str(p["name"]) == copyName);
            var created = copy is null;

            // Start from the base profile every time, so changes made to it later are carried over to the copy.
            var desired = JsonNode.Parse(baseProfile.ToJsonString())!.AsObject();
            desired["name"] = copyName;
            if (copy is not null)
            {
                desired["id"] = SeerrClient.Int(copy["id"]);
            }
            else
            {
                desired.Remove("id");
            }

            var items = desired["formatItems"] as JsonArray ?? new JsonArray();
            desired["formatItems"] = items;
            var item = items.OfType<JsonObject>().FirstOrDefault(i => SeerrClient.Int(i["format"]) == formatId);
            if (item is null)
            {
                item = new JsonObject { ["format"] = formatId, ["name"] = formatName };
                items.Add(item);
            }

            item["score"] = LanguageScore;
            var baseMin = SeerrClient.Int(baseProfile["minFormatScore"]) ?? 0;
            desired["minFormatScore"] = baseMin + LanguageScore;
            desired["cutoffFormatScore"] = Math.Max(SeerrClient.Int(baseProfile["cutoffFormatScore"]) ?? 0, baseMin + LanguageScore);
            if (desired.ContainsKey("language"))
            {
                // Radarr: the profile's own language must not reject the releases the custom format asks for.
                var any = languages.FirstOrDefault(l => SeerrClient.Int(l["id"]) == -1);
                desired["language"] = new JsonObject { ["id"] = -1, ["name"] = SeerrClient.Str(any?["name"]) ?? "Any" };
            }

            JsonNode? saved;
            if (copy is null)
            {
                saved = await SendAsync(kind, conn, HttpMethod.Post, "qualityprofile", desired, ct).ConfigureAwait(false);
                _logger.LogInformation("Seerr Bridge: created quality profile \"{Profile}\" in {Arr}", copyName, arrName);
            }
            else
            {
                saved = await SendAsync(kind, conn, HttpMethod.Put, $"qualityprofile/{SeerrClient.Int(copy["id"])}", desired, ct).ConfigureAwait(false);
            }

            var id = SeerrClient.Int(saved?["id"]) ?? SeerrClient.Int(copy?["id"]) ?? throw SeerrException.Keyed(502, "language_failed", arrName);
            var result = new LanguageProfile(id, copyName, langName, created);
            _languageProfiles[cacheKey] = (DateTime.UtcNow + LanguageProfileTtl, result);
            return result;
        }
        finally
        {
            _languageLock.Release();
        }
    }

    /// <summary>Forgets the language profiles resolved so far (after the settings change).</summary>
    public void ClearLanguageProfiles() => _languageProfiles.Clear();

    // ------------------------------------------------------------------ deletion

    /// <summary>
    /// Removes a whole movie (Radarr) or series (Sonarr): cancels its downloads in the queue, then deletes it with its
    /// files. <paramref name="arrId"/> is Radarr's movie id / Sonarr's series id (Seerr's externalServiceId).
    /// </summary>
    public async Task<MediaDeleteResult> DeleteMediaAsync(string kind, int serverId, int arrId, CancellationToken ct)
    {
        var conn = await GetConnectionAsync(kind, serverId, ct).ConfigureAwait(false);
        var resource = kind == "radarr" ? "movie" : "series";

        JsonObject? media;
        try
        {
            media = await SendAsync(kind, conn, HttpMethod.Get, $"{resource}/{arrId}", null, ct).ConfigureAwait(false) as JsonObject;
        }
        catch (SeerrException ex) when (ex.StatusCode == 404)
        {
            return new MediaDeleteResult(false, 0, 0);
        }

        var bytes = SeerrClient.Long(media?["sizeOnDisk"]) ?? SeerrClient.Long(media?["statistics"]?["sizeOnDisk"]) ?? 0;

        var cancelled = 0;
        var idParam = kind == "radarr" ? "movieId" : "seriesId";
        var queue = await SendAsync(kind, conn, HttpMethod.Get, $"queue/details?{idParam}={arrId}", null, ct).ConfigureAwait(false) as JsonArray;
        foreach (var q in (queue ?? new JsonArray()).OfType<JsonObject>())
        {
            if (SeerrClient.Int(q["id"]) is { } qid)
            {
                await SendAsync(kind, conn, HttpMethod.Delete, $"queue/{qid}?removeFromClient=true&blocklist=false", null, ct).ConfigureAwait(false);
                cancelled++;
            }
        }

        var query = kind == "radarr" ? "deleteFiles=true&addImportExclusion=false" : "deleteFiles=true&addImportListExclusion=false";
        await SendAsync(kind, conn, HttpMethod.Delete, $"{resource}/{arrId}?{query}", null, ct).ConfigureAwait(false);
        _logger.LogInformation("Seerr Bridge: deleted {Resource} {Id} from {Kind} ({Bytes} bytes, {Queue} downloads cancelled)", resource, arrId, kind, bytes, cancelled);
        return new MediaDeleteResult(true, bytes, cancelled);
    }

    /// <summary>
    /// Stops monitoring the season (so Sonarr doesn't download it again), removes its queued downloads from the
    /// download client, and deletes its episode files.
    /// </summary>
    public async Task<SeasonDeleteResult> DeleteSeasonAsync(int sonarrServerId, int seriesId, int seasonNumber, CancellationToken ct)
    {
        const string Kind = "sonarr";
        var conn = await GetConnectionAsync(Kind, sonarrServerId, ct).ConfigureAwait(false);

        // 1. Unmonitor the season.
        if (await SendAsync(Kind, conn, HttpMethod.Get, $"series/{seriesId}", null, ct).ConfigureAwait(false) is JsonObject series)
        {
            var changed = false;
            foreach (var s in (series["seasons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (SeerrClient.Int(s["seasonNumber"]) == seasonNumber && SeerrClient.Bool(s["monitored"]))
                {
                    s["monitored"] = false;
                    changed = true;
                }
            }

            if (changed)
            {
                await SendAsync(Kind, conn, HttpMethod.Put, $"series/{seriesId}", series, ct).ConfigureAwait(false);
            }
        }

        // 2. Cancel downloads of that season still in the queue.
        var cancelled = 0;
        var queue = await SendAsync(Kind, conn, HttpMethod.Get, $"queue/details?seriesId={seriesId}&includeEpisode=true", null, ct).ConfigureAwait(false) as JsonArray;
        foreach (var q in (queue ?? new JsonArray()).OfType<JsonObject>())
        {
            var season = SeerrClient.Int(q["seasonNumber"]) ?? SeerrClient.Int(q["episode"]?["seasonNumber"]);
            var id = SeerrClient.Int(q["id"]);
            if (season == seasonNumber && id.HasValue)
            {
                await SendAsync(Kind, conn, HttpMethod.Delete, $"queue/{id}?removeFromClient=true&blocklist=false", null, ct).ConfigureAwait(false);
                cancelled++;
            }
        }

        // 3. Delete the episode files.
        var files = (await SendAsync(Kind, conn, HttpMethod.Get, $"episodefile?seriesId={seriesId}", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Where(f => SeerrClient.Int(f["seasonNumber"]) == seasonNumber)
            .ToList();
        var ids = files.Select(f => SeerrClient.Int(f["id"])).Where(i => i.HasValue).Select(i => i!.Value).ToList();
        var bytes = files.Sum(f => SeerrClient.Long(f["size"]) ?? 0);

        if (ids.Count > 0)
        {
            try
            {
                var body = new JsonObject { ["episodeFileIds"] = new JsonArray(ids.Select(i => (JsonNode)i).ToArray()) };
                await SendAsync(Kind, conn, HttpMethod.Delete, "episodefile/bulk", body, ct).ConfigureAwait(false);
            }
            catch (SeerrException ex) when (ex.StatusCode is 404 or 405)
            {
                // Older Sonarr without the bulk endpoint.
                foreach (var id in ids)
                {
                    await SendAsync(Kind, conn, HttpMethod.Delete, $"episodefile/{id}", null, ct).ConfigureAwait(false);
                }
            }
        }

        _logger.LogInformation(
            "Seerr Bridge: deleted season {Season} of Sonarr series {Series}: {Files} files ({Bytes} bytes), {Queue} downloads cancelled",
            seasonNumber,
            seriesId,
            ids.Count,
            bytes,
            cancelled);
        return new SeasonDeleteResult(ids.Count, bytes, cancelled);
    }

    // ------------------------------------------------------------------ plumbing

    private async Task<(string Url, string ApiKey)> GetConnectionAsync(string kind, int serverId, CancellationToken ct)
    {
        var servers = await _seerr.GetAsync($"settings/{kind}", TimeSpan.FromMinutes(5), ct).ConfigureAwait(false) as JsonArray;
        var server = (servers ?? new JsonArray()).OfType<JsonObject>().FirstOrDefault(s => SeerrClient.Int(s["id"]) == serverId)
            ?? throw SeerrException.Keyed(409, "arr_gone", kind == "radarr" ? "Radarr" : "Sonarr");

        var host = SeerrClient.Str(server["hostname"]) ?? "localhost";
        var port = SeerrClient.Int(server["port"]) ?? (kind == "radarr" ? 7878 : 8989);
        var ssl = SeerrClient.Bool(server["useSsl"]);
        var basePath = (SeerrClient.Str(server["baseUrl"]) ?? string.Empty).Trim('/');
        var url = $"{(ssl ? "https" : "http")}://{host}:{port}/{(basePath.Length > 0 ? basePath + "/" : string.Empty)}api/v3/";
        var key = SeerrClient.Str(server["apiKey"]) ?? throw SeerrException.Keyed(409, "arr_no_key", kind == "radarr" ? "Radarr" : "Sonarr");
        return (url, key);
    }

    private async Task<JsonNode?> SendAsync(string kind, (string Url, string ApiKey) conn, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        var arrName = kind == "radarr" ? "Radarr" : "Sonarr";
        using var req = new HttpRequestMessage(method, conn.Url + path);
        req.Headers.TryAddWithoutValidation("X-Api-Key", conn.ApiKey);
        if (body is not null)
        {
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        var client = _httpClientFactory.CreateClient(NamedClient.Default);
        client.Timeout = TimeSpan.FromSeconds(30);
        HttpResponseMessage res;
        try
        {
            res = await client.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "{Arr} unreachable at {Url}", arrName, req.RequestUri);
            throw SeerrException.Keyed(502, "arr_unreachable", arrName, req.RequestUri?.Host);
        }

        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("{Arr} {Method} {Path} failed: {Status} {Body}", arrName, method, path, (int)res.StatusCode, text.Length > 500 ? text[..500] : text);
                throw SeerrException.Keyed((int)res.StatusCode, "arr_error", arrName, (int)res.StatusCode, $"{method} {path}");
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
