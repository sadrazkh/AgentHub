extern alias runner;

using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using runner::AgentHub.Runner;

namespace AgentHub.Tests.Runner;

public class HomeSizesTests
{
    private readonly FakeMeter _meter = new();
    private readonly ManualClock _clock = new();

    private HomeSizes Sizes(TempWorkspaces data) =>
        new(new RunnerOptions { WorkspacesDir = data.Path }, _meter, _clock, NullLogger<HomeSizes>.Instance);

    [Fact]
    public async Task Each_home_is_measured_once_per_interval()
    {
        using var data = new TempWorkspaces("ali", "sara", "Not-a-user");
        Directory.CreateDirectory(Path.Combine(data.Path, "no-home-yet"));
        var sizes = Sizes(data);
        Assert.Null(sizes.Of("ali"));

        await sizes.MeasureDueAsync(default);
        await sizes.MeasureDueAsync(default);
        Assert.Equal(["ali", "sara"], _meter.Measured.Order());
        Assert.Equal(100, sizes.Of("ali"));

        _clock.Now += HomeSizes.Interval;
        await sizes.MeasureDueAsync(default);
        Assert.Equal(4, _meter.Measured.Count);
    }

    [Fact]
    public async Task A_start_or_stop_brings_the_next_measurement_forward_once()
    {
        using var data = new TempWorkspaces("ali", "sara");
        var sizes = Sizes(data);
        await sizes.MeasureDueAsync(default);
        _meter.Measured.Clear();

        sizes.MeasureSoon("sara");
        await sizes.MeasureDueAsync(default);
        Assert.Empty(_meter.Measured);
        _clock.Now += HomeSizes.Settle;
        await sizes.MeasureDueAsync(default);
        await sizes.MeasureDueAsync(default);
        Assert.Equal(["sara"], _meter.Measured);

        // Stopped while being measured: that result may be old already.
        _clock.Now += HomeSizes.Interval;
        _meter.During = username => { if (username == "sara") sizes.MeasureSoon("sara"); };
        await sizes.MeasureDueAsync(default);
        _meter.Measured.Clear();
        _clock.Now += HomeSizes.Settle;
        await sizes.MeasureDueAsync(default);
        Assert.Equal(["sara"], _meter.Measured);
    }

    [Fact]
    public async Task A_failure_keeps_the_last_size_and_does_not_stop_the_others()
    {
        using var data = new TempWorkspaces("ali", "sara");
        var sizes = Sizes(data);
        await sizes.MeasureDueAsync(default);

        _clock.Now += HomeSizes.Interval;
        _meter.Size = null;
        _meter.During = username => { if (username == "ali") throw new Win32Exception("no such program"); };
        await sizes.MeasureDueAsync(default);
        Assert.Equal((100, 100), (sizes.Of("ali"), sizes.Of("sara")));
        Assert.Equal(4, _meter.Measured.Count);

        Directory.Delete(Path.Combine(data.Path, "sara"), recursive: true);
        await sizes.MeasureDueAsync(default);
        Assert.Null(sizes.Of("sara"));
    }

    [Fact]
    public async Task Cancellation_ends_the_round()
    {
        using var data = new TempWorkspaces("ali", "sara");
        using var stop = new CancellationTokenSource();
        _meter.During = _ => stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sizes(data).MeasureDueAsync(stop.Token));
        Assert.Single(_meter.Measured);
    }

    [Theory]
    [InlineData("1234\t/data/workspaces/sara/home\n", 1234)]
    [InlineData("0\t/data", 0)]
    [InlineData("", null)]
    [InlineData("du: cannot access", null)]
    public void Output_of_du(string output, int? expected) => Assert.Equal(expected, DiskUsage.Parse(output));

    /// <summary>With the real programs, so only on Linux.</summary>
    [Fact]
    public async Task Du_counts_a_hard_link_once_and_follows_no_symlink()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var data = new TempWorkspaces("sara", "other");
        var home = Path.Combine(data.Path, "sara", "home");
        var bytes = new byte[5 << 20];
        Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(Path.Combine(home, "a"), bytes);
        await File.WriteAllBytesAsync(Path.Combine(data.Path, "other", "home", "b"), bytes);
        await Process.Start("ln", [Path.Combine(home, "a"), Path.Combine(home, "hard link")]).WaitForExitAsync();
        Directory.CreateSymbolicLink(Path.Combine(home, "elsewhere"), Path.Combine(data.Path, "other"));

        Assert.InRange((await new DiskUsage().MeasureAsync(home, default))!.Value, 5, 6);
        Assert.Null(await new DiskUsage().MeasureAsync(Path.Combine(data.Path, "missing"), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DiskUsage().MeasureAsync("/", new CancellationToken(canceled: true)));
    }
}

internal sealed class FakeMeter : IHomeMeter
{
    public List<string> Measured { get; } = [];
    public int? Size { get; set; } = 100;
    public Action<string>? During { get; set; }

    public Task<int?> MeasureAsync(string home, CancellationToken ct)
    {
        var username = Path.GetFileName(Path.GetDirectoryName(home)!);
        Measured.Add(username);
        During?.Invoke(username);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Size);
    }
}

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A DATA/workspaces folder with an empty home for each name.</summary>
internal sealed class TempWorkspaces : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("agenthub-").FullName;

    public TempWorkspaces(params string[] usernames)
    {
        foreach (var username in usernames) Directory.CreateDirectory(System.IO.Path.Combine(Path, username, "home"));
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
