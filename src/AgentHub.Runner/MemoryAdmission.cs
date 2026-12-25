namespace AgentHub.Runner;

public sealed record RunningMemory(int LimitMb, int UsedMb);

public static class MemoryAdmission
{
    /// <summary>
    /// True when a workspace with this limit may start.
    /// The host's available memory already has what running workspaces really use taken out, so their limits are
    /// not added up: ten idle workspaces of 3 GB would otherwise block a 16 GB server that is almost empty.
    /// They can still grow, and one that started a moment ago has used nothing yet, so a share of what each may
    /// still claim is held back. The new workspace counts with its whole limit.
    /// </summary>
    public static bool Fits(int availableMb, int newLimitMb, IEnumerable<RunningMemory> running, int reserveMb, double growthFactor)
    {
        var growth = running.Sum(w => Math.Max(0, w.LimitMb - w.UsedMb)) * Math.Clamp(growthFactor, 0, 1);
        return availableMb - growth - newLimitMb >= reserveMb;
    }
}
