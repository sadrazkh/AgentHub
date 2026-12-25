using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace AgentHub.Runner;

public interface IHomeMeter
{
    /// <summary>Null when the size could not be read.</summary>
    Task<int?> MeasureAsync(string home, CancellationToken ct);
}

/// <summary>
/// `du`: allocated blocks, every hard link once (package stores consist of them), no symlinks followed, and files
/// that vanish on the way are skipped. It runs at the lowest CPU and disk priority.
/// </summary>
public sealed class DiskUsage : IHomeMeter
{
    public static ProcessStartInfo Command(string home) => new("nice", ["-n", "19", "ionice", "-t", "-c", "3", "du", "-s", "-x", "-B", "1M", "--", home])
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };

    public async Task<int?> MeasureAsync(string home, CancellationToken ct)
    {
        using var process = Process.Start(Command(home)) ?? throw new InvalidOperationException("du did not start.");
        try
        {
            // Not logged: it names people's files.
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var output = await process.StandardOutput.ReadToEndAsync(ct);
            await errors;
            await process.WaitForExitAsync(ct);
            // The exit code is 1 as soon as one file vanished; the total is still printed.
            return Parse(output);
        }
        finally
        {
            // Only after a cancellation. The commands replace each other, so this is du itself.
            if (!process.HasExited) process.Kill();
        }
    }

    public static int? Parse(string output) =>
        int.TryParse(output.Split('\t')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var mb) ? mb : null;
}

/// <summary>Knows how large each home is, by measuring one after another now and then. Reading a size costs nothing.</summary>
public sealed class HomeSizes(RunnerOptions options, IHomeMeter meter, TimeProvider time, ILogger<HomeSizes> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    /// <summary>After a start or stop: time for the CLIs to write what they write then.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, int> _sizes = new();
    /// <summary>When to measure next. A home that is not in here is due now.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _due = new();

    /// <summary>Null while not measured yet.</summary>
    public int? Of(string username) => _sizes.TryGetValue(username, out var mb) ? mb : null;

    public void MeasureSoon(string username)
    {
        var soon = time.GetUtcNow() + Settle;
        _due.AddOrUpdate(username, soon, (_, planned) => planned < soon ? planned : soon);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, time);
        do
        {
            try
            {
                await MeasureDueAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(e, "Could not measure the homes.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task MeasureDueAsync(CancellationToken ct)
    {
        var homes = Directory.EnumerateDirectories(options.WorkspacesDir)
            .Select(folder => (Username: Path.GetFileName(folder), Home: Path.Combine(folder, "home")))
            .Where(h => RunnerRules.IsUsername(h.Username) && Directory.Exists(h.Home)).ToList();
        foreach (var gone in _sizes.Keys.Except(homes.Select(h => h.Username))) _sizes.TryRemove(gone, out _);

        foreach (var (username, home) in homes)
        {
            if (_due.TryGetValue(username, out var due) && due > time.GetUtcNow()) continue;
            // Taken out first, so a stop during the measurement plans another one.
            _due.TryRemove(username, out _);
            try
            {
                if (await meter.MeasureAsync(home, ct) is { } mb) _sizes[username] = mb;
            }
            catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
            {
                log.LogWarning(e, "Could not measure the home of {Username}.", username);
            }
            _due.TryAdd(username, time.GetUtcNow() + Interval);
        }
    }
}
