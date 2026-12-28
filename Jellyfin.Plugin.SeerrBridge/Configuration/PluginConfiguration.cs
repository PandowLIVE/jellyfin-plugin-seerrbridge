using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SeerrBridge.Configuration;

/// <summary>
/// Plugin settings, edited from Dashboard → Plugins → Seerr Bridge.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the Seerr URL as reachable from the Jellyfin server (e.g. http://seerr:5055).</summary>
    public string SeerrUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the Seerr API key (Seerr → Settings → General). Never sent to browsers.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the Seerr URL as reachable from users' browsers, used for "Open in Seerr" links. Optional.</summary>
    public string PublicSeerrUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the Radarr quality profile id to request with. 0 = auto-detect by <see cref="QualityKeyword"/>.</summary>
    public int MovieProfileId { get; set; }

    /// <summary>Gets or sets the Sonarr quality profile id to request with. 0 = auto-detect by <see cref="QualityKeyword"/>.</summary>
    public int TvProfileId { get; set; }

    /// <summary>Gets or sets the text used to auto-detect the quality profile (matched against profile names).</summary>
    public string QualityKeyword { get; set; } = "1080";

    /// <summary>Gets or sets whether the quality profile / root folder / server are sent with each request.
    /// Seerr only honours these for users with the "Advanced Requests" (or "Manage Requests") permission.</summary>
    public bool SendProfileOverride { get; set; } = true;

    /// <summary>Gets or sets the audio language downloads must have: a Radarr/Sonarr language name ("French", "English",
    /// "Original"...), or empty to use the quality profile as it is. Defaults to "French". When set, the plugin creates
    /// custom formats and a copy of the quality profile requiring that language in Radarr and Sonarr, and requests use that copy.</summary>
    public string DownloadLanguage { get; set; } = "French";

    /// <summary>Gets or sets whether to automatically add <see cref="DownloadLanguage"/> to the Multi Languages setting
    /// of Radarr/Sonarr indexers that have none configured, so MULTi releases are recognized as containing that language.</summary>
    public bool ConfigureIndexerMultiLanguages { get; set; } = true;

    /// <summary>Gets or sets the free space (GB) that must remain on the download disk after a request.</summary>
    public double ReserveFreeSpaceGb { get; set; } = 50;

    /// <summary>Gets or sets the estimated size (GB) of a 1080p movie.</summary>
    public double MovieSizeGb { get; set; } = 12;

    /// <summary>Gets or sets the estimated size (GB) of a 1080p TV episode.</summary>
    public double EpisodeSizeGb { get; set; } = 2.5;

    /// <summary>Gets or sets whether a series request only asks for the first missing season (saves space);
    /// when false, every missing season is requested.</summary>
    public bool TvFirstSeasonOnly { get; set; } = true;

    /// <summary>Gets or sets whether Jellyfin users without a linked Seerr account may request (as the API key owner).</summary>
    public bool AllowUnmappedUsers { get; set; }

    /// <summary>Gets or sets the shared secret token for incoming webhooks (e.g. Wizarr user_joined -> SyncUsers).</summary>
    public string WebhookSecret { get; set; } = string.Empty;

    public bool EnableHomeRows { get; set; } = true;

    public bool EnablePersonalRecommendations { get; set; } = true;

    public bool EnableSearch { get; set; } = true;

    public bool EnableDetailRecommendations { get; set; } = true;

    /// <summary>Gets or sets whether the Discover / Requests page (search bar + downloads) and its header and menu links are shown.</summary>
    public bool EnableRequestsPage { get; set; } = true;

    /// <summary>Gets or sets whether the plugin injects its script into jellyfin-web automatically.</summary>
    public bool InjectClientScript { get; set; } = true;
}
