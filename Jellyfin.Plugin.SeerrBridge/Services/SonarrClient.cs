using System;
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

/// <summary>
/// Minimal Sonarr v3 client used to delete a season. Connection details (host, port, API key) come from the
/// Sonarr servers configured in Seerr, so nothing extra needs to be set up in the plugin.
/// </summary>
public sealed class SonarrClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SeerrClient _seerr;
    private readonly ILogger<SonarrClient> _logger;

    public SonarrClient(IHttpClientFactory httpClientFactory, SeerrClient seerr, ILogger<SonarrClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _seerr = seerr;
        _logger = logger;
    }

    /// <summary>
    /// Stops monitoring the season (so Sonarr doesn't download it again), removes its queued downloads from the
    /// download client, and deletes its episode files.
    /// </summary>
    public async Task<SeasonDeleteResult> DeleteSeasonAsync(int sonarrServerId, int seriesId, int seasonNumber, CancellationToken ct)
    {
        var baseUrl = await GetBaseUrlAsync(sonarrServerId, ct).ConfigureAwait(false);

        // 1. Unmonitor the season.
        if (await SendAsync(baseUrl.Url, baseUrl.ApiKey, HttpMethod.Get, $"series/{seriesId}", null, ct).ConfigureAwait(false) is JsonObject series)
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
                await SendAsync(baseUrl.Url, baseUrl.ApiKey, HttpMethod.Put, $"series/{seriesId}", series, ct).ConfigureAwait(false);
            }
        }

        // 2. Cancel downloads of that season still in the queue.
        var cancelled = 0;
        var queue = await SendAsync(baseUrl.Url, baseUrl.ApiKey, HttpMethod.Get, $"queue/details?seriesId={seriesId}&includeEpisode=true", null, ct).ConfigureAwait(false) as JsonArray;
        foreach (var q in (queue ?? new JsonArray()).OfType<JsonObject>())
        {
            var season = SeerrClient.Int(q["seasonNumber"]) ?? SeerrClient.Int(q["episode"]?["seasonNumber"]);
            var id = SeerrClient.Int(q["id"]);
            if (season == seasonNumber && id.HasValue)
            {
                await SendAsync(baseUrl.Url, baseUrl.ApiKey, HttpMethod.Delete, $"queue/{id}?removeFromClient=true&blocklist=false", null, ct).ConfigureAwait(false);
                cancelled++;
            }
        }

        // 3. Delete the episode files.
        var files = (await SendAsync(baseUrl.Url, baseUrl.ApiKey, HttpMethod.Get, $"episodefile?seriesId={seriesId}", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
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
                await SendAsync(baseUrl.Url, baseUrl.ApiKey, HttpMethod.Delete, "episodefile/bulk", body, ct).ConfigureAwait(false);
            }
            catch (SeerrException ex) when (ex.StatusCode is 404 or 405)
            {
                // Older Sonarr without the bulk endpoint.
                foreach (var id in ids)
                {
                    await SendAsync(baseUrl.Url, baseUrl.ApiKey, HttpMethod.Delete, $"episodefile/{id}", null, ct).ConfigureAwait(false);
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

    private async Task<(string Url, string ApiKey)> GetBaseUrlAsync(int sonarrServerId, CancellationToken ct)
    {
        var servers = await _seerr.GetAsync("settings/sonarr", TimeSpan.FromMinutes(5), ct).ConfigureAwait(false) as JsonArray;
        var server = (servers ?? new JsonArray()).OfType<JsonObject>().FirstOrDefault(s => SeerrClient.Int(s["id"]) == sonarrServerId)
            ?? throw new SeerrException(409, "The Sonarr server for this series is no longer configured in Seerr.");

        var host = SeerrClient.Str(server["hostname"]) ?? "localhost";
        var port = SeerrClient.Int(server["port"]) ?? 8989;
        var ssl = SeerrClient.Bool(server["useSsl"]);
        var basePath = (SeerrClient.Str(server["baseUrl"]) ?? string.Empty).Trim('/');
        var url = $"{(ssl ? "https" : "http")}://{host}:{port}/{(basePath.Length > 0 ? basePath + "/" : string.Empty)}api/v3/";
        var key = SeerrClient.Str(server["apiKey"]) ?? throw new SeerrException(409, "Seerr has no API key for this Sonarr server.");
        return (url, key);
    }

    private async Task<JsonNode?> SendAsync(string baseUrl, string apiKey, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, baseUrl + path);
        req.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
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
            _logger.LogWarning(ex, "Sonarr unreachable at {Url}", req.RequestUri);
            throw new SeerrException(502, $"Sonarr is unreachable from the Jellyfin server ({req.RequestUri?.Host}). It must be reachable at the address configured in Seerr.");
        }

        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new SeerrException((int)res.StatusCode, $"Sonarr returned {(int)res.StatusCode} for {method} {path}.");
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
