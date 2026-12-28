using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrBridge.Services;

/// <summary>Error returned by Seerr (or raised while talking to it).</summary>
public sealed class SeerrException : Exception
{
    /// <summary>Error with a message from elsewhere (e.g. Seerr's own error text), shown as is.</summary>
    public SeerrException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    private SeerrException(int statusCode, string key, object?[] args)
        : base(Texts.Get("en", key, args))
    {
        StatusCode = statusCode;
        Key = key;
        Args = args;
    }

    public int StatusCode { get; }

    /// <summary>Gets the <see cref="Texts"/> key, so the message can be shown in the user's language.</summary>
    public string? Key { get; }

    public object?[] Args { get; } = Array.Empty<object?>();

    public static SeerrException Keyed(int statusCode, string key, params object?[] args) => new(statusCode, key, args);
}

/// <summary>Radarr/Sonarr target resolved through Seerr: server, 1080p profile, root folder and its free space.</summary>
public sealed record ArrTarget(
    int ServerId,
    string ServerName,
    int ProfileId,
    string? ProfileName,
    string? RootFolder,
    long? FreeBytes,
    IReadOnlyList<ArrProfile> Profiles);

public sealed record ArrProfile(int Id, string Name);

/// <summary>
/// Thin, cached client for the Seerr v1 API. All calls use the admin API key held server-side;
/// requests are attributed to the right Seerr user through the X-Api-User header.
/// </summary>
public sealed class SeerrClient
{
    private static readonly TimeSpan UserMapTtl = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SeerrClient> _logger;
    private readonly ConcurrentDictionary<string, (DateTime Expires, JsonNode? Value)> _cache = new();
    private readonly SemaphoreSlim _userLock = new(1, 1);
    private Dictionary<string, int> _userMap = new();
    private Dictionary<int, long> _userPermissions = new();
    private DateTime _userMapExpires = DateTime.MinValue;
    private readonly ConcurrentDictionary<Guid, DateTime> _importAttempted = new();

    public SeerrClient(IHttpClientFactory httpClientFactory, ILogger<SeerrClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    public static bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Config.SeerrUrl) && !string.IsNullOrWhiteSpace(Config.ApiKey);

    public void ClearCache() => _cache.Clear();

    public async Task<JsonNode?> GetAsync(string path, TimeSpan? cacheFor, CancellationToken ct)
    {
        if (cacheFor.HasValue && _cache.TryGetValue(path, out var hit) && hit.Expires > DateTime.UtcNow)
        {
            return hit.Value;
        }

        using var req = Build(HttpMethod.Get, path, null);
        var value = await SendAsync(req, ct).ConfigureAwait(false);
        if (cacheFor.HasValue)
        {
            _cache[path] = (DateTime.UtcNow + cacheFor.Value, value);
        }

        return value;
    }

    public async Task<JsonNode?> PutAsync(string path, JsonNode body, int? asSeerrUser, CancellationToken ct)
    {
        using var req = Build(HttpMethod.Put, path, asSeerrUser);
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await SendAsync(req, ct).ConfigureAwait(false);
    }

    // Seasons deleted through the plugin. Seerr keeps reporting them as available until its availability sync runs,
    // so remember them for a while to show the right state.
    private readonly ConcurrentDictionary<string, DateTime> _deletedSeasons = new();

    public void MarkSeasonDeleted(int tmdbId, int season) => _deletedSeasons[$"{tmdbId}:{season}"] = DateTime.UtcNow;

    public void ForgetSeasonDeleted(int tmdbId, int season) => _deletedSeasons.TryRemove($"{tmdbId}:{season}", out _);

    public bool WasSeasonDeleted(int tmdbId, int season) =>
        _deletedSeasons.TryGetValue($"{tmdbId}:{season}", out var at) && DateTime.UtcNow - at < TimeSpan.FromHours(6);

    /// <summary>Runs a Seerr job (e.g. availability-sync) after a delay, in the background.</summary>
    public void RunJobLater(string jobId, TimeSpan delay)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
                await PostAsync($"settings/jobs/{jobId}/run", new JsonObject(), null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Seerr Bridge: could not run Seerr job {Job}", jobId);
            }
        });
    }

    public async Task<JsonNode?> DeleteAsync(string path, int? asSeerrUser, CancellationToken ct)
    {
        using var req = Build(HttpMethod.Delete, path, asSeerrUser);
        return await SendAsync(req, ct).ConfigureAwait(false);
    }

    public async Task<JsonNode?> PostAsync(string path, JsonNode body, int? asSeerrUser, CancellationToken ct)
    {
        using var req = Build(HttpMethod.Post, path, asSeerrUser);
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await SendAsync(req, ct).ConfigureAwait(false);
    }

    /// <summary>Finds the Seerr user linked to a Jellyfin user (by Jellyfin user id, then by username).</summary>
    private async Task EnsureUsersLoadedAsync(CancellationToken ct)
    {
        await _userLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_userMapExpires < DateTime.UtcNow)
            {
                _userMap = await LoadUserMapAsync(ct).ConfigureAwait(false);
                _userMapExpires = DateTime.UtcNow + UserMapTtl;
            }
        }
        finally
        {
            _userLock.Release();
        }
    }

    /// <summary>Seerr permission bits of a Seerr user (see Seerr's server/lib/permissions.ts), or null if unknown.</summary>
    public async Task<long?> GetUserPermissionsAsync(int seerrUserId, CancellationToken ct)
    {
        await EnsureUsersLoadedAsync(ct).ConfigureAwait(false);
        return _userPermissions.TryGetValue(seerrUserId, out var p) ? p : null;
    }

    public async Task<int?> ResolveSeerrUserAsync(Guid jellyfinUserId, string? jellyfinUsername, CancellationToken ct)
    {
        await EnsureUsersLoadedAsync(ct).ConfigureAwait(false);

        if (TryLookupUser(jellyfinUserId, jellyfinUsername, out var id))
        {
            return id;
        }

        // User wasn't in the cached map: refresh once and, if still missing, auto-import them into Seerr
        // so requests are always attributed to the actual requesting user instead of falling back to the admin.
        await _userLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryLookupUser(jellyfinUserId, jellyfinUsername, out id))
            {
                return id;
            }

            _userMap = await LoadUserMapAsync(ct).ConfigureAwait(false);
            _userMapExpires = DateTime.UtcNow + UserMapTtl;
            if (TryLookupUser(jellyfinUserId, jellyfinUsername, out id))
            {
                return id;
            }

            if (_importAttempted.TryGetValue(jellyfinUserId, out var retryAfter) && retryAfter > DateTime.UtcNow)
            {
                return null;
            }

            _importAttempted[jellyfinUserId] = DateTime.UtcNow + TimeSpan.FromMinutes(2);
            var jfIdStr = jellyfinUserId.ToString("N");
            try
            {
                var body = new JsonObject
                {
                    ["jellyfinUserIds"] = new JsonArray(jfIdStr),
                };
                await PostAsync("user/import-from-jellyfin", body, null, ct).ConfigureAwait(false);
                _userMap = await LoadUserMapAsync(ct).ConfigureAwait(false);
                _userMapExpires = DateTime.UtcNow + UserMapTtl;
                if (TryLookupUser(jellyfinUserId, jellyfinUsername, out id))
                {
                    _logger.LogInformation("Seerr Bridge: auto-imported Jellyfin user {Username} ({JellyfinId}) into Seerr as user #{SeerrId}", jellyfinUsername, jfIdStr, id);
                    return id;
                }
            }
            catch (SeerrException ex)
            {
                _logger.LogWarning("Seerr Bridge: failed to auto-import Jellyfin user {Username} ({JellyfinId}) into Seerr: {Message}", jellyfinUsername, jfIdStr, ex.Message);
            }
        }
        finally
        {
            _userLock.Release();
        }

        return null;
    }

    private bool TryLookupUser(Guid jellyfinUserId, string? jellyfinUsername, out int id)
    {
        if (_userMap.TryGetValue("jf:" + jellyfinUserId.ToString("N"), out id))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(jellyfinUsername)
            && _userMap.TryGetValue("name:" + jellyfinUsername.ToLowerInvariant(), out id))
        {
            return true;
        }

        id = 0;
        return false;
    }

    public int MappedUserCount => _userMap.Count(kv => kv.Key.StartsWith("jf:", StringComparison.Ordinal));

    /// <summary>
    /// Ensures every provided Jellyfin user exists in Seerr by importing any missing ones via Seerr's
    /// /api/v1/user/import-from-jellyfin endpoint and refreshing the local user map.
    /// </summary>
    public async Task<(int Imported, int TotalMapped)> SyncJellyfinUsersAsync(IEnumerable<Guid> jellyfinUserIds, CancellationToken ct)
    {
        var ids = jellyfinUserIds.Where(g => g != Guid.Empty).Distinct().ToList();
        await _userLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _userMap = await LoadUserMapAsync(ct).ConfigureAwait(false);
            _userMapExpires = DateTime.UtcNow + UserMapTtl;

            var missing = ids
                .Select(g => g.ToString("N"))
                .Where(hex => !_userMap.ContainsKey("jf:" + hex))
                .ToList();

            if (missing.Count == 0)
            {
                return (0, MappedUserCount);
            }

            var body = new JsonObject
            {
                ["jellyfinUserIds"] = new JsonArray(missing.Select(hex => (JsonNode)hex).ToArray()),
            };
            var created = await PostAsync("user/import-from-jellyfin", body, null, ct).ConfigureAwait(false) as JsonArray;
            var importedCount = created?.Count ?? missing.Count;

            _userMap = await LoadUserMapAsync(ct).ConfigureAwait(false);
            _userMapExpires = DateTime.UtcNow + UserMapTtl;
            _logger.LogInformation("Seerr Bridge: synced {Imported} new Jellyfin user(s) into Seerr ({Total} mapped)", importedCount, MappedUserCount);
            return (importedCount, MappedUserCount);
        }
        finally
        {
            _userLock.Release();
        }
    }

    /// <summary>
    /// Resolves the default non-4K Radarr ("radarr") or Sonarr ("sonarr") server configured in Seerr,
    /// the 1080p quality profile to use and the free space of its root folder.
    /// </summary>
    public async Task<ArrTarget?> GetArrTargetAsync(string kind, CancellationToken ct, bool bypassCache = false)
    {
        var servers = await GetAsync($"service/{kind}", bypassCache ? null : TimeSpan.FromMinutes(5), ct).ConfigureAwait(false) as JsonArray;
        if (servers is null || servers.Count == 0)
        {
            return null;
        }

        var candidates = servers.OfType<JsonObject>().Where(s => !Bool(s["is4k"])).ToList();
        var server = candidates.FirstOrDefault(s => Bool(s["isDefault"])) ?? candidates.FirstOrDefault();
        if (server is null)
        {
            return null;
        }

        var serverId = Int(server["id"]) ?? 0;
        var details = await GetAsync($"service/{kind}/{serverId}", bypassCache ? null : TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

        var profiles = (details?["profiles"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Select(p => new ArrProfile(Int(p["id"]) ?? 0, Str(p["name"]) ?? "?"))
            .ToList();

        var configured = kind == "radarr" ? Config.MovieProfileId : Config.TvProfileId;
        ArrProfile? profile = configured > 0 ? profiles.FirstOrDefault(p => p.Id == configured) : null;
        if (profile is null && !string.IsNullOrWhiteSpace(Config.QualityKeyword))
        {
            var kw = Config.QualityKeyword.Trim();
            var matches = profiles.Where(p => p.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();
            // Prefer base profiles (skip Seerr Bridge language copies " · ") and the most specific match, e.g. "HD-1080p".
            var baseMatches = matches.Where(p => !p.Name.Contains(" · ", StringComparison.Ordinal)).ToList();
            profile = (baseMatches.Count > 0 ? baseMatches : matches).OrderBy(p => p.Name.Length).FirstOrDefault();
        }

        var activeProfileId = Int(server["activeProfileId"]) ?? 0;
        profile ??= profiles.FirstOrDefault(p => p.Id == activeProfileId);

        var rootFolder = Str(server["activeDirectory"]);
        long? freeBytes = null;
        var roots = (details?["rootFolders"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var root = roots.FirstOrDefault(r => string.Equals(Str(r["path"])?.TrimEnd('/'), rootFolder?.TrimEnd('/'), StringComparison.Ordinal))
                   ?? roots.FirstOrDefault();
        if (root is not null)
        {
            rootFolder ??= Str(root["path"]);
            freeBytes = Long(root["freeSpace"]);
        }

        return new ArrTarget(
            serverId,
            Str(server["name"]) ?? kind,
            profile?.Id ?? activeProfileId,
            profile?.Name,
            rootFolder,
            freeBytes,
            profiles);
    }

    private static HttpRequestMessage Build(HttpMethod method, string path, int? asSeerrUser)
    {
        if (!IsConfigured)
        {
            throw SeerrException.Keyed(503, "not_configured");
        }

        var url = Config.SeerrUrl.Trim().TrimEnd('/') + "/api/v1/" + path.TrimStart('/');
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("X-Api-Key", Config.ApiKey.Trim());
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (asSeerrUser.HasValue)
        {
            req.Headers.TryAddWithoutValidation("X-Api-User", asSeerrUser.Value.ToString(CultureInfo.InvariantCulture));
        }

        return req;
    }

    private async Task<JsonNode?> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient(NamedClient.Default);
        client.Timeout = TimeSpan.FromSeconds(20);
        HttpResponseMessage res;
        try
        {
            res = await client.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Seerr unreachable at {Url}", req.RequestUri);
            throw SeerrException.Keyed(502, "seerr_unreachable", ex.Message);
        }

        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonNode? body = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    body = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    // Non-JSON body (e.g. a reverse proxy error page).
                }
            }

            if (!res.IsSuccessStatusCode)
            {
                var message = Str(body?["message"]);
                _logger.LogDebug("Seerr {Method} {Url} failed: {Status} {Message}", req.Method, req.RequestUri, (int)res.StatusCode, message ?? res.ReasonPhrase);
                if (res.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw SeerrException.Keyed(502, "seerr_bad_key");
                }

                throw message is null
                    ? SeerrException.Keyed((int)res.StatusCode, "seerr_error", (int)res.StatusCode, res.ReasonPhrase)
                    : new SeerrException((int)res.StatusCode, message);
            }

            return body;
        }
    }

    private async Task<Dictionary<string, int>> LoadUserMapAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var permissions = new Dictionary<int, long>();
        var skip = 0;
        const int Take = 250;
        while (true)
        {
            var page = await GetAsync($"user?take={Take}&skip={skip}", null, ct).ConfigureAwait(false);
            var results = page?["results"] as JsonArray;
            if (results is null || results.Count == 0)
            {
                break;
            }

            foreach (var u in results.OfType<JsonObject>())
            {
                var id = Int(u["id"]);
                if (id is null)
                {
                    continue;
                }

                if (Long(u["permissions"]) is { } perms)
                {
                    permissions[id.Value] = perms;
                }

                var jfId = Str(u["jellyfinUserId"]);
                if (!string.IsNullOrEmpty(jfId) && Guid.TryParse(jfId, out var g))
                {
                    map["jf:" + g.ToString("N")] = id.Value;
                }

                foreach (var nameField in new[] { "jellyfinUsername", "username" })
                {
                    var name = Str(u[nameField]);
                    if (!string.IsNullOrEmpty(name))
                    {
                        map.TryAdd("name:" + name.ToLowerInvariant(), id.Value);
                    }
                }
            }

            if (results.Count < Take)
            {
                break;
            }

            skip += Take;
        }

        _userPermissions = permissions;
        return map;
    }

    internal static string? Str(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static int? Int(JsonNode? n)
    {
        if (n is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (v.TryGetValue<long>(out var l))
        {
            return (int)l;
        }

        if (v.TryGetValue<double>(out var d))
        {
            return (int)d;
        }

        return v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out i) ? i : null;
    }

    internal static long? Long(JsonNode? n)
    {
        if (n is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<long>(out var l))
        {
            return l;
        }

        return v.TryGetValue<double>(out var d) ? (long)d : null;
    }

    internal static double? Dbl(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    internal static bool Bool(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
