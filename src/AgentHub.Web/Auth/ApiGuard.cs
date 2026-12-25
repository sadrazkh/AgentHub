using AgentHub.Core.Data;
using AgentHub.Core.Workspaces;
using AgentHub.Web.Api;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Auth;

/// <summary>Endpoint metadata. An /api endpoint without it is for admins only, so a forgotten one stays closed.</summary>
public sealed record ApiAccess(bool Anonymous, bool BeforePasswordChange)
{
    public static readonly ApiAccess Public = new(true, true);
    /// <summary>Any signed-in user.</summary>
    public static readonly ApiAccess Self = new(false, false);
    /// <summary>Any signed-in user, also while a password change is pending.</summary>
    public static readonly ApiAccess SelfAlways = new(false, true);
}

/// <summary>Access rules and error shape for everything under /api.</summary>
public sealed class ApiGuard(RequestDelegate next, ILogger<ApiGuard> log)
{
    public const string HeaderName = "X-Requested-With", HeaderValue = "agenthub";
    /// <summary>Bodies are read into memory before an endpoint runs, so strangers get very little.</summary>
    private const long MaxBody = 1 << 20, MaxPublicBody = 16 << 10;

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api")) { await next(ctx); return; }
        ctx.Response.Headers.CacheControl = "no-store";
        try
        {
            Check(ctx);
            await next(ctx);
            // The framework answers an unreadable or too large body with a bare status.
            if (ctx.Response is { HasStarted: false, StatusCode: 400 or 413 or 415, ContentType: null })
                await Translate(new BadHttpRequestException("", ctx.Response.StatusCode)).WriteAsync(ctx);
        }
        catch (Exception e) when (!ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
        {
            var error = Translate(e);
            if (error.Status == 500) log.LogError(e, "Unhandled error in {Path}", ctx.Request.Path);
            await error.WriteAsync(ctx);
        }
    }

    private static void Check(HttpContext ctx)
    {
        var endpoint = ctx.GetEndpoint() ?? throw ApiException.NotFound();

        // A page on another origin cannot add this header without a CORS preflight, which the hub never grants.
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
            && ctx.Request.Headers[HeaderName] != HeaderValue)
            throw new ApiException(403, "missing_header", "این درخواست از پنل فرستاده نشده است.");

        var access = endpoint.Metadata.GetMetadata<ApiAccess>();
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = access is { BeforePasswordChange: true } ? MaxPublicBody : MaxBody;
        if (access is { Anonymous: true }) return;
        var me = ctx.FindMe() ?? throw new ApiException(401, "unauthenticated", "لطفاً دوباره وارد شوید.");
        if (me.MustChangePassword && access is not { BeforePasswordChange: true })
            throw new ApiException(403, "password_change_required", "پیش از ادامه باید رمز عبورتان را عوض کنید.");
        if (access is null && me.Role != UserRole.Admin)
            throw new ApiException(403, "forbidden", "این بخش فقط برای مدیر است.");
    }

    private static ApiException Translate(Exception e) => e switch
    {
        ApiException a => a,
        RunnerException r => new ApiException(r.Code switch
        {
            "host_full" or "not_running" => 409, "not_found" => 404, "invalid" => 400, _ => 503
        }, r.Code, r.Message),
        BadHttpRequestException b => new ApiException(b.StatusCode, "invalid_request", "داده‌های ارسالی درست نیست."),
        DbUpdateException { InnerException: Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } } =>
            new ApiException(409, "conflict", "این مورد تکراری است یا هم‌زمان تغییر کرده است."),
        _ => new ApiException(500, "internal", "خطایی در سرور رخ داد. دوباره تلاش کنید.")
    };
}
