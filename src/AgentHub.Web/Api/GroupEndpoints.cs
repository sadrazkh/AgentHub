using AgentHub.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

public sealed record GroupBody(string? Name);

public static class GroupEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/groups", (HubDbContext db, CancellationToken ct) =>
            db.Groups.OrderBy(g => g.Name).Select(g => new { g.Id, g.Name, UserCount = g.Users.Count }).ToListAsync(ct));

        api.MapPost("/groups", async (GroupBody body, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var group = new Group { Name = await ValidNameAsync(db, body.Name, 0, ct) };
            db.Groups.Add(group);
            db.AddAudit(ctx, "group.create", $"name={group.Name}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return new { group.Id, group.Name, UserCount = 0 };
        });

        api.MapPut("/groups/{id:int}", async (int id, GroupBody body, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var group = await db.Groups.FindAsync([id], ct) ?? throw ApiException.NotFound();
            group.Name = await ValidNameAsync(db, body.Name, id, ct);
            db.AddAudit(ctx, "group.update", $"id={id} name={group.Name}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return new { group.Id, group.Name, UserCount = await db.Users.CountAsync(u => u.GroupId == id, ct) };
        });

        api.MapDelete("/groups/{id:int}", async (int id, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var group = await db.Groups.FindAsync([id], ct) ?? throw ApiException.NotFound();
            // Clearing the restriction instead would open that connection to everyone.
            if (await db.Connections.Where(c => c.GroupId == id).Select(c => c.Name).FirstOrDefaultAsync(ct) is { } connection)
                throw ApiException.Conflict("group_in_use", $"اتصال «{connection}» فقط برای این گروه است. اول آن را به گروه دیگری بدهید یا حذف کنید.");
            var rules = await db.Limits.Where(l => l.Scope == LimitScope.Group && l.ScopeId == id).ExecuteDeleteAsync(ct);
            db.Groups.Remove(group);
            db.AddAudit(ctx, "group.delete", $"id={id} name={group.Name} limits={rules}");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            await changes.PublishAsync();
            return Results.NoContent();
        });
    }

    private static async Task<string> ValidNameAsync(HubDbContext db, string? name, int ownId, CancellationToken ct)
    {
        name = Check.Text(name, 60, "نام گروه");
        if (await db.Groups.AnyAsync(g => g.Name == name && g.Id != ownId, ct))
            throw ApiException.Conflict("name_taken", "گروهی با این نام وجود دارد.");
        return name;
    }
}
