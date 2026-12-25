using System.Data.Common;
using System.Globalization;
using System.Text;
using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

/// <param name="ToUtc">Exclusive.</param>
public sealed record UsageFilter(DateTime FromUtc, DateTime ToUtc, int? UserId = null, int? GroupId = null, int? DeviceId = null,
    ProviderKind? Provider = null, string? Model = null, AccessMode? Mode = null);

public sealed record UsageRow
{
    public int? UserId { get; init; }
    public string? Username { get; init; }
    public string? DisplayName { get; init; }
    public int? DeviceId { get; init; }
    public string? DeviceName { get; init; }
    public int? ConnectionId { get; init; }
    public string? ConnectionName { get; init; }
    public ProviderKind? Provider { get; init; }
    public string? Model { get; init; }
    /// <summary>Set when everything in the row has the same mode.</summary>
    public AccessMode? Mode { get; init; }
    public string? Day { get; init; }
    public long Requests { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public long TotalTokens => InputTokens + OutputTokens + CacheReadTokens + CacheWriteTokens;
    /// <summary>Money spent on API connections.</summary>
    public decimal CostUsd { get; init; }
    /// <summary>What subscription use would have cost at list price. Not money, never added to CostUsd.</summary>
    public decimal SubscriptionEquivalentUsd { get; init; }
    public long UnpricedRequests { get; init; }
    public long EstimatedRequests { get; init; }
}

public sealed record UsageReport(UsageRow Totals, IReadOnlyList<UsageRow> ByUser, IReadOnlyList<UsageRow> ByModel,
    IReadOnlyList<UsageRow> ByUserModel, IReadOnlyList<UsageRow> ByDevice, IReadOnlyList<UsageRow> ByConnection, IReadOnlyList<UsageRow> Daily);

/// <summary>
/// One grouped scan per report, by day and every other dimension, rolled up here (a few rows per person, model
/// and day). Usage rows themselves are never loaded.
/// </summary>
public sealed class UsageReports(HubDbContext db, ISettingsStore settings)
{
    // A call the provider failed uses no quota, so it is not a request here either.
    // Not a request: a failed call that used nothing, and a further model of a request already counted (HttpStatus -1).
    private const string Sums = """
        SUM(HttpStatus <> -1 AND NOT (Status = 2 AND InputTokens + OutputTokens + CacheReadTokens + CacheWriteTokens = 0)), SUM(InputTokens), SUM(OutputTokens), SUM(CacheReadTokens), SUM(CacheWriteTokens),
        SUM(CASE WHEN Mode = 1 THEN CostUsd ELSE 0 END), SUM(CASE WHEN Mode = 2 THEN CostUsd ELSE 0 END),
        SUM(PriceKnown = 0 AND InputTokens + OutputTokens + CacheReadTokens + CacheWriteTokens > 0), SUM(Estimated)
        """;

    private readonly record struct LeafKey(int UserId, int DeviceId, int? ConnectionId, ProviderKind Provider, string Model, AccessMode Mode);
    private sealed record Leaf(LeafKey Key, UsageRow Row)
    {
        public int UserId => Key.UserId;
        public int DeviceId => Key.DeviceId;
        public int? ConnectionId => Key.ConnectionId;
        public ProviderKind Provider => Key.Provider;
        public string Model => Key.Model;
        public AccessMode Mode => Key.Mode;
    }

    /// <summary>
    /// Bounds are ISO times (to is exclusive) or plain dates in the hub's zone (to includes that day).
    /// Default: the current month in the hub's calendar.
    /// </summary>
    public UsageFilter Filter(string? from, string? to)
    {
        var zone = Zone;
        var start = Parse(from, zone, false) ?? MonthStartUtc(DateTime.UtcNow, zone, settings.Current.MonthCalendar);
        var end = Parse(to, zone, true) ?? DateTime.UtcNow.AddMinutes(1);
        if (end <= start) throw ApiException.Invalid("invalid_range", "پایان بازه باید بعد از شروع آن باشد.");
        if (end - start > TimeSpan.FromDays(1100)) throw ApiException.Invalid("invalid_range", "بازهٔ گزارش حداکثر سه سال است.");
        return new UsageFilter(start, end);
    }

    public async Task<UsageReport> BuildAsync(UsageFilter filter, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var found = new Dictionary<LeafKey, UsageRow>();
        var days = new Dictionary<int, UsageRow>();
        await using (var command = Command(filter, DayExpression(filter, Zone) + ", UserId, DeviceId, ConnectionId, Provider, Model, Mode"))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var day = reader.GetInt32(0);
                var key = new LeafKey(reader.GetInt32(1), reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    (ProviderKind)reader.GetInt32(4), reader.GetString(5), (AccessMode)reader.GetInt32(6));
                var sums = ReadSums(reader, 7, new UsageRow());
                found[key] = found.TryGetValue(key, out var leaf) ? Add(leaf, sums) : sums;
                days[day] = Add(days.GetValueOrDefault(day) ?? new UsageRow { Day = DayText(day) }, sums);
            }
        var leaves = found.Select(x => new Leaf(x.Key, x.Value)).ToList();

        var names = await NamesAsync(ct);
        return new UsageReport(
            Add(leaves, new UsageRow()),
            Roll(leaves, l => l.UserId, l => names.User(l.UserId)),
            Roll(leaves, l => (l.Provider, l.Model, l.Mode), l => new UsageRow { Provider = l.Provider, Model = l.Model }),
            Roll(leaves, l => (l.UserId, l.Provider, l.Model, l.Mode), l => names.User(l.UserId) with { Provider = l.Provider, Model = l.Model }),
            Roll(leaves, l => (l.UserId, l.DeviceId), l => names.Device(l.UserId, l.DeviceId)),
            // Subscription use has no connection and forms one row with a null id.
            Roll(leaves, l => l.ConnectionId ?? 0, l => l.ConnectionId is not { } id ? new UsageRow()
                : new UsageRow { ConnectionId = id, ConnectionName = names.Connections.GetValueOrDefault(id), Provider = l.Provider }),
            Daily(filter, days));
    }

    /// <summary>Empty days are included, so a chart shows them as zero instead of skipping them.</summary>
    private List<UsageRow> Daily(UsageFilter filter, Dictionary<int, UsageRow> found)
    {
        var last = filter.ToUtc < DateTime.UtcNow ? filter.ToUtc : DateTime.UtcNow;
        var first = LocalDay(filter.FromUtc, Zone);
        var end = Math.Max(LocalDay(last.AddTicks(-1), Zone), found.Count == 0 ? 0 : found.Keys.Max());
        return Enumerable.Range(first, Math.Max(0, end - first + 1))
            .Select(day => found.GetValueOrDefault(day) ?? new UsageRow { Day = DayText(day) }).ToList();
    }

    public async Task WriteCsvAsync(UsageFilter filter, Stream output, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var names = await NamesAsync(ct);
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 16 * 1024, leaveOpen: true);
        await writer.WriteAsync("day,username,display_name,device,provider,model,requests,input_tokens,output_tokens,cache_read_tokens," +
            "cache_write_tokens,total_tokens,cost_usd,subscription_equivalent_usd,unpriced_requests,estimated_requests\r\n");

        await using var command = Command(filter, DayExpression(filter, Zone) + ", UserId, DeviceId, Provider, Model", orderBy: "1, 2, 3, 4, 5");
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var who = names.Device(reader.GetInt32(1), reader.GetInt32(2));
            var sums = ReadSums(reader, 5, new UsageRow());
            await writer.WriteAsync(string.Create(CultureInfo.InvariantCulture,
                $"{DayText(reader.GetInt32(0))},{Csv(who.Username)},{Csv(who.DisplayName)},{Csv(who.DeviceName)},{(ProviderKind)reader.GetInt32(3)}," +
                $"{Csv(reader.GetString(4))},{sums.Requests},{sums.InputTokens},{sums.OutputTokens},{sums.CacheReadTokens},{sums.CacheWriteTokens}," +
                $"{sums.TotalTokens},{sums.CostUsd:0.#########},{sums.SubscriptionEquivalentUsd:0.#########},{sums.UnpricedRequests},{sums.EstimatedRequests}\r\n"));
        }
        await writer.FlushAsync(ct);
    }

    /// <summary>Quotes a text cell, and stops a spreadsheet from running it as a formula.</summary>
    public static string Csv(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.TrimStart() is ['=' or '+' or '-' or '@', ..] || text[0] is '\t' or '\r' or '\n') text = "'" + text;
        return text.AsSpan().IndexOfAny("\",\r\n;\t'") < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
    }

    // ---- SQL

    private DbCommand Command(UsageFilter f, string groupBy, string? orderBy = null)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        var where = new StringBuilder("AtUtc >= $from AND AtUtc < $to");
        void Param(string name, object value) => command.Parameters.Add(new SqliteParameter(name, value));
        void And(string sql, string name, object? value)
        {
            if (value is null) return;
            where.Append(" AND ").Append(sql);
            Param(name, value);
        }
        Param("$from", f.FromUtc.Ticks);
        Param("$to", f.ToUtc.Ticks);
        And("UserId = $user", "$user", f.UserId);
        And("UserId IN (SELECT Id FROM Users WHERE GroupId = $group)", "$group", f.GroupId);
        And("DeviceId = $device", "$device", f.DeviceId);
        And("Provider = $provider", "$provider", (int?)f.Provider);
        And("Model = $model COLLATE NOCASE", "$model", string.IsNullOrWhiteSpace(f.Model) ? null : f.Model.Trim());
        And("Mode = $mode", "$mode", (int?)f.Mode);
        command.CommandText = $"SELECT {groupBy}, {Sums} FROM Usage WHERE {where} GROUP BY {groupBy}{(orderBy is null ? "" : " ORDER BY " + orderBy)}";
        return command;
    }

    private static UsageRow ReadSums(DbDataReader r, int at, UsageRow row) => row with
    {
        Requests = r.GetInt64(at), InputTokens = r.GetInt64(at + 1), OutputTokens = r.GetInt64(at + 2),
        CacheReadTokens = r.GetInt64(at + 3), CacheWriteTokens = r.GetInt64(at + 4),
        CostUsd = r.GetInt64(at + 5) / 1_000_000_000m, SubscriptionEquivalentUsd = r.GetInt64(at + 6) / 1_000_000_000m,
        UnpricedRequests = r.GetInt64(at + 7), EstimatedRequests = r.GetInt64(at + 8)
    };

    private static List<UsageRow> Roll<TKey>(IEnumerable<Leaf> leaves, Func<Leaf, TKey> key, Func<Leaf, UsageRow> head) =>
        leaves.GroupBy(key).Select(g =>
        {
            var modes = g.Select(l => l.Mode).Distinct().ToList();
            return Add(g, head(g.First()) with { Mode = modes.Count == 1 ? modes[0] : null });
        }).OrderByDescending(r => r.CostUsd).ThenByDescending(r => r.TotalTokens).ToList();

    private static UsageRow Add(IEnumerable<Leaf> leaves, UsageRow row) => leaves.Aggregate(row, (sum, leaf) => Add(sum, leaf.Row));

    private static UsageRow Add(UsageRow row, UsageRow x) => row with
    {
        Requests = row.Requests + x.Requests, InputTokens = row.InputTokens + x.InputTokens, OutputTokens = row.OutputTokens + x.OutputTokens,
        CacheReadTokens = row.CacheReadTokens + x.CacheReadTokens, CacheWriteTokens = row.CacheWriteTokens + x.CacheWriteTokens,
        CostUsd = row.CostUsd + x.CostUsd, SubscriptionEquivalentUsd = row.SubscriptionEquivalentUsd + x.SubscriptionEquivalentUsd,
        UnpricedRequests = row.UnpricedRequests + x.UnpricedRequests, EstimatedRequests = row.EstimatedRequests + x.EstimatedRequests
    };

    // ---- names, including deleted ones

    private sealed record Names(Dictionary<int, Retired.Names> Users, Dictionary<int, string> Devices, Dictionary<int, string> Connections)
    {
        public UsageRow User(int id)
        {
            var u = Users.GetValueOrDefault(id);
            return new UsageRow { UserId = id, Username = u?.Name, DisplayName = u?.DisplayName };
        }
        public UsageRow Device(int userId, int id) => User(userId) with { DeviceId = id, DeviceName = Devices.GetValueOrDefault(id) };
    }

    private async Task<Names> NamesAsync(CancellationToken ct)
    {
        var users = await db.RetiredAsync(Retired.UserPrefix, ct);
        foreach (var u in await db.Users.Select(u => new { u.Id, u.Username, u.DisplayName }).ToListAsync(ct)) users[u.Id] = new(u.Username, u.DisplayName);
        var devices = (await db.RetiredAsync(Retired.DevicePrefix, ct)).ToDictionary(d => d.Key, d => d.Value.Name);
        foreach (var d in await db.Devices.Select(d => new { d.Id, d.Name }).ToListAsync(ct)) devices[d.Id] = d.Name;
        var connections = (await db.RetiredAsync(Retired.ConnectionPrefix, ct)).ToDictionary(c => c.Key, c => c.Value.Name);
        foreach (var c in await db.Connections.Select(c => new { c.Id, c.Name }).ToListAsync(ct)) connections[c.Id] = c.Name;
        return new Names(users, devices, connections);
    }

    // ---- time

    private TimeZoneInfo Zone => TimeZoneInfo.FindSystemTimeZoneById(settings.Current.TimeZone);

    /// <summary>
    /// SQL for the local day number of a row. The zone offset is constant between two clock changes, so the
    /// expression has one branch per offset that occurs in the range (normally just one).
    /// </summary>
    public static string DayExpression(UsageFilter f, TimeZoneInfo zone)
    {
        var sql = new StringBuilder();
        var branches = 0;
        var at = f.FromUtc;
        while (at < f.ToUtc)
        {
            var next = at.AddDays(1) < f.ToUtc ? at.AddDays(1) : f.ToUtc;
            if (zone.GetUtcOffset(at) != zone.GetUtcOffset(next))
            {
                var (low, high) = (at, next); // the change lies in (low, high]
                while (high - low > TimeSpan.FromSeconds(1))
                {
                    var middle = low + (high - low) / 2;
                    if (zone.GetUtcOffset(middle) == zone.GetUtcOffset(at)) low = middle; else high = middle;
                }
                var change = new DateTime(high.Ticks - high.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
                sql.Append(CultureInfo.InvariantCulture, $"WHEN AtUtc < {change.Ticks} THEN {zone.GetUtcOffset(at).Ticks} ");
                branches++;
            }
            at = next;
        }
        var final = zone.GetUtcOffset(f.ToUtc).Ticks.ToString(CultureInfo.InvariantCulture);
        var offset = branches == 0 ? final : $"CASE {sql}ELSE {final} END";
        return $"(AtUtc + {offset}) / {TimeSpan.TicksPerDay}";
    }

    private static int LocalDay(DateTime utc, TimeZoneInfo zone) => (int)((utc.Ticks + zone.GetUtcOffset(utc).Ticks) / TimeSpan.TicksPerDay);
    private static string DayText(int day) => DateOnly.FromDayNumber(day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTime? Parse(string? text, TimeZoneInfo zone, bool isEnd)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day.Year is > 2000 and < 2200)
            return LocalMidnightUtc((isEnd ? day.AddDays(1) : day).ToDateTime(TimeOnly.MinValue), zone);
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            && at.Year is > 2000 and < 2200) return at;
        throw ApiException.Invalid("invalid_date", "تاریخ بازه درست نیست.");
    }

    public static DateTime MonthStartUtc(DateTime utcNow, TimeZoneInfo zone, string calendar)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone);
        Calendar c = calendar == "jalali" ? new PersianCalendar() : new GregorianCalendar();
        return LocalMidnightUtc(c.ToDateTime(c.GetYear(local), c.GetMonth(local), 1, 0, 0, 0, 0), zone);
    }

    private static DateTime LocalMidnightUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // Where the clock jumps forward at midnight, the day starts an hour later.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
