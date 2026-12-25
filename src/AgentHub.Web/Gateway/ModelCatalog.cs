using System.Globalization;
using System.Text.Json.Nodes;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;

namespace AgentHub.Web.Gateway;

/// <summary>
/// The model list of the API pool: priced models that some connection serves and no rule forbids for this user.
/// Price patterns with wildcards are not model ids, so they are left out.
/// </summary>
internal sealed class ModelCatalog(HubCache cache, LimitService limits)
{
    public Task WriteAsync(HttpContext ctx, ProviderKind provider, DeviceEntry device, string? single)
    {
        var ids = limits.Prices.Entries
            .Where(p => p.Provider == provider && ModelPattern.IsExact(p.ModelPattern))
            .OrderBy(p => p.Id)
            .Select(p => p.ModelPattern)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(m => cache.CanServe(provider, m, device.GroupId)
                && !limits.IsBlocked(new(device.UserId, device.GroupId, device.Id, provider, AccessMode.ApiPool, m)))
            .ToList();

        if (single is not null)
        {
            var id = ids.Find(m => ModelPattern.SameModel(m, single));
            return id is null
                ? GatewayErrors.WriteAsync(ctx, provider, 404, "model_not_found", $"مدل {single} در دسترس شما نیست.")
                : Json(ctx, Entry(provider, id));
        }

        var list = new JsonArray([.. ids.Select(m => Entry(provider, m))]);
        return Json(ctx, provider switch
        {
            ProviderKind.Anthropic => new JsonObject { ["data"] = list, ["has_more"] = false, ["first_id"] = ids.FirstOrDefault(), ["last_id"] = ids.LastOrDefault() },
            ProviderKind.OpenAI => new JsonObject { ["object"] = "list", ["data"] = list },
            _ => new JsonObject { ["models"] = list },
        });
    }

    private static Task Json(HttpContext ctx, JsonObject body)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return ctx.Response.WriteAsync(body.ToJsonString(), ctx.RequestAborted);
    }

    private static JsonObject Entry(ProviderKind provider, string id) => provider switch
    {
        // The API itself uses the epoch when a release date is unknown.
        ProviderKind.Anthropic => new() { ["type"] = "model", ["id"] = id, ["display_name"] = DisplayName(id), ["created_at"] = "1970-01-01T00:00:00Z" },
        ProviderKind.OpenAI => new() { ["id"] = id, ["object"] = "model", ["created"] = 0, ["owned_by"] = "agenthub" },
        _ => new()
        {
            ["name"] = "models/" + id, ["displayName"] = DisplayName(id),
            ["supportedGenerationMethods"] = new JsonArray("generateContent", "streamGenerateContent", "countTokens"),
        },
    };

    /// <summary>claude-opus-5-6 -> Claude Opus 5.6</summary>
    internal static string DisplayName(string id)
    {
        var name = "";
        var afterNumber = false;
        foreach (var word in id.Split('-', StringSplitOptions.RemoveEmptyEntries))
        {
            var number = word.All(char.IsAsciiDigit);
            name += number && afterNumber ? "." + word : (name == "" ? "" : " ") + CultureInfo.InvariantCulture.TextInfo.ToTitleCase(word);
            afterNumber = number;
        }
        return name;
    }
}
