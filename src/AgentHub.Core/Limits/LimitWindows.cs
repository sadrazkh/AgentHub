using System.Globalization;
using AgentHub.Core.Data;

namespace AgentHub.Core.Limits;

/// <summary>Turns a rule's window into UTC boundaries, following the zone and calendar in the settings.</summary>
public static class LimitWindows
{
    private static readonly PersianCalendar Jalali = new();

    /// <summary>For FiveHours the end is simply five hours ahead; the service works out when room really returns.</summary>
    public static (DateTime StartUtc, DateTime EndUtc) Range(LimitWindow window, DateTime nowUtc, HubSettings settings)
    {
        if (window == LimitWindow.FiveHours) return (nowUtc.AddHours(-5), nowUtc.AddHours(5));

        var zone = Zone(settings.TimeZone);
        var today = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone).Date;
        DateTime start, end;
        switch (window)
        {
            case LimitWindow.Day:
                (start, end) = (today, today.AddDays(1));
                break;
            case LimitWindow.Week:
                start = today.AddDays(-(((int)today.DayOfWeek - (int)settings.WeekStart + 7) % 7));
                end = start.AddDays(7);
                break;
            case LimitWindow.Month when IsJalali(settings):
                start = today.AddDays(1 - Jalali.GetDayOfMonth(today));
                end = Jalali.AddMonths(start, 1);
                break;
            case LimitWindow.Month:
                start = today.AddDays(1 - today.Day);
                end = start.AddMonths(1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(window));
        }
        return (ToUtc(start, zone), ToUtc(end, zone));
    }

    /// <summary>For messages shown to people, e.g. 1405/10/04 13:30.</summary>
    public static string Format(DateTime utc, HubSettings settings)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, Zone(settings.TimeZone));
        return IsJalali(settings)
            ? string.Create(CultureInfo.InvariantCulture, $"{Jalali.GetYear(local):0000}/{Jalali.GetMonth(local):00}/{Jalali.GetDayOfMonth(local):00} {local:HH:mm}")
            : local.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>False falls back to UTC. Happens with a typo, or an image without tzdata.</summary>
    public static bool IsKnownZone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);

    private static bool IsJalali(HubSettings s) => s.MonthCalendar.Equals("jalali", StringComparison.OrdinalIgnoreCase);

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Utc;

    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        // Some zones start summer time at midnight, so that midnight does not exist.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(15);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }
}
