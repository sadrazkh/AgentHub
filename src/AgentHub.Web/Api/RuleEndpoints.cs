using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

public sealed record LimitBody(LimitScope Scope, int? ScopeId, ProviderKind? Provider, string? ModelPattern, AccessMode? Mode,
    LimitMetric Metric, LimitWindow Window, decimal? Amount, bool? Enabled, string? Note);
public sealed record PriceBody(ProviderKind Provider, string? ModelPattern, decimal InputPerM, decimal OutputPerM, decimal CacheReadPerM,
    decimal CacheWritePerM, decimal CacheWrite1hPerM, bool? Confirmed);

public sealed record UserLimitStates(int UserId, IReadOnlyList<LimitState> States);

/// <summary>Limits and prices.</summary>
public static class RuleEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/limits", (HubDbContext db, CancellationToken ct) =>
            db.Limits.AsNoTracking().OrderBy(l => l.Scope).ThenBy(l => l.ScopeId).ThenBy(l => l.Id).ToListAsync(ct));

        api.MapGet("/limits/states", async (int userId, HubDbContext db, ILimitService limits, CancellationToken ct) =>
            await db.Users.AnyAsync(u => u.Id == userId, ct) ? limits.StatesFor(userId) : throw ApiException.NotFound("این کاربر پیدا نشد."));

        // Everyone at once, for the pages that show all people.
        api.MapGet("/limits/states/all", async (HubDbContext db, ILimitService limits, CancellationToken ct) =>
            (await db.Users.Where(u => u.IsActive).OrderBy(u => u.Id).Select(u => u.Id).ToListAsync(ct))
                .Select(id => new UserLimitStates(id, limits.StatesFor(id))).ToList());

        api.MapPost("/limits", async (LimitBody body, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var rule = new LimitRule { CreatedUtc = DateTime.UtcNow };
            await ApplyAsync(rule, body, db, ct);
            db.Limits.Add(rule);
            db.AddAudit(ctx, "limit.create", Describe(rule));
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return rule;
        });

        api.MapPut("/limits/{id:int}", async (int id, LimitBody body, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var rule = await db.Limits.FindAsync([id], ct) ?? throw ApiException.NotFound();
            await ApplyAsync(rule, body, db, ct);
            db.AddAudit(ctx, "limit.update", $"id={id} {Describe(rule)}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return rule;
        });

        api.MapDelete("/limits/{id:int}", async (int id, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var rule = await db.Limits.FindAsync([id], ct) ?? throw ApiException.NotFound();
            db.Limits.Remove(rule);
            db.AddAudit(ctx, "limit.delete", $"id={id} {Describe(rule)}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return Results.NoContent();
        });

        api.MapGet("/prices", (HubDbContext db, CancellationToken ct) =>
            db.Prices.AsNoTracking().OrderBy(p => p.Provider).ThenBy(p => p.ModelPattern).ToListAsync(ct));

        api.MapPost("/prices", async (PriceBody body, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var price = new ModelPrice();
            Apply(price, body);
            db.Prices.Add(price);
            db.AddAudit(ctx, "price.create", Describe(price));
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return price;
        });

        api.MapPut("/prices/{id:int}", async (int id, PriceBody body, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var price = await db.Prices.FindAsync([id], ct) ?? throw ApiException.NotFound();
            Apply(price, body);
            db.AddAudit(ctx, "price.update", $"id={id} {Describe(price)}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return price;
        });

        api.MapDelete("/prices/{id:int}", async (int id, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var price = await db.Prices.FindAsync([id], ct) ?? throw ApiException.NotFound();
            db.Prices.Remove(price);
            db.AddAudit(ctx, "price.delete", $"id={id} {Describe(price)}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return Results.NoContent();
        });
    }

    private static async Task ApplyAsync(LimitRule rule, LimitBody body, HubDbContext db, CancellationToken ct)
    {
        rule.Scope = Check.Defined(body.Scope, "دامنه");
        rule.ScopeId = rule.Scope == LimitScope.Everyone ? null
            : body.ScopeId ?? throw ApiException.Invalid("required", "مشخص کنید این محدودیت برای چه کسی است.");
        var exists = rule.Scope switch
        {
            LimitScope.Group => await db.Groups.AnyAsync(g => g.Id == rule.ScopeId, ct),
            LimitScope.User => await db.Users.AnyAsync(u => u.Id == rule.ScopeId, ct),
            LimitScope.Device => await db.Devices.AnyAsync(d => d.Id == rule.ScopeId, ct),
            _ => true
        };
        if (!exists) throw ApiException.Invalid("unknown_scope", "گروه، کاربر یا دستگاه انتخاب‌شده وجود ندارد.");
        rule.Provider = Check.Defined(body.Provider, "سرویس");
        rule.Mode = Check.Defined(body.Mode, "نوع دسترسی");
        rule.Metric = Check.Defined(body.Metric, "معیار");
        rule.Window = Check.Defined(body.Window, "بازه");
        rule.ModelPattern = string.IsNullOrWhiteSpace(body.ModelPattern) ? "*" : Check.Text(body.ModelPattern, 200, "الگوی مدل");
        // No default: a missing amount read as 0 would block the model for everyone.
        // The upper bound keeps the stored nano-units inside 64 bits.
        rule.Amount = Check.Range(body.Amount ?? throw ApiException.Invalid("required", "مقدار محدودیت را وارد کنید."), 0m, 9_000_000_000m, "مقدار");
        rule.Enabled = body.Enabled ?? true;
        rule.Note = string.IsNullOrWhiteSpace(body.Note) ? null : Check.Text(body.Note, 300, "یادداشت");
    }

    private static void Apply(ModelPrice price, PriceBody body)
    {
        price.Provider = Check.Defined(body.Provider, "سرویس");
        price.ModelPattern = Check.Text(body.ModelPattern, 200, "الگوی مدل");
        price.InputPerM = Money(body.InputPerM);
        price.OutputPerM = Money(body.OutputPerM);
        price.CacheReadPerM = Money(body.CacheReadPerM);
        price.CacheWritePerM = Money(body.CacheWritePerM);
        price.CacheWrite1hPerM = Money(body.CacheWrite1hPerM);
        price.Confirmed = body.Confirmed ?? true;

        static decimal Money(decimal v) => Check.Range(v, 0m, 100_000m, "قیمت");
    }

    private static string Describe(LimitRule r) =>
        $"scope={r.Scope} scopeId={r.ScopeId} provider={r.Provider} model={r.ModelPattern} mode={r.Mode} metric={r.Metric} window={r.Window} amount={r.Amount:0.####} enabled={r.Enabled}";

    private static string Describe(ModelPrice p) =>
        $"provider={p.Provider} model={p.ModelPattern} in={p.InputPerM:0.####} out={p.OutputPerM:0.####} confirmed={p.Confirmed}";
}
