using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SeerrBridge.Services;

/// <summary>
/// Adjusts two jellyfin-web files as they are served (no write access to the web folder needed, survives updates):
/// index.html gets the Seerr Bridge script tag, and config.json gets a "Discover" entry in menuLinks,
/// which jellyfin-web shows natively in the top navigation (modern layout) and the side menu.
/// </summary>
public sealed class IndexHtmlStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.Use(InjectAsync);
            next(app);
        };
    }

    private const string MenuUrl = "#/seerr";

    private static bool IsConfigRequest(PathString path) =>
        (path.Value ?? string.Empty).EndsWith("/web/config.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsIndexRequest(PathString path)
    {
        var p = path.Value ?? string.Empty;
        return p.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/web", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task InjectAsync(HttpContext context, Func<Task> next)
    {
        var config = Plugin.Instance?.Configuration;
        var isIndex = IsIndexRequest(context.Request.Path);
        var isConfig = !isIndex && IsConfigRequest(context.Request.Path);
        if (!HttpMethods.IsGet(context.Request.Method)
            || !(isIndex || isConfig)
            || config?.InjectClientScript == false
            || (isConfig && config?.EnableRequestsPage == false))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Get the plain, full document: no compression, no 304 from a cached copy without our script.
        context.Request.Headers.Remove("Accept-Encoding");
        context.Request.Headers.Remove("If-None-Match");
        context.Request.Headers.Remove("If-Modified-Since");

        var original = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var contentType = context.Response.ContentType ?? string.Empty;
        var expected = isIndex ? "text/html" : "json";
        string? rewritten = null;
        if (context.Response.StatusCode == StatusCodes.Status200OK && contentType.Contains(expected, StringComparison.OrdinalIgnoreCase))
        {
            var text = Encoding.UTF8.GetString(buffer.ToArray());
            rewritten = isIndex ? ScriptInjector.Inject(text) : AddMenuLink(text);
        }

        if (rewritten is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(rewritten);
            context.Response.Headers.Remove("ETag");
            context.Response.Headers.Remove("Last-Modified");
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.ContentLength = bytes.Length;
            await original.WriteAsync(bytes).ConfigureAwait(false);
            return;
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original).ConfigureAwait(false);
    }

    /// <summary>Adds { name: "Discover", icon: "explore", url: "#/seerr" } to config.json's menuLinks (once).</summary>
    internal static string? AddMenuLink(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
            {
                return null;
            }

            if (root["menuLinks"] is not JsonArray links)
            {
                links = new JsonArray();
                root["menuLinks"] = links;
            }

            if (links.OfType<JsonObject>().Any(l => l["url"]?.GetValue<string>() == MenuUrl))
            {
                return null;
            }

            links.Add(new JsonObject { ["name"] = "Discover", ["icon"] = "explore", ["url"] = MenuUrl });
            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null; // leave an unexpected config.json untouched
        }
    }
}
