using Jellyfin.Plugin.SeerrBridge.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SeerrBridge;

/// <summary>
/// Registers the plugin's services with Jellyfin's DI container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<SeerrClient>();
        serviceCollection.AddSingleton<SonarrClient>();
        serviceCollection.AddHostedService<ScriptInjector>();
        serviceCollection.AddTransient<IStartupFilter, IndexHtmlStartupFilter>();
    }
}
