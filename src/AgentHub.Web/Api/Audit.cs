using AgentHub.Core.Data;
using AgentHub.Web.Auth;

namespace AgentHub.Web.Api;

public static class Audit
{
    /// <summary>Adds the entry to the unit of work, so it is saved with the change it describes. Never pass secrets.</summary>
    public static void AddAudit(this HubDbContext db, HttpContext ctx, string action, string detail) =>
        db.AddAudit(ctx, action, detail, ctx.FindMe()?.Id);

    public static void AddAudit(this HubDbContext db, HttpContext? ctx, string action, string detail, int? actorId) =>
        db.Audit.Add(new AuditEntry
        {
            AtUtc = DateTime.UtcNow, ActorUserId = actorId, Action = action,
            Detail = detail.Length > 500 ? detail[..500] : detail, Ip = ctx?.Connection.RemoteIpAddress?.ToString()
        });
}
