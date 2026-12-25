using AgentHub.Core.Workspaces;
using AgentHub.Web.Workspaces;

namespace AgentHub.Tests.Portal;

public sealed class IdleRulesTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly IdleRules _rules = new();

    /// <summary>Checks once a minute; returns the first minute at which the workspace would be stopped.</summary>
    private int? Run(int minutes, Func<int, double?> cpu, Func<int, int>? open = null, Func<int, DateTime?>? activity = null, int idle = 30, DateTime? startedAt = null)
    {
        for (var m = 0; m <= minutes; m++)
            if (_rules.ShouldStop(new WorkspaceStatus("ali", "running", startedAt ?? Start.AddDays(-1), cpu(m), 100), Start.AddMinutes(m),
                    idle, open?.Invoke(m) ?? 0, activity?.Invoke(m))) return m;
        return null;
    }

    [Fact] public void Quiet_workspace_stops_after_the_idle_time() => Assert.Equal(30, Run(60, _ => 0.5));
    [Fact] public void Unattended_build_is_never_stopped() => Assert.Null(Run(600, _ => 80));
    [Fact] public void A_build_with_pauses_is_not_stopped() => Assert.Null(Run(600, m => m % 8 == 0 ? 60 : 1));
    [Fact] public void After_a_build_ends_it_stops() => Assert.Equal(109, Run(200, m => m < 100 ? 80 : 1));
    [Fact] public void Unknown_cpu_counts_as_busy() => Assert.Null(Run(600, _ => null));
    [Fact] public void Open_connection_keeps_it_and_restarts_the_clock() => Assert.Equal(130, Run(300, _ => 1, open: m => m <= 100 ? 1 : 0));
    [Fact] public void A_forgotten_tab_is_stopped_after_hours() => Assert.Equal(240, Run(600, _ => 1, open: _ => 1));
    [Fact] public void An_open_tab_with_work_is_kept() => Assert.Null(Run(1000, m => m % 200 == 0 ? 60 : 1, open: _ => 1));
    [Fact] public void An_open_tab_with_model_calls_is_kept() => Assert.Null(Run(1000, _ => 1, open: _ => 1, activity: m => Start.AddMinutes(m - m % 200)));
    [Fact] public void Gateway_activity_restarts_the_clock() => Assert.Equal(80, Run(300, _ => 1, activity: m => Start.AddMinutes(Math.Min(m, 50))));
    [Fact] public void A_recent_start_counts() => Assert.Equal(45, Run(300, _ => 1, startedAt: Start.AddMinutes(15)));
    [Fact] public void Zero_minutes_means_never() => Assert.Null(Run(600, _ => 0, idle: 0));
}
