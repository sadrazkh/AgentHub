using System.Net;

namespace AgentHub.Web.Proxy;

/// <summary>The two small pages the hub itself shows on the work host. No scripts, no external files.</summary>
public static class WorkPages
{
    public static Task StartingAsync(HttpContext ctx) => WriteAsync(ctx, 200, "فضای کاری شما در حال روشن شدن است",
        "معمولاً کمتر از یک دقیقه طول می‌کشد. این صفحه خودش به‌روز می‌شود.", "", refresh: true);

    public static Task ErrorAsync(HttpContext ctx, int status, string message, string portalOrigin) => WriteAsync(ctx, status, "فضای کاری باز نشد",
        message, $"<p><a href=\"/__hub/enter\">تلاش دوباره</a> &nbsp; <a href=\"{WebUtility.HtmlEncode(portalOrigin)}/\">بازگشت به پنل</a></p>", refresh: false);

    private static Task WriteAsync(HttpContext ctx, int status, string title, string message, string links, bool refresh)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        return ctx.Response.WriteAsync($$"""
            <!doctype html>
            <html lang="fa" dir="rtl">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            {{(refresh ? "<meta http-equiv=\"refresh\" content=\"3;url=/__hub/enter\">" : "")}}
            <title>{{WebUtility.HtmlEncode(title)}}</title>
            <style>
            body { margin: 0; min-height: 100vh; display: grid; place-items: center; font: 16px/1.9 Vazirmatn, Tahoma, sans-serif; background: Canvas; color: CanvasText; color-scheme: light dark }
            main { max-width: 30rem; padding: 1.5rem; text-align: center }
            h1 { font-size: 1.25rem }
            </style>
            </head>
            <body><main><h1>{{WebUtility.HtmlEncode(title)}}</h1><p>{{WebUtility.HtmlEncode(message)}}</p>{{links}}</main></body>
            </html>
            """);
    }
}
