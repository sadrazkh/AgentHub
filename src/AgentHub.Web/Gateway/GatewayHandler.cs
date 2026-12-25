using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Pricing;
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
    HubCache cache, LimitService limits, ConcurrencyGate gate, ModelCatalog catalog, IActivityTracker activity, ISettingsStore settings,
    HttpMessageInvoker http, SubscriptionUpstreams subscriptions, TimeProvider time, IHostApplicationLifetime lifetime, ILogger<GatewayHandler> log)
{
    private const int ChunkBytes = 16 * 1024;
    /// <summary>On shutdown running replies get this long, then are cut and counted. Below Docker's ten seconds.</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(4);

    public async Task HandleAsync(HttpContext ctx, GatewayCall call)
    {
        if (FindKey(ctx.Request, call.Mode) is not { } hubKey || cache.FindDevice(hubKey) is not { Active: true } device)
        {
            var hint = call.Mode == AccessMode.ApiPool ? "" : $" در این حالت کلید باید فقط در سرآیند {DeviceKeys.HeaderName} باشد.";
            await GatewayErrors.WriteAsync(ctx, call.Provider, 401, "invalid_key", "کلید هاب نامعتبر یا غیرفعال است." + hint);
            return;
        }
        if (!(call.Mode == AccessMode.ApiPool ? device.AllowApiPool : device.AllowOwnSubscription))
        {
            await GatewayErrors.WriteAsync(ctx, call.Provider, 403, "mode_not_allowed", call.Mode == AccessMode.ApiPool
                ? "این دستگاه اجازهٔ استفاده از API سازمان را ندارد."
                : "این دستگاه اجازهٔ استفاده از اشتراک شخصی را ندارد.");
            return;
        }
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

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        using var onShutdown = lifetime.ApplicationStopping.Register(() => { try { stop.CancelAfter(ShutdownGrace); } catch (ObjectDisposedException) { } });
        try { await ServeAsync(new Exchange(ctx, call, device, hubKey, stop.Token)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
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
    private sealed class Exchange(HttpContext context, GatewayCall call, DeviceEntry device, string hubKey, CancellationToken ct)
    {
        public HttpContext Context => context;
        public GatewayCall Call => call;
        public DeviceEntry Device => device;
        public string HubKey => hubKey;
        public CancellationToken Ct => ct;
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
            using var read = await SendOnceAsync(x, null);
            if (read is not null) await RelayAsync(x, read, null, null);
            return;
        }

        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = RequestBody.MaxBytes;
        try { x.Body = await RequestBody.ReadAsync(ctx.Request, x.Ct); }
        catch (Exception e) when (e is BodyTooLargeException or BadHttpRequestException { StatusCode: 413 })
        {
            await Refuse(x, 413, "request_too_large", "حجم درخواست بیشتر از ۶۴ مگابایت است.");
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
        try { x.Info = RequestInfo.Read(body.Memory.Span, x.Call.Provider); }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            await Refuse(x, 400, "invalid_body", "بدنهٔ درخواست JSON معتبر نیست یا فیلد model نادرست است.");
            return;
        }
        x.Model = x.Call.Model ?? x.Info.Model ?? "";
        if (x.Model.Length is 0 or > 200)
        {
            await Refuse(x, 400, "model_missing", "نام مدل در درخواست نیست یا نامعتبر است.");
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
        // Requests that finished during the wait may have used up the rest.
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

    // ---- upstream ----

    private async Task ForwardAsync(Exchange x)
    {
        x.Clock.Start();
        if (x.Call.Mode == AccessMode.OwnSubscription)
        {
            using var response = await SendOnceAsync(x, null);
            if (response is not null) await RelayAsync(x, response, null, x.Model);
            return;
        }

        // Counting has rate limits of its own, so its failures say nothing about the connection.
        var judges = x.Call.Operation == GatewayOperation.Generate;
        var tried = new List<int>();
        var affinity = Affinity(x);
        var connection = cache.Pick(x.Call.Provider, x.Model, x.Device.GroupId, affinity, tried);
        if (connection is null)
        {
            if (cache.NextAvailable(x.Call.Provider, x.Model, x.Device.GroupId) is { } wait)
                await Refuse(x, 503, "connections_cooling_down", "همهٔ اتصال‌های این مدل موقتاً در دسترس نیستند.", wait, mayRetry: true);
            else
                await Refuse(x, 404, "no_connection", $"برای مدل {x.Model} اتصالی تعریف نشده است.");
            return;
        }

        while (true)
        {
            tried.Add(connection.Id);
            HttpResponseMessage? response = null;
            try
            {
                string reason;
                int? status = null;
                TimeSpan? retryAfter = null;
                try
                {
                    response = await SendAsync(x, connection);
                    status = (int)response.StatusCode;
                    retryAfter = HeaderRules.RetryAfter(response, time.GetUtcNow());
                    if (status == 400 && await IsOutOfCreditAsync(response, x.Ct)) status = 402;
                    reason = status switch
                    {
                        401 or 403 => $"سرویس کلید این اتصال را نپذیرفت (HTTP {status})",
                        402 => "اعتبار این حساب API تمام شده است",
                        429 => "سقف نرخ یا اعتبار این اتصال پر شده است (HTTP 429)",
                        _ => $"خطای سرویس (HTTP {status})",
                    };
                }
                catch (Exception e) when (IsTransportError(e, x.Ct)) { reason = TransportReason(e); }

                var failed = status is null or 401 or 402 or 403 or 408 or 429 or >= 500;
                if (!failed)
                {
                    if (judges) cache.Succeeded(connection);
                    if (status is >= 300 and < 400) // following it would send the key wherever it points
                        await Refuse(x, 502, "upstream_redirect", "سرویس به نشانی دیگری ارجاع داد؛ مدیر باید نشانی اتصال را اصلاح کند.");
                    else
                        await RelayAsync(x, response!, connection, connection.ModelMap.GetValueOrDefault(x.Model, x.Model));
                    return;
                }

                if (judges) cache.Failed(connection, status, retryAfter, reason);
                if (cache.Pick(x.Call.Provider, x.Model, x.Device.GroupId, affinity, tried) is { } next)
                {
                    connection = next;
                    continue;
                }

                if (judges) Record(x, connection, status ?? 502, UsageStatus.UpstreamError, false, []);
                if (status is null)
                    await Refuse(x, 502, "upstream_unreachable", "به سرویس هوش مصنوعی وصل نشدیم. کمی بعد دوباره تلاش کنید.", TimeSpan.FromSeconds(5), mayRetry: true);
                else if (status == 402)
                    await Refuse(x, 503, "connection_out_of_credit", "اعتبار حساب‌های API سازمان تمام شده است. به مدیر خبر دهید.");
                else if (status is 401 or 403) // the caller's own key is fine; a 401 would send them to a login page
                    await Refuse(x, 503, "connection_rejected", "سرویس کلید سازمان را نپذیرفت. به مدیر خبر دهید.");
                else
                    await RelayAsync(x, response!, null, null);
                return;
            }
            catch (OperationCanceledException) when (x.Ct.IsCancellationRequested && response is null && judges)
            {
                // Gone while the provider was working on it: the prompt is billed all the same.
                Record(x, connection, 499, UsageStatus.Aborted, true, Unanswered(x));
                throw;
            }
            finally { response?.Dispose(); }
        }
    }

    /// <summary>Anthropic reports an empty balance as a plain 400, which must not look like a bad request.</summary>
    private static async Task<bool> IsOutOfCreditAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > 64 * 1024) return false;
        await response.Content.LoadIntoBufferAsync(ct); // stays readable for the relay
        return (await response.Content.ReadAsStringAsync(ct)).Contains("credit balance is too low", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One attempt without failover (own subscription). Null when an error was already written.</summary>
    private async Task<HttpResponseMessage?> SendOnceAsync(Exchange x, ConnectionEntry? connection)
    {
        var metered = x.Call.Operation == GatewayOperation.Generate;
        try
        {
            var response = await SendAsync(x, connection);
            if ((int)response.StatusCode is < 300 or >= 400) return response;
            response.Dispose();
            await Refuse(x, 502, "upstream_redirect", "سرویس به نشانی دیگری ارجاع داد.");
        }
        catch (Exception e) when (IsTransportError(e, x.Ct))
        {
            log.LogWarning("Subscription upstream failed: {Reason}", (e as HttpRequestException)?.HttpRequestError);
            if (metered) Record(x, null, 502, UsageStatus.UpstreamError, false, []);
            await Refuse(x, 502, "upstream_unreachable", "به سرویس هوش مصنوعی وصل نشدیم. کمی بعد دوباره تلاش کنید.", TimeSpan.FromSeconds(5), mayRetry: true);
        }
        catch (OperationCanceledException) when (metered)
        {
            Record(x, null, 499, UsageStatus.Aborted, true, Unanswered(x));
            throw;
        }
        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(Exchange x, ConnectionEntry? connection)
    {
        var request = x.Context.Request;
        var upstreamModel = connection?.ModelMap.GetValueOrDefault(x.Model);
        var root = connection?.BaseUrl ?? (x.Call.Provider == ProviderKind.Anthropic ? subscriptions.Anthropic : subscriptions.Codex);
        var path = x.Call.Path;
        if (x.Call.Provider == ProviderKind.Gemini) path = path.Replace("{0}", Uri.EscapeDataString(upstreamModel ?? x.Model));

        using var message = new HttpRequestMessage(new HttpMethod(request.Method), root + path + HeaderRules.Query(request, x.HubKey))
        {
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        if (x.Body is { } body)
        {
            // Without this flag a streamed chat completion never says what it used.
            var askForUsage = path.EndsWith("/chat/completions", StringComparison.Ordinal) && x.Info!.Stream;
            message.Content = body.ToContent(x.Info!.Rewrite(body.Memory, upstreamModel, askForUsage));
        }
        HeaderRules.CopyRequest(request, message, x.Call.Mode, x.HubKey);
        if (connection is not null) HeaderRules.SetCredential(message, connection);
        return await http.SendAsync(message, x.Ct);
    }

    /// <summary>Streams the answer through, reading usage on the way.</summary>
    /// <param name="upstreamModel">Null when the answer is not metered.</param>
    private async Task RelayAsync(Exchange x, HttpResponseMessage response, ConnectionEntry? connection, string? upstreamModel)
    {
        var ctx = x.Context;
        var status = (int)response.StatusCode;
        var ok = status < 300;
        var metered = upstreamModel is not null && x.Call.Operation == GatewayOperation.Generate;
        var parser = metered && ok ? UsageParser.For(x.Call.Provider, x.Model, upstreamModel!, x.TextBytes, time.GetUtcNow().UtcDateTime) : null;
        using var meter = parser is null ? null
            : new ResponseMeter(parser, response.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true);

        var outcome = UsageStatus.Aborted;
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            await using var source = Decoded(await response.Content.ReadAsStreamAsync(x.Ct), response, out var decoded);
            HeaderRules.CopyResponse(response, ctx.Response, HeaderRules.RetryAfter(response, time.GetUtcNow()), decoded);
            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await ctx.Response.StartAsync(x.Ct);
            await ctx.Response.Body.FlushAsync(x.Ct);

            while (true)
            {
                int n;
                try { n = await source.ReadAsync(buffer, x.Ct); }
                catch (Exception e) when (IsTransportError(e, x.Ct) || e is InvalidDataException)
                {
                    outcome = UsageStatus.UpstreamError;
                    ctx.Abort(); // a clean end would pass a broken reply off as a whole one
                    return;
                }
                if (n == 0) break;
                meter?.Feed(buffer.AsSpan(0, n));
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), x.Ct);
                await ctx.Response.Body.FlushAsync(x.Ct);
            }
            outcome = ok && parser?.Failed != true ? UsageStatus.Ok : UsageStatus.UpstreamError;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // The client left, or we are shutting down. Leaving this method closes the upstream call too.
            ctx.Abort();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (metered)
            {
                meter?.Finish(outcome != UsageStatus.Aborted && parser?.Failed != true && !ctx.RequestAborted.IsCancellationRequested);
                Record(x, connection, status, outcome, parser is { Complete: false }, parser?.Result() ?? []);
            }
        }
    }

    /// <summary>We ask for identity; some services compress anyway, and then the counts must still be readable.</summary>
    private static Stream Decoded(Stream source, HttpResponseMessage response, out bool decoded)
    {
        var encoding = response.Content.Headers.ContentEncoding.Count == 1 ? response.Content.Headers.ContentEncoding.First().ToLowerInvariant() : "";
        decoded = encoding is "gzip" or "br" or "deflate";
        return encoding switch
        {
            "gzip" => new GZipStream(source, CompressionMode.Decompress),
            "br" => new BrotliStream(source, CompressionMode.Decompress),
            "deflate" => new ZLibStream(source, CompressionMode.Decompress),
            _ => source,
        };
    }

    // ---- usage ----

    private static List<UsagePart> Unanswered(Exchange x) => [new(null, new TokenUsage { Input = x.TextBytes / 4 })];

    /// <summary>One row per model billed; nearly always that is one.</summary>
    private void Record(Exchange x, ConnectionEntry? connection, int httpStatus, UsageStatus status, bool estimated, List<UsagePart> parts)
    {
        if (parts.Count == 0) parts = [new(null, new TokenUsage())];
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var group in parts.GroupBy(p => p.Model ?? x.Model, StringComparer.OrdinalIgnoreCase))
        {
            // Passes are priced one by one: the long-prompt rate depends on the size of each.
            decimal cost = 0;
            var known = true;
            foreach (var p in group)
            {
                var c = limits.Prices.Cost(x.Call.Provider, group.Key, p.Usage, connection?.PriceMultiplier ?? 1m);
                known &= c is not null;
                cost += c ?? 0;
            }
            limits.Record(new UsageRecord
            {
                AtUtc = now, UserId = x.Device.UserId, DeviceId = x.Device.Id, Provider = x.Call.Provider, Mode = x.Call.Mode,
                ConnectionId = connection?.Id, Model = group.Key,
                InputTokens = group.Sum(p => p.Usage.Input), OutputTokens = group.Sum(p => p.Usage.Output),
                CacheReadTokens = group.Sum(p => p.Usage.CacheRead), CacheWriteTokens = group.Sum(p => p.Usage.CacheWrite),
                CostUsd = cost, PriceKnown = known, Estimated = estimated, Status = status, HttpStatus = httpStatus,
                DurationMs = (int)Math.Min(int.MaxValue, x.Clock.ElapsedMilliseconds),
            }, x.Device.GroupId);
        }
    }

    // ---- small helpers ----

    private static string Affinity(Exchange x)
    {
        var h = x.Context.Request.Headers;
        foreach (var name in (string[])["x-claude-code-session-id", "session_id", "session-id"])
            if (h[name].ToString() is { Length: > 0 } id) return id;
        return x.Device.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsTransportError(Exception e, CancellationToken ct) =>
        !ct.IsCancellationRequested && e is (HttpRequestException or IOException or OperationCanceledException);

    private static string TransportReason(Exception e) => e is HttpRequestException h
        ? $"اتصال به سرویس برقرار نشد ({h.HttpRequestError})"
        : "اتصال به سرویس برقرار نشد (Timeout)";

    /// <summary>Path parts taken from the URL go into an upstream URL, so only plain segments are allowed.</summary>
    public static bool IsPlainPath(string path) => PlainPath().IsMatch(path) && !path.Contains("..", StringComparison.Ordinal) && !path.Contains("//", StringComparison.Ordinal);

    [GeneratedRegex(@"^[A-Za-z0-9._@:/-]+$")]
    private static partial Regex PlainPath();
}
