using System.Globalization;
using AgentHub.Core.Workspaces;

namespace AgentHub.Runner;

public interface IHostProbe
{
    int CpuCount { get; }
    int MemoryAvailableMb();
    Task<HostStatus> ReadAsync(CancellationToken ct);
}

/// <summary>/proc/stat and /proc/meminfo show the host's numbers inside a container too.</summary>
public sealed class HostProbe(RunnerOptions options, TimeProvider time) : IHostProbe
{
    private static readonly TimeSpan MinWindow = TimeSpan.FromMilliseconds(500);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (CpuTimes Times, long At)? _last;
    private double _percent;
    private int _cpus;

    public int CpuCount => _cpus > 0 ? _cpus : _cpus = CountCpus(File.ReadLines("/proc/stat"));

    public int MemoryAvailableMb() => ParseMemory(File.ReadLines("/proc/meminfo")).AvailableMb;

    public async Task<HostStatus> ReadAsync(CancellationToken ct)
    {
        var cpu = await CpuPercentAsync(ct);
        var (total, available) = ParseMemory(await File.ReadAllLinesAsync("/proc/meminfo", ct));
        var disk = new DriveInfo(options.WorkspacesDir);
        return new HostStatus(CpuCount, cpu, total, available, Gb(disk.TotalSize), Gb(disk.AvailableFreeSpace));
    }

    /// <summary>Load since the previous call. The first call, with nothing to compare to, takes one short sample.</summary>
    private async Task<double> CpuPercentAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_last is { } last && time.GetElapsedTime(last.At) < MinWindow) return _percent;
            if (_last is null)
            {
                _last = (ReadCpu(), time.GetTimestamp());
                await Task.Delay(MinWindow, time, ct);
            }
            var now = ReadCpu();
            _percent = Percent(_last.Value.Times, now);
            _last = (now, time.GetTimestamp());
            return _percent;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static CpuTimes ReadCpu() => ParseCpu(File.ReadLines("/proc/stat"));

    private static double Gb(long bytes) => Math.Round(bytes / (1024d * 1024 * 1024), 1);

    public readonly record struct CpuTimes(long Busy, long Total);

    public static CpuTimes ParseCpu(IEnumerable<string> stat)
    {
        // cpu user nice system idle iowait irq softirq steal guest guest_nice; guest time is already in user.
        var fields = stat.First(l => l.StartsWith("cpu ", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
            .Select(v => long.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        var total = fields.Sum();
        return new CpuTimes(total - fields[3] - fields[4], total);
    }

    public static double Percent(CpuTimes before, CpuTimes after)
    {
        var total = after.Total - before.Total;
        return total <= 0 ? 0 : Math.Round(Math.Clamp((after.Busy - before.Busy) * 100d / total, 0, 100), 1);
    }

    public static int CountCpus(IEnumerable<string> stat) =>
        Math.Max(1, stat.Count(l => l.Length > 3 && l.StartsWith("cpu", StringComparison.Ordinal) && char.IsAsciiDigit(l[3])));

    public static (int TotalMb, int AvailableMb) ParseMemory(IEnumerable<string> meminfo)
    {
        int total = 0, available = 0;
        foreach (var line in meminfo)
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) total = Mb(line);
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) available = Mb(line);
        }
        return (total, available);

        static int Mb(string line) =>
            (int)(long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024);
    }
}
