using AgentHub.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

/// <summary>Small input checks with Persian messages.</summary>
public static class Check
{
    public static string Text(string? value, int max, string label)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value)) throw ApiException.Invalid("required", $"{label} را وارد کنید.");
        if (value.Length > max) throw ApiException.Invalid("too_long", $"{label} نباید بیشتر از {max} نویسه باشد.");
        return value;
    }

    public static T Defined<T>(T value, string label) where T : struct, Enum =>
        Enum.IsDefined(value) ? value : throw ApiException.Invalid("invalid_value", $"مقدار «{label}» درست نیست.");

    public static T? Defined<T>(T? value, string label) where T : struct, Enum => value is { } v ? Defined(v, label) : null;

    public static T Range<T>(T value, T min, T max, string label) where T : IComparable<T> =>
        value.CompareTo(min) >= 0 && value.CompareTo(max) <= 0 ? value
            : throw ApiException.Invalid("out_of_range", $"{label} باید بین {min} و {max} باشد.");

    public static async Task GroupAsync(HubDbContext db, int? groupId, CancellationToken ct)
    {
        if (groupId is { } id && !await db.Groups.AnyAsync(g => g.Id == id, ct))
            throw ApiException.Invalid("unknown_group", "این گروه وجود ندارد.");
    }
}
