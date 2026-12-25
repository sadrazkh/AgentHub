using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using AgentHub.Core.Data;
using AgentHub.Core.Security;
using AgentHub.Web.Gateway;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

public sealed record ConnectionBody(string? Name, ProviderKind Provider, string? BaseUrl, string? ApiKey, int? Priority, bool? Enabled,
    string? ModelPatterns, Dictionary<string, string>? ModelMap, int? GroupId, decimal? PriceMultiplier);
public sealed record ConnectionDto(int Id, string Name, ProviderKind Provider, string BaseUrl, string KeyHint, int Priority, bool Enabled,
    string ModelPatterns, Dictionary<string, string> ModelMap, int? GroupId, decimal PriceMultiplier,
    DateTime? CooldownUntilUtc, string? LastError, DateTime? LastErrorUtc);
public sealed record ConnectionTestResult(bool Ok, int Status, string Message, long LatencyMs);

public static class ConnectionEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/connections", async (HubDbContext db, CancellationToken ct) =>
            (await db.Connections.AsNoTracking().OrderBy(c => c.Provider).ThenBy(c => c.Priority).ThenBy(c => c.Id).ToListAsync(ct)).Select(ToDto).ToList());

        api.MapPost("/connections", async (ConnectionBody body, HttpContext ctx, HubDbContext db, SecretBox box, HubChanges changes, CancellationToken ct) =>
        {
            var c = new ApiConnection { CreatedUtc = DateTime.UtcNow };
            await ApplyAsync(c, body, db, box, ct);
            db.Connections.Add(c);
            db.AddAudit(ctx, "connection.create", Describe(c));
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return ToDto(c);
        });

        api.MapPut("/connections/{id:int}", async (int id, ConnectionBody body, HttpContext ctx, HubDbContext db, SecretBox box, HubChanges changes, CancellationToken ct) =>
        {
            var c = await FindAsync(db, id, ct);
            await ApplyAsync(c, body, db, box, ct);
            db.AddAudit(ctx, "connection.update", $"id={id} {Describe(c)} keyChanged={!string.IsNullOrWhiteSpace(body.ApiKey)}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return ToDto(c);
        });

        api.MapDelete("/connections/{id:int}", async (int id, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var c = await FindAsync(db, id, ct);
            db.Retire(Retired.ConnectionPrefix, id, c.Name);
            db.Connections.Remove(c);
            db.AddAudit(ctx, "connection.delete", $"id={id} name={c.Name}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return Results.NoContent();
        });

        api.MapPost("/connections/{id:int}/test", async (int id, HttpContext ctx, HubDbContext db, SecretBox box, ConnectionTester tester, CancellationToken ct) =>
        {
            var c = await FindAsync(db, id, ct);
            var result = await tester.TestAsync(c.Provider, c.BaseUrl, box.Decrypt(c.KeyEncrypted), ct);
            db.AddAudit(ctx, "connection.test", $"id={id} name={c.Name} status={result.Status}");
            await db.SaveChangesAsync(ct);
            return result;
        });
    }

    private static async Task ApplyAsync(ApiConnection c, ConnectionBody body, HubDbContext db, SecretBox box, CancellationToken ct)
    {
        c.Name = Check.Text(body.Name, 80, "نام اتصال");
        c.Provider = Check.Defined(body.Provider, "نوع سرویس");
        await Check.GroupAsync(db, body.GroupId, ct);
        c.GroupId = body.GroupId;

        var url = Check.Text(body.BaseUrl, 300, "نشانی سرویس").TrimEnd('/');
        if (url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) url = url[..^3];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw ApiException.Invalid("invalid_url", "نشانی سرویس باید با https:// یا http:// شروع شود و پارامتر نداشته باشد.");

        var newKey = string.IsNullOrWhiteSpace(body.ApiKey) ? null : body.ApiKey.Trim();
        if (newKey is null && c.KeyEncrypted == "") throw ApiException.Invalid("required", "کلید API را وارد کنید.");
        // Otherwise a borrowed admin session could read a stored key by pointing it at another server.
        if (newKey is null && new Uri(c.BaseUrl).GetLeftPart(UriPartial.Authority) != uri.GetLeftPart(UriPartial.Authority))
            throw ApiException.Invalid("api_key_required", "با عوض شدن نشانی سرویس، کلید API را هم دوباره وارد کنید.");
        if (newKey is not null)
        {
            if (newKey.Length > 4000 || newKey.Any(ch => ch is < '!' or > '~'))
                throw ApiException.Invalid("invalid_key", "کلید API نویسهٔ نامعتبر دارد. دوباره کپی‌اش کنید.");
            c.KeyEncrypted = box.Encrypt(newKey);
            c.KeyHint = newKey.Length >= 12 ? "…" + newKey[^4..] : "…";
        }
        if (HubCache.IsPersonalLogin(uri) || (newKey is not null && HubCache.IsPersonalLogin(newKey)))
            throw ApiException.Invalid("personal_login", "این کلید یا نشانی، ورود شخصی یک اشتراک است و نباید مشترک شود. برای همکاران کلید API بگذارید؛ اشتراک خودتان را از بخش دستگاه‌ها وصل کنید.");
        // Saving is also how an admin ends a pause.
        (c.CooldownUntilUtc, c.LastError, c.LastErrorUtc) = (null, null, null);
        c.BaseUrl = url;

        c.Priority = Check.Range(body.Priority ?? 100, 0, 10_000, "اولویت");
        c.Enabled = body.Enabled ?? true;
        c.ModelPatterns = string.IsNullOrWhiteSpace(body.ModelPatterns) ? "*" : Check.Text(body.ModelPatterns, 2000, "الگوی مدل‌ها");
        var map = body.ModelMap ?? [];
        if (map.Any(m => string.IsNullOrWhiteSpace(m.Key) || string.IsNullOrWhiteSpace(m.Value)))
            throw ApiException.Invalid("invalid_model_map", "در نگاشت مدل‌ها نام خالی وجود دارد.");
        c.ModelMapJson = JsonSerializer.Serialize(map.ToDictionary(m => m.Key.Trim(), m => m.Value.Trim()));
        c.PriceMultiplier = Check.Range(body.PriceMultiplier ?? 1m, 0m, 1000m, "ضریب قیمت");
    }

    private static string Describe(ApiConnection c) =>
        $"name={c.Name} provider={c.Provider} url={c.BaseUrl} enabled={c.Enabled} priority={c.Priority} group={c.GroupId} multiplier={c.PriceMultiplier:0.####}";

    private static async Task<ApiConnection> FindAsync(HubDbContext db, int id, CancellationToken ct) =>
        await db.Connections.FindAsync([id], ct) ?? throw ApiException.NotFound("این اتصال پیدا نشد.");

    private static ConnectionDto ToDto(ApiConnection c) => new(c.Id, c.Name, c.Provider, c.BaseUrl, c.KeyHint, c.Priority, c.Enabled,
        c.ModelPatterns, JsonSerializer.Deserialize<Dictionary<string, string>>(c.ModelMapJson) ?? [], c.GroupId, c.PriceMultiplier,
        c.CooldownUntilUtc, c.LastError, c.LastErrorUtc);
}

/// <summary>Lists models on a connection: proves address and key without a paid call.</summary>
public sealed class ConnectionTester : IDisposable
{
    // No redirects: the key must not follow one to another host.
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(10)
    }) { Timeout = TimeSpan.FromSeconds(20) };

    public async Task<ConnectionTestResult> TestAsync(ProviderKind provider, string baseUrl, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + (provider == ProviderKind.Gemini ? "/v1beta/models" : "/v1/models"));
        switch (provider)
        {
            case ProviderKind.Anthropic:
                request.Headers.Add("x-api-key", key);
                request.Headers.Add("anthropic-version", "2023-06-01");
                break;
            case ProviderKind.OpenAI:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                break;
            case ProviderKind.Gemini:
                request.Headers.Add("x-goog-api-key", key);
                break;
        }

        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            return new(response.IsSuccessStatusCode, status, status switch
            {
                >= 200 and < 300 => "اتصال برقرار است و کلید پذیرفته شد.",
                401 or 403 => "سرویس پاسخ داد، ولی کلید را نپذیرفت.",
                404 => "سرویس پاسخ داد، ولی فهرست مدل ندارد. نشانی را بررسی کنید؛ بعضی واسطه‌ها این فهرست را ارائه نمی‌کنند.",
                429 => "سرویس پاسخ داد، ولی فعلاً به سقف درخواست رسیده است.",
                >= 300 and < 400 => "سرویس به نشانی دیگری ارجاع داد. نشانی نهایی را وارد کنید.",
                _ => $"سرویس خطای {status} برگرداند."
            }, watch.ElapsedMilliseconds);
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new(false, 0, e is TaskCanceledException ? "سرویس در زمان مجاز پاسخ نداد." : "به این نشانی وصل نشدیم. نشانی و دسترسی شبکهٔ سرور را بررسی کنید.",
                watch.ElapsedMilliseconds);
        }
    }

    public void Dispose() => _http.Dispose();
}
