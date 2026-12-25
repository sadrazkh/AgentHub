using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;

namespace AgentHub.Web.Gateway;

/// <summary>Sending a request on, and what a failure says about the connection.</summary>
internal sealed partial class GatewayHandler
{
    private async Task ForwardAsync(Exchange x)
    {
        x.Clock.Start();
        if (x.Call.Mode == AccessMode.OwnSubscription)
        {
            using var response = await SendOnceAsync(x);
            if (response is not null) await RelayAsync(x, response, null, x.Model);
            return;
        }

        // Counting has rate limits of its own, so its failures say nothing about the connection.
        var judges = x.Call.Operation == GatewayOperation.Generate;
        var tried = new List<int>();
        var suspects = new List<(ConnectionEntry Connection, int? Status, string Reason)>();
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
                var connected = true;
                try
                {
                    response = await SendAsync(x, connection);
                    status = await StatusAsync(response, x.Call.Provider, x.Ct);
                    retryAfter = HeaderRules.RetryAfter(response, time.GetUtcNow());
                    reason = status switch
                    {
                        401 or 403 => $"سرویس کلید این اتصال را نپذیرفت (HTTP {status})",
                        402 => "اعتبار این حساب API تمام شده است",
                        429 => "سقف نرخ یا اعتبار این اتصال پر شده است (HTTP 429)",
                        _ => $"خطای سرویس (HTTP {status})",
                    };
                }
                catch (Exception e) when (IsUnsendable(e, x.Ct))
                {
                    await RefuseUnsendableAsync(x, e);
                    return;
                }
                catch (Exception e) when (IsTransportError(e, x.Ct))
                {
                    connected = !IsConnectFailure(e);
                    reason = connected ? "ارتباط با سرویس پیش از پاسخ قطع شد" : TransportReason(e);
                }

                var failed = status is null or 401 or 402 or 403 or 408 or 429 or >= 500;
                if (!failed)
                {
                    if (judges)
                    {
                        cache.Succeeded(connection, x.Model, status < 300);
                        foreach (var s in suspects)
                            if (status < 300) cache.PauseModel(s.Connection, x.Model, s.Status, null, s.Reason);
                            else cache.Note(s.Connection, x.Model, s.Reason);
                    }
                    if (status is >= 300 and < 400) // following it would send the key wherever it points
                        await Refuse(x, 502, "upstream_redirect", "سرویس به نشانی دیگری ارجاع داد؛ مدیر باید نشانی اتصال را اصلاح کند.");
                    else
                        await RelayAsync(x, response!, connection, connection.Upstream(x.Model));
                    return;
                }

                if (judges)
                {
                    if (status is 401 or 402 || !connected) cache.Pause(connection, status, reason);
                    else if (status == 429 && retryAfter is not null) cache.PauseModel(connection, x.Model, status, retryAfter, reason);
                    // The request itself may be what breaks the service. It is the connection's fault only if another one can answer.
                    else suspects.Add((connection, status, reason));
                }
                if (cache.Pick(x.Call.Provider, x.Model, x.Device.GroupId, affinity, tried) is { } next)
                {
                    connection = next;
                    continue;
                }

                foreach (var s in suspects) cache.Note(s.Connection, x.Model, s.Reason);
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

    /// <summary>
    /// The HTTP status, except that Anthropic reports an empty balance and Google a wrong key as a plain 400, which
    /// must not look like a bad request. Error texts can repeat what the caller sent, so only their fixed place counts.
    /// </summary>
    private static async Task<int> StatusAsync(HttpResponseMessage response, ProviderKind provider, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status != 400 || provider == ProviderKind.OpenAI || response.Content.Headers.ContentLength > 64 * 1024) return status;
        await response.Content.LoadIntoBufferAsync(ct); // stays readable for the relay
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var error = json.RootElement.GetProperty("error");
            if (provider == ProviderKind.Anthropic)
                return error.GetProperty("message").GetString()!.StartsWith("Your credit balance is too low", StringComparison.OrdinalIgnoreCase) ? 402 : status;
            foreach (var detail in error.GetProperty("details").EnumerateArray())
                if (detail.TryGetProperty("reason", out var reason) && reason.ValueEquals("API_KEY_INVALID")) return 401;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or NullReferenceException) { }
        return status;
    }

    /// <summary>One attempt without failover (own subscription). Null when an error was already written.</summary>
    private async Task<HttpResponseMessage?> SendOnceAsync(Exchange x)
    {
        var metered = x.Call.Operation == GatewayOperation.Generate;
        try
        {
            var response = await SendAsync(x, null);
            if ((int)response.StatusCode is < 300 or >= 400) return response;
            response.Dispose();
            await Refuse(x, 502, "upstream_redirect", "سرویس به نشانی دیگری ارجاع داد.");
        }
        catch (Exception e) when (IsUnsendable(e, x.Ct)) { await RefuseUnsendableAsync(x, e); }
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

        using var message = new HttpRequestMessage(new HttpMethod(request.Method), root + path + HeaderRules.Query(request, x.Call.Provider, x.HubKey))
        {
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        if (x.Body is { } body)
        {
            // Without this flag a streamed chat completion never says what it used.
            var askForUsage = path.EndsWith("/chat/completions", StringComparison.Ordinal) && x.Info!.Stream;
            var inBody = upstreamModel is not null && x.Info!.Model?.StartsWith("models/", StringComparison.Ordinal) == true ? "models/" + upstreamModel : upstreamModel;
            message.Content = body.ToContent(x.Info!.Rewrite(body.Bytes, inBody, askForUsage));
        }
        HeaderRules.CopyRequest(request, message, x.Call.Provider, x.Call.Mode, x.HubKey);
        if (connection is not null) HeaderRules.SetCredential(message, connection);
        return await http.SendAsync(message, x.Ct);
    }

    private static string Affinity(Exchange x)
    {
        var h = x.Context.Request.Headers;
        foreach (var name in (string[])["x-claude-code-session-id", "session_id", "session-id"])
            if (h[name].ToString() is { Length: > 0 } id) return id;
        return x.Device.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // ---- kinds of failure ----

    private static bool IsTransportError(Exception e, CancellationToken ct) =>
        !ct.IsCancellationRequested && e is (HttpRequestException or IOException or OperationCanceledException);

    /// <summary>HttpClient would not send this request at all; no connection is to blame.</summary>
    private static bool IsUnsendable(Exception e, CancellationToken ct) => !ct.IsCancellationRequested && e switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.Unknown, InnerException: null } => true,
        UriFormatException => true,
        _ => false,
    };

    private Task RefuseUnsendableAsync(Exchange x, Exception e)
    {
        log.LogWarning("A request could not be sent: {Type}", e.GetType().Name);
        return Refuse(x, 400, "request_not_sendable", "این درخواست قابل ارسال به سرویس نیست؛ سرآیندها یا نشانی آن نادرست است.");
    }

    /// <summary>
    /// DNS, connect, TLS or connect timeout. A connection that broke later may have been broken by the request, for
    /// example by one that is too large for the service.
    /// </summary>
    private static bool IsConnectFailure(Exception e) => e switch
    {
        HttpRequestException h => h.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError or HttpRequestError.VersionNegotiationError
            || h.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused } or AuthenticationException,
        OperationCanceledException => true, // only the connect has a timeout
        _ => false,
    };

    private static string TransportReason(Exception e) => e is HttpRequestException h
        ? $"اتصال به سرویس برقرار نشد ({h.HttpRequestError})"
        : "اتصال به سرویس برقرار نشد (Timeout)";
}
