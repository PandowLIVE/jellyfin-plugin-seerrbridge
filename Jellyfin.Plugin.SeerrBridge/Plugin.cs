using System;
using System.Collections.Generic;
using Jellyfin.Plugin.SeerrBridge.Configuration;
using Jellyfin.Plugin.SeerrBridge.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.SeerrBridge;

/// <summary>
/// Seerr Bridge: brings Seerr (Jellyseerr/Overseerr) discovery, search and one-click requests into the Jellyfin web UI.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    private readonly IApplicationPaths _paths;

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        _paths = applicationPaths;
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Seerr Bridge";

    public override Guid Id => Guid.Parse("d653f26f-b4fc-4335-8a95-44b0c07a457e");

    public override string Description => "Search, discover and request media from Seerr directly inside Jellyfin.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = "SeerrBridge",
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
            }
        };
    }

    public override void OnUninstalling()
    {
        // Remove the <script> tag we may have written into index.html.
        ScriptInjector.RemoveFromIndexHtml(_paths.WebPath, null);
        base.OnUninstalling();
    }
}
