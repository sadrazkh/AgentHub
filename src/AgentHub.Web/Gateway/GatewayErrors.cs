using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;

namespace AgentHub.Web.Gateway;

/// <summary>The hub's own refusals, in the JSON shape each provider's client understands.</summary>
internal static class GatewayErrors
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task WriteAsync(HttpContext ctx, ProviderKind provider, int status, string code, string message,
        TimeSpan? retryAfter = null, bool mayRetry = false, DateTime? resetsAtUtc = null)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["x-agenthub-error"] = code; // tells a hub refusal from the provider's
        if (!mayRetry) ctx.Response.Headers["x-should-retry"] = "false";
        if (retryAfter is { } wait) ctx.Response.Headers.RetryAfter = Seconds(wait);
        if (HttpMethods.IsHead(ctx.Request.Method)) return;

        var error = new JsonObject { ["message"] = message };
        JsonObject body;
        if (provider == ProviderKind.Gemini)
        {
            error["code"] = status;
            error["status"] = GeminiStatus(status);
            error["details"] = new JsonArray(new JsonObject
            {
                ["@type"] = "type.googleapis.com/google.rpc.ErrorInfo", ["reason"] = code, ["domain"] = "agenthub",
            });
            body = new() { ["error"] = error };
        }
        else
        {
            error["type"] = provider == ProviderKind.Anthropic ? AnthropicType(status) : OpenAiType(status);
            error["code"] = code;
            body = provider == ProviderKind.Anthropic ? new() { ["type"] = "error", ["error"] = error } : new() { ["error"] = error };
        }
        if (resetsAtUtc is { } reset) error["resets_at"] = reset;
        await ctx.Response.WriteAsync(body.ToJsonString(Json), ctx.RequestAborted);
    }

    public static Task WriteLimitAsync(HttpContext ctx, ProviderKind provider, LimitDecision d, string model, HubSettings settings, DateTime nowUtc)
    {
        var rule = d.Rule!;
        switch (d.Reason)
        {
            case "model_blocked":
                return WriteAsync(ctx, provider, 403, "model_blocked", $"مدل {model} برای شما بسته است. برای باز شدن به مدیر بگویید.");
            case "price_unknown":
                return WriteAsync(ctx, provider, 403, "price_unknown",
                    $"برای مدل {model} قیمتی ثبت نشده و چون سقف هزینه دارید، اجازهٔ استفاده ندارد. مدیر باید قیمت آن را وارد کند.");
            default:
                var what = rule.Metric switch
                {
                    LimitMetric.CostUsd => FormattableString.Invariant($"{rule.Amount:0.####} دلار"),
                    LimitMetric.Tokens => FormattableString.Invariant($"{rule.Amount:#,0} توکن"),
                    _ => FormattableString.Invariant($"{rule.Amount:#,0} درخواست"),
                };
                var window = rule.Window switch
                {
                    LimitWindow.FiveHours => "هر ۵ ساعت", LimitWindow.Day => "روزانه", LimitWindow.Week => "هفتگی", _ => "ماهانه",
                };
                var models = rule.ModelPattern == "*" ? "همهٔ مدل‌ها" : rule.ModelPattern;
                return WriteAsync(ctx, provider, 429, "limit_reached",
                    $"سقف مصرف شما پر شده است: {what}، {window}، برای {models}. دوباره باز می‌شود: {LimitWindows.Format(rule.ResetsAtUtc, settings)}",
                    rule.ResetsAtUtc - nowUtc, resetsAtUtc: rule.ResetsAtUtc);
        }
    }

    /// <summary>Whole seconds, at least one: clients do not read dates or fractions here.</summary>
    public static string Seconds(TimeSpan wait) => ((long)Math.Max(1, Math.Ceiling(wait.TotalSeconds))).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string AnthropicType(int status) => status switch
    {
        401 => "authentication_error", 403 => "permission_error", 404 => "not_found_error", 413 => "request_too_large",
        429 => "rate_limit_error", >= 500 => "api_error", _ => "invalid_request_error",
    };

    private static string OpenAiType(int status) => status switch
    {
        429 => "rate_limit_error", >= 500 => "server_error", _ => "invalid_request_error",
    };

    private static string GeminiStatus(int status) => status switch
    {
        401 => "UNAUTHENTICATED", 403 => "PERMISSION_DENIED", 404 => "NOT_FOUND", 429 => "RESOURCE_EXHAUSTED",
        503 => "UNAVAILABLE", >= 500 => "INTERNAL", _ => "INVALID_ARGUMENT",
    };
}
