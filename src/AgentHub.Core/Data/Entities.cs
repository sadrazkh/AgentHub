namespace AgentHub.Core.Data;

/// <summary>API family. Decides wire format, usage parsing and auth header.</summary>
public enum ProviderKind { Anthropic = 1, OpenAI = 2, Gemini = 3 }

public enum UserRole { Employee = 0, Admin = 1 }

/// <summary>
/// ApiPool: requests use the organisation's API connections held by the hub.
/// OwnSubscription: the CLI is signed in on that machine by the account owner. The hub forwards the
/// login header untouched, never stores it, and only meters and limits.
/// </summary>
public enum AccessMode { ApiPool = 1, OwnSubscription = 2 }

/// <summary>Where a device key is used.</summary>
public enum DeviceKind { Workspace = 1, Machine = 2 }

public enum LimitScope { Everyone = 0, Group = 1, User = 2, Device = 3 }

public enum LimitMetric { CostUsd = 1, Tokens = 2, Requests = 3 }

public enum LimitWindow { FiveHours = 1, Day = 2, Week = 3, Month = 4 }

public enum UsageStatus { Ok = 1, UpstreamError = 2, Aborted = 3 }

public sealed class User
{
    public int Id { get; set; }
    /// <summary>Lowercase [a-z][a-z0-9-]{1,30}; also names the workspace container and folder. Immutable.</summary>
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; }
    public bool IsActive { get; set; } = true;
    public bool MustChangePassword { get; set; } = true;
    /// <summary>Changes on password change, deactivation or role change; stale cookies are rejected.</summary>
    public string SecurityStamp { get; set; } = "";
    public int FailedLogins { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public int? GroupId { get; set; }
    public Group? Group { get; set; }
    /// <summary>Requests this user may have in flight at once (all devices together).</summary>
    public int MaxConcurrentRequests { get; set; } = 4;
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastLoginUtc { get; set; }
    public Workspace? Workspace { get; set; }
    public List<Device> Devices { get; set; } = [];
}

public sealed class Group
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<User> Users { get; set; } = [];
}

public sealed class Workspace
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    public bool Enabled { get; set; } = true;
    public double CpuLimit { get; set; } = 1.5;
    public int MemoryMb { get; set; } = 3072;
    /// <summary>Fixed per workspace so file ownership survives a server move.</summary>
    public int LinuxUid { get; set; }
    public DateTime? LastActivityUtc { get; set; }
}

/// <summary>A place where CLIs run: the user's workspace, or a machine they own. Holds one hub key.</summary>
public sealed class Device
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    public string Name { get; set; } = "";
    public DeviceKind Kind { get; set; }
    /// <summary>SHA-256 hex of the full key. The key itself is shown once.</summary>
    public string KeyHash { get; set; } = "";
    /// <summary>First characters, for recognising a key in the UI.</summary>
    public string KeyPrefix { get; set; } = "";
    /// <summary>Workspace keys only: encrypted copy so the runner can write it into the container.</summary>
    public string? KeyEncrypted { get; set; }
    public bool AllowApiPool { get; set; } = true;
    public bool AllowOwnSubscription { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
}

/// <summary>An API credential bought by the organisation (first-party or third-party endpoint).</summary>
public sealed class ApiConnection
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public ProviderKind Provider { get; set; }
    /// <summary>Origin plus optional path, without the /v1 suffix. E.g. https://api.anthropic.com</summary>
    public string BaseUrl { get; set; } = "";
    public string KeyEncrypted { get; set; } = "";
    public string KeyHint { get; set; } = "";
    /// <summary>Lower is tried first; equal priorities share load.</summary>
    public int Priority { get; set; } = 100;
    public bool Enabled { get; set; } = true;
    /// <summary>Comma separated globs of models it serves. "*" = all.</summary>
    public string ModelPatterns { get; set; } = "*";
    /// <summary>JSON object: requested model id -> model id sent upstream.</summary>
    public string ModelMapJson { get; set; } = "{}";
    /// <summary>Restrict to one group; null = everyone.</summary>
    public int? GroupId { get; set; }
    /// <summary>Multiplier on list price, for resellers. 1 = list price.</summary>
    public decimal PriceMultiplier { get; set; } = 1m;
    public DateTime? CooldownUntilUtc { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastErrorUtc { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>All enabled rules that match a request must have room. Amount 0 blocks the model.</summary>
public sealed class LimitRule
{
    public int Id { get; set; }
    public LimitScope Scope { get; set; }
    /// <summary>Group, user or device id. Null for Everyone. An Everyone/Group rule applies to EACH user separately.</summary>
    public int? ScopeId { get; set; }
    /// <summary>Null = any provider.</summary>
    public ProviderKind? Provider { get; set; }
    /// <summary>Glob on the requested model id, case-insensitive. "*" = all models summed together.</summary>
    public string ModelPattern { get; set; } = "*";
    /// <summary>Null = both modes.</summary>
    public AccessMode? Mode { get; set; }
    public LimitMetric Metric { get; set; }
    public LimitWindow Window { get; set; }
    public decimal Amount { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Note { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>USD per million tokens. First match by longest pattern wins.</summary>
public sealed class ModelPrice
{
    public int Id { get; set; }
    public ProviderKind Provider { get; set; }
    public string ModelPattern { get; set; } = "";
    public decimal InputPerM { get; set; }
    public decimal OutputPerM { get; set; }
    public decimal CacheReadPerM { get; set; }
    /// <summary>Default (5 minute) cache write.</summary>
    public decimal CacheWritePerM { get; set; }
    public decimal CacheWrite1hPerM { get; set; }
    /// <summary>False for a seeded price nobody has confirmed; the UI flags it.</summary>
    public bool Confirmed { get; set; }
}

/// <summary>One upstream request. Never holds prompts or replies.</summary>
public sealed class UsageRecord
{
    public long Id { get; set; }
    public DateTime AtUtc { get; set; }
    public int UserId { get; set; }
    public int DeviceId { get; set; }
    public ProviderKind Provider { get; set; }
    public AccessMode Mode { get; set; }
    public int? ConnectionId { get; set; }
    public string Model { get; set; } = "";
    /// <summary>Uncached input tokens.</summary>
    public long InputTokens { get; set; }
    /// <summary>Includes reasoning tokens.</summary>
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public long CacheWriteTokens { get; set; }
    /// <summary>For OwnSubscription this is the list-price equivalent, not money spent.</summary>
    public decimal CostUsd { get; set; }
    public bool PriceKnown { get; set; }
    /// <summary>True when the stream ended before the provider reported final usage.</summary>
    public bool Estimated { get; set; }
    public UsageStatus Status { get; set; }
    public int HttpStatus { get; set; }
    public int DurationMs { get; set; }
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTime AtUtc { get; set; }
    public int? ActorUserId { get; set; }
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? Ip { get; set; }
}

/// <summary>Key/value settings editable from the panel. See <see cref="HubSettings"/>.</summary>
public sealed class Setting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
