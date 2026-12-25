namespace AgentHub.Core;

/// <summary>Panel-editable settings; stored one row per property (key = property name).</summary>
public sealed class HubSettings
{
    /// <summary>IANA zone used for day/week/month windows.</summary>
    public string TimeZone { get; set; } = "Asia/Tehran";
    /// <summary>"gregorian" or "jalali": which calendar a Month window follows.</summary>
    public string MonthCalendar { get; set; } = "gregorian";
    /// <summary>First day of a Week window.</summary>
    public DayOfWeek WeekStart { get; set; } = DayOfWeek.Saturday;
    /// <summary>Stop a workspace after this many idle minutes. 0 = never.</summary>
    public int IdleStopMinutes { get; set; } = 120;
    /// <summary>Workspaces allowed to run at once. 0 = no cap besides free memory.</summary>
    public int MaxRunningWorkspaces { get; set; } = 0;
    /// <summary>Model requests in flight across the whole hub; more wait in a queue. 0 = no cap.</summary>
    public int GlobalMaxConcurrentRequests { get; set; } = 40;
    /// <summary>How long a request waits for a slot before 429.</summary>
    public int QueueWaitSeconds { get; set; } = 60;
}
