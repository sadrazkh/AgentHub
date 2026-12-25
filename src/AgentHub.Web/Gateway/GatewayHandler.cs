using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Security;
using Microsoft.AspNetCore.Http.Features;

namespace AgentHub.Web.Gateway;

/// <summary>Upstreams for OwnSubscription. Fixed in code so a login header can only ever go to its own provider.</summary>
internal sealed record SubscriptionUpstreams(string Anthropic, string Codex)
{
    public static readonly SubscriptionUpstreams Default = new("https://api.anthropic.com", "https://chatgpt.com/backend-api/codex");
}

internal enum GatewayOperation
{
    /// <summary>A model call: limits, slot, usage row.</summary>
    Generate,
    /// <summary>Token counting: limits, but no slot and no usage row.</summary>
    Count,
    /// <summary>Anything that only reads (own subscription).</summary>
    Read,
    /// <summary>Model list of the API pool, answered here.</summary>
    Models,
}

/// <param name="Path">Upstream path after the base URL. For Gemini "{0}" stands for the model.</param>
internal sealed record GatewayCall(ProviderKind Provider, AccessMode Mode, GatewayOperation Operation, string Path, string? Model = null);

internal sealed partial class GatewayHandler(
    HubCache cache, LimitService limits, ConcurrencyGate gate, Admission admission, ModelCatalog catalog, IActivityTracker activity, ISettingsStore settings,
    HttpMessageInvoker http, SubscriptionUpstreams subscriptions, TimeProvider time, IHostApplicationLifetime lifetime, ILogger<GatewayHandler> log)
{
    /// <summary>On shutdown running replies get this long, then are cut and counted. Below Docker's ten seconds.</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(4);

    public async Task HandleAsync(HttpContext ctx, GatewayCall call)
    {
        var hubKey = FindKey(ctx.Request, call.Mode);
        if (await FindDeviceAsync(ctx, call, hubKey) is not { } device) return;
        if (call.Mode == AccessMode.OwnSubscription && ctx.Request.Headers.Authorization.Count == 0)
        {
            await GatewayErrors.WriteAsync(ctx, call.Provider, 401, "login_required", "ابتدا در همین دستگاه با حساب خودتان وارد CLI شوید.");
            return;
        }

        cache.Seen(device);
        using var open = activity.Open(device.UserId);

        if (call.Operation == GatewayOperation.Models)
        {
            await catalog.WriteAsync(ctx, call.Provider, device, call.Model);
            return;
        }

        using var ticket = admission.Enter(device.UserId, device.MaxConcurrent);
        if (ticket is null)
        {
            await GatewayErrors.WriteAsync(ctx, call.Provider, 429, "too_many_requests", "درخواست‌های هم‌زمان شما زیاد است. کمی بعد دوباره تلاش کنید.", TimeSpan.FromSeconds(5), mayRetry: true);
            return;
        }

        using var stop = new CancellationTokenSource();
        using var onShutdown = lifetime.ApplicationStopping.Register(() => { try { stop.CancelAfter(ShutdownGrace); } catch (ObjectDisposedException) { } });
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, stop.Token);
        try { await ServeAsync(new Exchange(ctx, call, device, hubKey!, ticket, gone.Token, stop.Token)); }
        catch (OperationCanceledException) when (gone.IsCancellationRequested) { }
    }

    /// <summary>The device behind the key, if it may do this now. Null when a refusal was written.</summary>
    private async Task<DeviceEntry?> FindDeviceAsync(HttpContext ctx, GatewayCall call, string? hubKey)
    {
        if (hubKey is null || cache.FindDevice(hubKey) is not { Active: true } device)
        {
            var hint = call.Mode == AccessMode.ApiPool ? "" : $" در این حالت کلید باید فقط در سرآیند {DeviceKeys.HeaderName} باشد.";
            await GatewayErrors.WriteAsync(ctx, call.Provider, 401, "invalid_key", "کلید هاب نامعتبر یا غیرفعال است." + hint);
            return null;
        }
        if (call.Mode == AccessMode.ApiPool ? device.AllowApiPool : device.AllowOwnSubscription) return device;
        await GatewayErrors.WriteAsync(ctx, call.Provider, 403, "mode_not_allowed", call.Mode == AccessMode.ApiPool
            ? "این دستگاه اجازهٔ استفاده از API سازمان را ندارد."
            : "این دستگاه اجازهٔ استفاده از اشتراک شخصی را ندارد.");
        return null;
    }

    /// <summary>
    /// ApiPool takes the key from any credential header. With an own subscription those headers carry the
    /// person's login, so a hub key found there is a misconfiguration and refused.
    /// </summary>
    private static string? FindKey(HttpRequest request, AccessMode mode)
    {
        var h = request.Headers;
        var authorization = h.Authorization.ToString();
        var hubHeader = h[DeviceKeys.HeaderName].ToString().Trim();
        if (mode == AccessMode.OwnSubscription)
            return authorization.Contains(DeviceKeys.Prefix, StringComparison.Ordinal) || hubHeader == "" ? null : hubHeader;

        var bearer = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : "";
        string[] candidates = [hubHeader, h["x-api-key"].ToString().Trim(), h["x-goog-api-key"].ToString().Trim(), bearer];
        return Array.Find(candidates, c => c.StartsWith(DeviceKeys.Prefix, StringComparison.Ordinal));
    }

    /// <summary>One request on its way through.</summary>
    private sealed class Exchange(HttpContext context, GatewayCall call, DeviceEntry device, string hubKey, Admission.Ticket ticket, CancellationToken ct, CancellationToken stop)
    {
        public HttpContext Context => context;
        public GatewayCall Call => call;
        public DeviceEntry Device { get; set; } = device;
        public string HubKey => hubKey;
        public Admission.Ticket Ticket => ticket;
        /// <summary>The client left, or the hub is stopping.</summary>
        public CancellationToken Ct => ct;
        /// <summary>The hub is stopping.</summary>
        public CancellationToken Stop => stop;
        public string Model { get; set; } = "";
        public RequestBody? Body { get; set; }
        public RequestInfo? Info { get; set; }
        public long TextBytes => Info?.TextBytes ?? 0;
        public Stopwatch Clock { get; } = new();
    }

    private Task Refuse(Exchange x, int status, string code, string message, TimeSpan? retryAfter = null, bool mayRetry = false) =>
        GatewayErrors.WriteAsync(x.Context, x.Call.Provider, status, code, message, retryAfter, mayRetry);

    private async Task ServeAsync(Exchange x)
    {
        var ctx = x.Context;
        if (x.Call.Operation == GatewayOperation.Read)
        {
            using var read = await SendOnceAsync(x);
            if (read is not null) await RelayAsync(x, read, null, null);
            return;
        }

        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = RequestBody.MaxBytes;
        try { x.Body = await RequestBody.ReadAsync(ctx.Request, x.Ticket, x.Ct); }
        catch (Exception e) when (e is BodyTooLargeException or BadHttpRequestException { StatusCode: 413 })
        {
            await Refuse(x, 413, "request_too_large", "حجم درخواست بیشتر از ۶۴ مگابایت است.");
            return;
        }
        catch (NoRoomException)
        {
            await Refuse(x, 503, "hub_busy", "درگاه هم‌اکنون درخواست‌های حجیم زیادی در دست دارد. کمی بعد دوباره تلاش کنید.", TimeSpan.FromSeconds(5), mayRetry: true);
            return;
        }
        catch (UnsupportedEncodingException)
        {
            await Refuse(x, 415, "unsupported_encoding",
                "فشرده‌سازی این درخواست پشتیبانی نمی‌شود. در تنظیمات Codex مقدار features.enable_request_compression را false بگذارید.");
            return;
        }
        catch (Exception e) when (e is InvalidDataException or BadHttpRequestException)
        {
            await Refuse(x, 400, "invalid_body", "بدنهٔ درخواست خوانده نشد.");
            return;
        }

        using var body = x.Body;
        try { x.Info = RequestInfo.Read(body.Bytes, x.Call.Provider); }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            await Refuse(x, 400, "invalid_body", "بدنهٔ درخواست JSON معتبر نیست، یا یکی از فیلدهای model، stream، stream_options و background نادرست یا تکراری است.");
            return;
        }
        x.Model = x.Call.Model ?? x.Info.Model ?? "";
        if (x.Model.Length is 0 or > 200)
        {
            await Refuse(x, 400, "model_missing", "نام مدل در درخواست نیست یا نامعتبر است.");
            return;
        }
        if (x.Call.Model is { } inPath && x.Info.Model is { } inBody && inBody != inPath && inBody != "models/" + inPath)
        {
            await Refuse(x, 400, "model_mismatch", "نام مدل در نشانی و در بدنهٔ درخواست یکی نیست.");
            return;
        }
        if (x.Info.Background)
        {
            // The answer would be fetched later by id, past the metering.
            await Refuse(x, 400, "background_not_supported", "اجرای پس‌زمینه (background) از این درگاه ممکن نیست.");
            return;
        }

        if (await RefusedByLimitAsync(x)) return;
        if (x.Call.Operation == GatewayOperation.Count)
        {
            await ForwardAsync(x);
            return;
        }

        using var slot = await gate.AcquireAsync(x.Device.UserId, x.Device.MaxConcurrent, x.Ct);
        if (slot is null)
        {
            await Refuse(x, 429, "queue_timeout", "درگاه شلوغ است و نوبت خالی نشد. کمی بعد دوباره تلاش کنید.", TimeSpan.FromSeconds(5), mayRetry: true);
            return;
        }
        // During the wait an admin may have closed this device, and other requests may have used up the rest.
        if (await FindDeviceAsync(ctx, x.Call, x.HubKey) is not { } device) return;
        x.Device = device;
        if (await RefusedByLimitAsync(x)) return;
        await ForwardAsync(x);
    }

    private async Task<bool> RefusedByLimitAsync(Exchange x)
    {
        foreach (var model in x.Info!.ExtraModels.Prepend(x.Model))
        {
            var decision = limits.Check(new(x.Device.UserId, x.Device.GroupId, x.Device.Id, x.Call.Provider, x.Call.Mode, model));
            if (decision.Allowed) continue;
            await GatewayErrors.WriteLimitAsync(x.Context, x.Call.Provider, decision, model, settings.Current, time.GetUtcNow().UtcDateTime);
            return true;
        }
        return false;
    }

    // ---- small helpers ----

    /// <summary>Path parts taken from the URL go into an upstream URL, so only plain segments are allowed.</summary>
    public static bool IsPlainPath(string path) => PlainPath().IsMatch(path) && !path.Contains("..", StringComparison.Ordinal) && !path.Contains("//", StringComparison.Ordinal);

    [GeneratedRegex(@"^[A-Za-z0-9._@:/-]+$")]
    private static partial Regex PlainPath();
}
