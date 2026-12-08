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

/// <summary>Live disk and queue status from Radarr/Sonarr.</summary>
public sealed record ArrDiskStatus(long? FreeBytes, long QueuedBytes, int QueueRecordCount = 0, int DistinctDownloads = 0);

/// <summary>A quality profile that only accepts releases in one language (see <see cref="ArrClient.EnsureLanguageProfileAsync"/>).</summary>
public sealed record LanguageProfile(
    int ProfileId,
    string ProfileName,
    string Language,
    bool Created,
    int? LanguageProfileId = null,
    int IndexersReady = 0,
    int IndexersTotal = 0);

/// <summary>
/// Minimal Radarr / Sonarr v3 API client. Connection details (host, port, API key) come from the servers configured in
/// Seerr (settings/radarr, settings/sonarr), so nothing extra needs to be set up in the plugin.
/// <c>kind</c> is "radarr" or "sonarr" everywhere.
/// </summary>
public sealed class ArrClient
{
    /// <summary>Score given to the language custom format in the language profile; also its minimum score.</summary>
    private const int LanguageScore = 1000;

    /// <summary>Bonus score preferring MULTi (VF + VO) releases when French is requested.</summary>
    private const int FrenchMultiBonus = 50;

    /// <summary>Bonus score preferring France French (VFF / TRUEFRENCH) over Quebec French (VFQ).</summary>
    private const int FrenchVffBonus = 25;

    private const string VostfrRegex = @"\b(VOSTFR|SUBFRENCH|SUB\.?FR)\b";
    private const string FrenchReleaseRegex = @"\b(FRENCH|TRUE\.?FRENCH|VFF|VFQ|VFI|VF2|VFB|VOF|VF|MULTi)\b";
    private const string MultiRegex = @"\bMULTi\b";
    private const string VffRegex = @"\b(VFF|TRUEFRENCH|FRENCH)\b";
    private const string NonVffFrenchRegex = @"\b(VFQ|VFB|VFI|VOSTFR|SUBFRENCH|SUB\.?FR)\b";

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
    /// <paramref name="language"/> (an Arr language name such as "French", or "Original"). It is created/updated on use:
    /// a custom format "Seerr Bridge · {language}" (language condition, required — and for French, excluding VOSTFR/SUBFRENCH
    /// plus preference formats for MULTi and VFF/TRUEFRENCH) and a copy of the base profile named "{base} · {language}"
    /// that scores it +1000 and requires that score. Existing profiles are never modified.
    /// When <paramref name="configureIndexers"/> is true, enabled indexers with empty Multi Languages are updated to include
    /// the language so MULTi releases are recognized. On Sonarr v3 (no custom formats), falls back to a language profile.
    /// </summary>
    public async Task<LanguageProfile> EnsureLanguageProfileAsync(
        string kind,
        int serverId,
        int baseProfileId,
        string language,
        bool configureIndexers,
        CancellationToken ct)
    {
        var cacheKey = $"{kind}:{serverId}:{baseProfileId}:{language.ToLowerInvariant()}:{(configureIndexers ? 1 : 0)}";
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
            var isFrench = string.Equals(langName, "French", StringComparison.OrdinalIgnoreCase);

            // 2. Ensure indexers recognize MULTi releases as containing this language.
            var (indexersReady, indexersTotal) = langId > 0
                ? await EnsureIndexerMultiLanguagesAsync(kind, conn, langId, langName, configureIndexers, ct).ConfigureAwait(false)
                : (0, 0);

            // 3. Custom formats matching releases in that language (Sonarr v3 without custom formats falls back to language profiles).
            JsonArray? formatsNode;
            try
            {
                formatsNode = await SendAsync(kind, conn, HttpMethod.Get, "customformat", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
            }
            catch (SeerrException ex) when (kind == "sonarr" && ex.StatusCode == 404)
            {
                var v3Result = await EnsureSonarrV3LanguageProfileAsync(conn, baseProfileId, langId, langName, indexersReady, indexersTotal, ct).ConfigureAwait(false);
                _languageProfiles[cacheKey] = (DateTime.UtcNow + LanguageProfileTtl, v3Result);
                return v3Result;
            }

            var formats = formatsNode.OfType<JsonObject>().ToList();

            var primarySpecs = new JsonArray(LanguageSpec(langName, langId));
            if (isFrench)
            {
                primarySpecs.Add(TitleSpec("Not VOSTFR / SUBFRENCH", VostfrRegex, negate: true, required: true));
            }

            var formatName = $"Seerr Bridge · {langName}";
            var formatId = await UpsertCustomFormatAsync(kind, conn, formats, formatName, primarySpecs, ct).ConfigureAwait(false);

            var bonusFormats = new List<(int Id, string Name, int Score)>();
            if (isFrench)
            {
                // Matches French/MULTi release titles even on Prowlarr-managed or unconfigured indexers where Radarr/Sonarr
                // hasn't tagged MULTi as French yet — scored +LanguageScore so either LanguageSpecification OR title tag passes.
                var releaseName = "Seerr Bridge · French Release";
                var releaseSpecs = new JsonArray(
                    TitleSpec("French / MULTi", FrenchReleaseRegex, negate: false, required: true),
                    TitleSpec("Not VOSTFR / SUBFRENCH", VostfrRegex, negate: true, required: true));
                var releaseId = await UpsertCustomFormatAsync(kind, conn, formats, releaseName, releaseSpecs, ct).ConfigureAwait(false);
                bonusFormats.Add((releaseId, releaseName, LanguageScore));

                var multiName = "Seerr Bridge · MULTi";
                var multiSpecs = new JsonArray(
                    TitleSpec("MULTi", MultiRegex, negate: false, required: true),
                    TitleSpec("Not VOSTFR / SUBFRENCH", VostfrRegex, negate: true, required: true));
                var multiId = await UpsertCustomFormatAsync(kind, conn, formats, multiName, multiSpecs, ct).ConfigureAwait(false);
                bonusFormats.Add((multiId, multiName, FrenchMultiBonus));

                var vffName = "Seerr Bridge · VFF";
                var vffSpecs = new JsonArray(
                    TitleSpec("VFF / TRUEFRENCH / FRENCH", VffRegex, negate: false, required: true),
                    TitleSpec("Not VFQ / VFB / VFI / VOSTFR", NonVffFrenchRegex, negate: true, required: true));
                var vffId = await UpsertCustomFormatAsync(kind, conn, formats, vffName, vffSpecs, ct).ConfigureAwait(false);
                bonusFormats.Add((vffId, vffName, FrenchVffBonus));
            }

            // 4. A copy of the base profile that requires the custom format (and ranks French tiers).
            var profiles = (await SendAsync(kind, conn, HttpMethod.Get, "qualityprofile", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
                .OfType<JsonObject>().ToList();
            var selectedProfile = profiles.FirstOrDefault(p => SeerrClient.Int(p["id"]) == baseProfileId)
                ?? throw SeerrException.Keyed(409, "language_failed", arrName);

            // Guard against selecting an already-generated "Base · French" profile as the base (avoids "Base · French · French" and double minFormatScore).
            var suffix = $" · {langName}";
            var selectedName = SeerrClient.Str(selectedProfile["name"]) ?? "Profile";
            JsonObject baseProfile;
            string copyName;
            if (selectedName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var stripped = selectedName[..^suffix.Length];
                baseProfile = profiles.FirstOrDefault(p => string.Equals(SeerrClient.Str(p["name"]), stripped, StringComparison.OrdinalIgnoreCase))
                    ?? selectedProfile;
                copyName = selectedName;
            }
            else
            {
                baseProfile = selectedProfile;
                copyName = $"{selectedName}{suffix}";
            }

            var copy = profiles.FirstOrDefault(p => string.Equals(SeerrClient.Str(p["name"]), copyName, StringComparison.OrdinalIgnoreCase));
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

            // If baseProfile itself already had the primary language format scored (e.g. user deleted original base), don't double-add LanguageScore.
            var existingPrimaryScore = items.OfType<JsonObject>()
                .FirstOrDefault(i => SeerrClient.Int(i["format"]) == formatId) is { } existingItem
                ? SeerrClient.Int(existingItem["score"]) ?? 0
                : 0;
            var baseMin = SeerrClient.Int(baseProfile["minFormatScore"]) ?? 0;
            var effectiveBaseMin = existingPrimaryScore >= LanguageScore ? baseMin - existingPrimaryScore : baseMin;

            SetFormatScore(items, formatId, formatName, LanguageScore);
            foreach (var (bonusId, bonusName, bonusScore) in bonusFormats)
            {
                SetFormatScore(items, bonusId, bonusName, bonusScore);
            }

            desired["minFormatScore"] = effectiveBaseMin + LanguageScore;
            desired["cutoffFormatScore"] = Math.Max(SeerrClient.Int(baseProfile["cutoffFormatScore"]) ?? 0, effectiveBaseMin + LanguageScore);
            // Prevent Radarr/Sonarr from automatically re-downloading upgrades in the background without user action.
            desired["upgradeAllowed"] = false;
            if (desired.ContainsKey("language"))
            {
                // Radarr: keep the profile's own language as Any (-1) so it doesn't reject MULTi releases before the custom formats
                // evaluate them (e.g. on Prowlarr-managed indexers where Multi Languages isn't set).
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
            var result = new LanguageProfile(id, copyName, langName, created, null, indexersReady, indexersTotal);
            _languageProfiles[cacheKey] = (DateTime.UtcNow + LanguageProfileTtl, result);
            return result;
        }
        finally
        {
            _languageLock.Release();
        }
    }

    /// <summary>
    /// Ensures an existing movie (Radarr) or series (Sonarr) uses the target quality profile (and language profile on Sonarr v3).
    /// Needed when requesting a new season of a series already in Sonarr, as Seerr does not update the series' profile.
    /// </summary>
    public async Task<bool> EnsureMediaProfileAsync(
        string kind,
        int serverId,
        int arrId,
        int profileId,
        int? languageProfileId,
        CancellationToken ct)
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
            return false;
        }

        if (media is null)
        {
            return false;
        }

        var changed = false;
        if (profileId > 0 && SeerrClient.Int(media["qualityProfileId"]) != profileId)
        {
            media["qualityProfileId"] = profileId;
            changed = true;
        }

        if (languageProfileId is > 0 && media.ContainsKey("languageProfileId") && SeerrClient.Int(media["languageProfileId"]) != languageProfileId.Value)
        {
            media["languageProfileId"] = languageProfileId.Value;
            changed = true;
        }

        if (!changed)
        {
            return false;
        }

        await SendAsync(kind, conn, HttpMethod.Put, $"{resource}/{arrId}", media, ct).ConfigureAwait(false);
        _logger.LogInformation("Seerr Bridge: updated {Kind} {Resource} {Id} to quality profile #{Profile}", kind, resource, arrId, profileId);
        return true;
    }

    /// <summary>Forgets the language profiles resolved so far (after the settings change).</summary>
    public void ClearLanguageProfiles() => _languageProfiles.Clear();

    /// <summary>
    /// Triggers an immediate Radarr movie search or Sonarr season/series search after updating a quality profile.
    /// </summary>
    public async Task TriggerSearchAsync(
        string kind,
        int serverId,
        int arrId,
        int? seasonNumber,
        CancellationToken ct)
    {
        var conn = await GetConnectionAsync(kind, serverId, ct).ConfigureAwait(false);
        JsonObject cmd;
        if (kind == "radarr")
        {
            cmd = new JsonObject
            {
                ["name"] = "MoviesSearch",
                ["movieIds"] = new JsonArray(arrId),
            };
        }
        else if (seasonNumber is > 0)
        {
            cmd = new JsonObject
            {
                ["name"] = "SeasonSearch",
                ["seriesId"] = arrId,
                ["seasonNumber"] = seasonNumber.Value,
            };
        }
        else
        {
            cmd = new JsonObject
            {
                ["name"] = "SeriesSearch",
                ["seriesId"] = arrId,
            };
        }

        await SendAsync(kind, conn, HttpMethod.Post, "command", cmd, ct).ConfigureAwait(false);
        _logger.LogInformation("Seerr Bridge: triggered {Command} in {Kind} for id {ArrId}", SeerrClient.Str(cmd["name"]), kind, arrId);
    }

    /// <summary>
    /// Reads download client status (e.g. qBittorrent), health warnings, and active queue summary from Radarr/Sonarr (redacting credentials).
    /// </summary>
    public async Task<object?> GetDiagnosticsAsync(string kind, int serverId, CancellationToken ct)
    {
        try
        {
            var conn = await GetConnectionAsync(kind, serverId, ct).ConfigureAwait(false);

            var clientsTask = SendAsync(kind, conn, HttpMethod.Get, "downloadclient", null, ct);
            var healthTask = SendAsync(kind, conn, HttpMethod.Get, "health", null, ct);
            var queueTask = SendAsync(kind, conn, HttpMethod.Get, "queue?page=1&pageSize=20", null, ct);
            await Task.WhenAll(clientsTask, healthTask, queueTask).ConfigureAwait(false);

            var clients = (clientsTask.Result as JsonArray ?? new JsonArray())
                .OfType<JsonObject>()
                .Select(c => new
                {
                    id = SeerrClient.Int(c["id"]),
                    name = SeerrClient.Str(c["name"]),
                    implementation = SeerrClient.Str(c["implementation"]),
                    enable = SeerrClient.Bool(c["enable"]),
                    priority = SeerrClient.Int(c["priority"]),
                })
                .ToList();

            var health = (healthTask.Result as JsonArray ?? new JsonArray())
                .OfType<JsonObject>()
                .Select(h => new
                {
                    source = SeerrClient.Str(h["source"]),
                    type = SeerrClient.Str(h["type"]),
                    message = SeerrClient.Str(h["message"]),
                })
                .ToList();

            var queueRecords = ((queueTask.Result?["records"] as JsonArray) ?? new JsonArray())
                .OfType<JsonObject>()
                .Select(q => new
                {
                    id = SeerrClient.Int(q["id"]),
                    downloadId = SeerrClient.Str(q["downloadId"]),
                    title = SeerrClient.Str(q["title"]),
                    status = SeerrClient.Str(q["status"]),
                    trackedDownloadStatus = SeerrClient.Str(q["trackedDownloadStatus"]),
                    trackedDownloadState = SeerrClient.Str(q["trackedDownloadState"]),
                    downloadClient = SeerrClient.Str(q["downloadClient"]),
                    sizeleft = SeerrClient.Long(q["sizeleft"]) ?? SeerrClient.Long(q["sizeLeft"]) ?? 0,
                    errorMessage = SeerrClient.Str(q["errorMessage"]),
                })
                .ToList();

            return new
            {
                downloadClients = clients,
                health,
                queueCount = SeerrClient.Int(queueTask.Result?["totalRecords"]) ?? queueRecords.Count,
                queue = queueRecords,
            };
        }
        catch (SeerrException ex)
        {
            return new { error = ex.Message };
        }
    }

    /// <summary>
    /// Reads live, uncached free space of <paramref name="rootFolder"/> and remaining bytes of all queued downloads
    /// directly from Radarr/Sonarr, deduplicated by <c>downloadId</c> so multi-episode season packs aren't counted once per episode.
    /// </summary>
    public async Task<ArrDiskStatus?> GetDiskStatusAsync(string kind, int serverId, string? rootFolder, CancellationToken ct)
    {
        try
        {
            var conn = await GetConnectionAsync(kind, serverId, ct).ConfigureAwait(false);
            var roots = (await SendAsync(kind, conn, HttpMethod.Get, "rootfolder", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
                .OfType<JsonObject>().ToList();
            var normalized = rootFolder?.TrimEnd('/', '\\');
            var root = roots.FirstOrDefault(r => string.Equals(SeerrClient.Str(r["path"])?.TrimEnd('/', '\\'), normalized, StringComparison.OrdinalIgnoreCase))
                ?? roots.FirstOrDefault();
            var freeBytes = SeerrClient.Long(root?["freeSpace"]);

            long queuedBytes = 0;
            var queueRecordCount = 0;
            var distinctDownloads = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var queue = await SendAsync(kind, conn, HttpMethod.Get, "queue?page=1&pageSize=200", null, ct).ConfigureAwait(false);
                var records = (queue?["records"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
                queueRecordCount = records.Count;
                foreach (var rec in records)
                {
                    var status = SeerrClient.Str(rec["status"]);
                    if (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var left = SeerrClient.Long(rec["sizeleft"]) ?? SeerrClient.Long(rec["sizeLeft"]) ?? 0;
                    if (left <= 0)
                    {
                        continue;
                    }

                    var downloadId = SeerrClient.Str(rec["downloadId"]);
                    var key = !string.IsNullOrWhiteSpace(downloadId)
                        ? "dl:" + downloadId.Trim()
                        : "rec:" + (SeerrClient.Int(rec["id"]) ?? 0);
                    distinctDownloads[key] = distinctDownloads.TryGetValue(key, out var prev) ? Math.Max(prev, left) : left;
                }

                foreach (var size in distinctDownloads.Values)
                {
                    queuedBytes += size;
                }
            }
            catch (SeerrException ex)
            {
                _logger.LogDebug("Seerr Bridge: could not read {Kind} queue for space check: {Message}", kind, ex.Message);
            }

            return new ArrDiskStatus(freeBytes, queuedBytes, queueRecordCount, distinctDownloads.Count);
        }
        catch (SeerrException ex)
        {
            _logger.LogDebug("Seerr Bridge: could not read live disk status from {Kind}: {Message}", kind, ex.Message);
            return null;
        }
    }

    private static JsonObject LanguageSpec(string name, int langId) => new()
    {
        ["name"] = name,
        ["implementation"] = "LanguageSpecification",
        ["negate"] = false,
        ["required"] = true,
        ["fields"] = new JsonArray(
            new JsonObject { ["name"] = "value", ["value"] = langId },
            new JsonObject { ["name"] = "exceptLanguage", ["value"] = false }),
    };

    private static JsonObject TitleSpec(string name, string pattern, bool negate, bool required) => new()
    {
        ["name"] = name,
        ["implementation"] = "ReleaseTitleSpecification",
        ["negate"] = negate,
        ["required"] = required,
        ["fields"] = new JsonArray(new JsonObject { ["name"] = "value", ["value"] = pattern }),
    };

    private static void SetFormatScore(JsonArray items, int formatId, string formatName, int score)
    {
        var item = items.OfType<JsonObject>().FirstOrDefault(i => SeerrClient.Int(i["format"]) == formatId);
        if (item is null)
        {
            item = new JsonObject { ["format"] = formatId, ["name"] = formatName };
            items.Add(item);
        }

        item["score"] = score;
    }

    private async Task<int> UpsertCustomFormatAsync(
        string kind,
        (string Url, string ApiKey) conn,
        List<JsonObject> existingFormats,
        string name,
        JsonArray specifications,
        CancellationToken ct)
    {
        var arrName = kind == "radarr" ? "Radarr" : "Sonarr";
        var existing = existingFormats.FirstOrDefault(f => string.Equals(SeerrClient.Str(f["name"]), name, StringComparison.OrdinalIgnoreCase));
        var payload = new JsonObject
        {
            ["name"] = name,
            ["includeCustomFormatWhenRenaming"] = false,
            ["specifications"] = specifications,
        };

        if (existing is null)
        {
            var created = await SendAsync(kind, conn, HttpMethod.Post, "customformat", payload, ct).ConfigureAwait(false) as JsonObject
                ?? throw SeerrException.Keyed(502, "language_failed", arrName);
            existingFormats.Add(created);
            _logger.LogInformation("Seerr Bridge: created custom format \"{Format}\" in {Arr}", name, arrName);
            return SeerrClient.Int(created["id"]) ?? throw SeerrException.Keyed(502, "language_failed", arrName);
        }

        var id = SeerrClient.Int(existing["id"]) ?? throw SeerrException.Keyed(502, "language_failed", arrName);
        if (!SpecsMatch(existing["specifications"] as JsonArray, specifications))
        {
            payload["id"] = id;
            var updated = await SendAsync(kind, conn, HttpMethod.Put, $"customformat/{id}", payload, ct).ConfigureAwait(false) as JsonObject;
            if (updated is not null)
            {
                existingFormats.Remove(existing);
                existingFormats.Add(updated);
            }

            _logger.LogInformation("Seerr Bridge: updated custom format \"{Format}\" in {Arr}", name, arrName);
        }

        return id;
    }

    private static bool SpecsMatch(JsonArray? current, JsonArray desired)
    {
        if (current is null || current.Count != desired.Count)
        {
            return false;
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (current[i] is not JsonObject c || desired[i] is not JsonObject d)
            {
                return false;
            }

            if (!string.Equals(SeerrClient.Str(c["implementation"]), SeerrClient.Str(d["implementation"]), StringComparison.OrdinalIgnoreCase)
                || SeerrClient.Bool(c["negate"]) != SeerrClient.Bool(d["negate"])
                || SeerrClient.Bool(c["required"]) != SeerrClient.Bool(d["required"]))
            {
                return false;
            }

            var cFields = (c["fields"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .ToDictionary(f => SeerrClient.Str(f["name"]) ?? string.Empty, f => f["value"]?.ToJsonString(), StringComparer.OrdinalIgnoreCase);
            foreach (var df in (d["fields"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var fname = SeerrClient.Str(df["name"]) ?? string.Empty;
                if (!cFields.TryGetValue(fname, out var cVal) || cVal != df["value"]?.ToJsonString())
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Ensures enabled Radarr/Sonarr indexers with empty Multi Languages include <paramref name="langId"/> so MULTi releases
    /// are recognized as containing that language. Indexers that already have custom Multi Languages are left untouched.
    /// </summary>
    private async Task<(int Ready, int Total)> EnsureIndexerMultiLanguagesAsync(
        string kind,
        (string Url, string ApiKey) conn,
        int langId,
        string langName,
        bool configure,
        CancellationToken ct)
    {
        var arrName = kind == "radarr" ? "Radarr" : "Sonarr";
        JsonArray? indexers;
        try
        {
            indexers = await SendAsync(kind, conn, HttpMethod.Get, "indexer", null, ct).ConfigureAwait(false) as JsonArray;
        }
        catch (SeerrException ex)
        {
            _logger.LogDebug("Seerr Bridge: could not read indexers from {Arr}: {Message}", arrName, ex.Message);
            return (0, 0);
        }

        var ready = 0;
        var total = 0;
        foreach (var idx in (indexers ?? new JsonArray()).OfType<JsonObject>())
        {
            var enabled = SeerrClient.Bool(idx["enableRss"])
                || SeerrClient.Bool(idx["enableAutomaticSearch"])
                || SeerrClient.Bool(idx["enableInteractiveSearch"]);
            if (!enabled)
            {
                continue;
            }

            var field = (idx["fields"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .FirstOrDefault(f => string.Equals(SeerrClient.Str(f["name"]), "multiLanguages", StringComparison.OrdinalIgnoreCase));
            if (field is null)
            {
                continue;
            }

            total++;
            var current = (field["value"] as JsonArray ?? new JsonArray())
                .Select(SeerrClient.Int)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .ToList();

            if (current.Contains(langId))
            {
                ready++;
                continue;
            }

            if (!configure)
            {
                continue;
            }

            var id = SeerrClient.Int(idx["id"]);
            if (id is null)
            {
                continue;
            }

            current.Add(langId);
            field["value"] = new JsonArray(current.Distinct().Select(v => (JsonNode)v).ToArray());
            try
            {
                await SendAsync(kind, conn, HttpMethod.Put, $"indexer/{id}?forceSave=true", idx, ct).ConfigureAwait(false);
                ready++;
                _logger.LogInformation("Seerr Bridge: configured Multi Languages ({Lang}) on {Arr} indexer \"{Name}\"", langName, arrName, SeerrClient.Str(idx["name"]));
            }
            catch (SeerrException ex)
            {
                _logger.LogWarning("Seerr Bridge: could not update Multi Languages on {Arr} indexer \"{Name}\": {Message}", arrName, SeerrClient.Str(idx["name"]), ex.Message);
            }
        }

        return (ready, total);
    }

    /// <summary>Sonarr v3 fallback: uses /api/v3/languageprofile when Custom Formats don't exist.</summary>
    private async Task<LanguageProfile> EnsureSonarrV3LanguageProfileAsync(
        (string Url, string ApiKey) conn,
        int baseProfileId,
        int langId,
        string langName,
        int indexersReady,
        int indexersTotal,
        CancellationToken ct)
    {
        const string Kind = "sonarr";
        var profiles = (await SendAsync(Kind, conn, HttpMethod.Get, "languageprofile", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
            .OfType<JsonObject>().ToList();
        var name = $"Seerr Bridge · {langName}";
        var existing = profiles.FirstOrDefault(p => string.Equals(SeerrClient.Str(p["name"]), name, StringComparison.OrdinalIgnoreCase));
        var created = existing is null;

        var template = existing ?? profiles.FirstOrDefault() ?? throw SeerrException.Keyed(409, "language_failed", "Sonarr");
        var desired = JsonNode.Parse(template.ToJsonString())!.AsObject();
        desired["name"] = name;
        desired["upgradeAllowed"] = false;
        desired["cutoff"] = new JsonObject { ["id"] = langId, ["name"] = langName };
        if (existing is not null)
        {
            desired["id"] = SeerrClient.Int(existing["id"]);
        }
        else
        {
            desired.Remove("id");
        }

        foreach (var item in (desired["languages"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            item["allowed"] = SeerrClient.Int(item["language"]?["id"]) == langId;
        }

        JsonNode? saved = existing is null
            ? await SendAsync(Kind, conn, HttpMethod.Post, "languageprofile", desired, ct).ConfigureAwait(false)
            : await SendAsync(Kind, conn, HttpMethod.Put, $"languageprofile/{SeerrClient.Int(existing["id"])}", desired, ct).ConfigureAwait(false);

        var lpId = SeerrClient.Int(saved?["id"]) ?? SeerrClient.Int(existing?["id"]) ?? throw SeerrException.Keyed(502, "language_failed", "Sonarr");
        var qProfiles = (await SendAsync(Kind, conn, HttpMethod.Get, "qualityprofile", null, ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
            .OfType<JsonObject>().ToList();
        var qName = SeerrClient.Str(qProfiles.FirstOrDefault(p => SeerrClient.Int(p["id"]) == baseProfileId)?["name"]) ?? "1080p";
        return new LanguageProfile(baseProfileId, $"{qName} · {langName}", langName, created, lpId, indexersReady, indexersTotal);
    }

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
