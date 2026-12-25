using AgentHub.Core.Data;

namespace AgentHub.Web.Api;

public static class UsageEndpoints
{
    /// <summary>Query string of both reports.</summary>
    public sealed record Query(string? From, string? To, int? UserId, int? GroupId, int? DeviceId, ProviderKind? Provider, string? Model, AccessMode? Mode);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/usage", ([AsParameters] Query q, UsageReports reports, ReportCache cache, CancellationToken ct) => cache.GetAsync(ToFilter(q, reports), ct));

        api.MapGet("/usage/export.csv", async ([AsParameters] Query q, HttpContext ctx, UsageReports reports, CancellationToken ct) =>
        {
            var filter = ToFilter(q, reports);
            ctx.Response.ContentType = "text/csv; charset=utf-8";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"agenthub-usage-{DateTime.UtcNow:yyyyMMdd}.csv\"";
            await reports.WriteCsvAsync(filter, ctx.Response.Body, ct);
        });
    }

    private static UsageFilter ToFilter(Query q, UsageReports reports) => reports.Filter(q.From, q.To) with
    {
        UserId = q.UserId, GroupId = q.GroupId, DeviceId = q.DeviceId,
        Provider = Check.Defined(q.Provider, "سرویس"), Model = q.Model, Mode = Check.Defined(q.Mode, "نوع دسترسی")
    };
}
