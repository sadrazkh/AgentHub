using AgentHub.Core.Data;

namespace AgentHub.Core.Limits;

public sealed record LimitSubject(int UserId, int? GroupId, int DeviceId, ProviderKind Provider, AccessMode Mode, string Model);

/// <summary>How one rule stands for one user right now.</summary>
public sealed record LimitState(
    int RuleId, LimitScope Scope, ProviderKind? Provider, string ModelPattern, AccessMode? Mode,
    LimitMetric Metric, LimitWindow Window, decimal Amount, decimal Used, DateTime WindowStartUtc, DateTime ResetsAtUtc);

/// <param name="Reason">limit_reached | model_blocked | price_unknown</param>
public sealed record LimitDecision(bool Allowed, string? Reason, LimitState? Rule);

public interface ILimitService
{
    /// <summary>Checks every matching rule against recorded usage. A USD rule on a model without a price is refused.</summary>
    LimitDecision Check(LimitSubject subject);
    /// <summary>All rules that apply to this user, with current use (for the panel).</summary>
    IReadOnlyList<LimitState> StatesFor(int userId);
    /// <summary>Counts a finished request at once and queues its row for the database.</summary>
    void Record(UsageRecord record, int? groupId);
    /// <summary>Call after limits, prices, users or groups change.</summary>
    Task ReloadRulesAsync(CancellationToken ct = default);
}

/// <summary>Last sign of life per user; the idle stopper reads it.</summary>
public interface IActivityTracker
{
    void Touch(int userId);
    /// <summary>Held while a request or socket is open.</summary>
    IDisposable Open(int userId);
    DateTime? LastActivityUtc(int userId);
}

public interface ISettingsStore
{
    /// <summary>Cached snapshot.</summary>
    HubSettings Current { get; }
    Task SaveAsync(HubSettings settings, CancellationToken ct);
}
