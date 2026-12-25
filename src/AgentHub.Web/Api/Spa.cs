using Microsoft.Extensions.FileProviders;

namespace AgentHub.Web.Api;

/// <summary>The built Vue client in wwwroot/app.</summary>
public static class Spa
{
    private static string Folder(IWebHostEnvironment env) =>
        Path.Combine(string.IsNullOrEmpty(env.WebRootPath) ? Path.Combine(env.ContentRootPath, "wwwroot") : env.WebRootPath, "app");

    public static void UseSpaFiles(this WebApplication app)
    {
        var folder = Folder(app.Environment);
        if (!Directory.Exists(folder)) return; // API-only development
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(folder),
            // Vite puts a content hash in every name under /assets.
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl =
                c.Context.Request.Path.StartsWithSegments("/assets") ? "public,max-age=31536000,immutable" : "no-cache"
        });
    }

    public static void MapSpaFallback(this WebApplication app)
    {
        var index = Path.Combine(Folder(app.Environment), "index.html");
        app.MapFallback("{**path}", async ctx =>
        {
            var path = ctx.Request.Path;
            var isPage = (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
                && !path.StartsWithSegments("/api") && !path.StartsWithSegments("/gw") && !path.StartsWithSegments("/assets");
            if (!isPage || !File.Exists(index)) { await ApiException.NotFound().WriteAsync(ctx); return; }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            if (HttpMethods.IsGet(ctx.Request.Method)) await ctx.Response.SendFileAsync(index);
        });
    }
}
