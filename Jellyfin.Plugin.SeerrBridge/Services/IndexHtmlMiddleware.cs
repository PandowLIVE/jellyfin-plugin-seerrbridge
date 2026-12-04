using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SeerrBridge.Services;

/// <summary>
/// Adds the Seerr Bridge script tag to jellyfin-web's index.html as it is served.
/// Needs no write access to the web folder and no other plugin, and survives Jellyfin updates.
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

    private static bool IsIndexRequest(PathString path)
    {
        var p = path.Value ?? string.Empty;
        return p.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/web", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task InjectAsync(HttpContext context, Func<Task> next)
    {
        if (!HttpMethods.IsGet(context.Request.Method)
            || !IsIndexRequest(context.Request.Path)
            || Plugin.Instance?.Configuration.InjectClientScript == false)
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

        var isHtml = context.Response.ContentType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) ?? false;
        if (context.Response.StatusCode == StatusCodes.Status200OK && isHtml)
        {
            var html = Encoding.UTF8.GetString(buffer.ToArray());
            var bytes = Encoding.UTF8.GetBytes(ScriptInjector.Inject(html));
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
}
